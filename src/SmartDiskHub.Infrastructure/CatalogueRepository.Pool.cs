using Microsoft.Data.Sqlite;
using SmartDiskHub.Domain;

namespace SmartDiskHub.Infrastructure;

public sealed record SqlitePoolDiagnostics(
    string Mode,
    int ReadPoolSize,
    int ReservedReaders,
    int PerConnectionCacheKb,
    int WriterBorrowCacheKb,
    int ActiveWriterCacheKb,
    bool IsWriterBorrowed,
    long MmapSizeBytes,
    string TempStore,
    int ShrinkMemoryCount);

public sealed partial class CatalogueRepository
{
    private SqliteBudgetProfile _budget = SqliteBudgetProfile.Balanced;
    private readonly Action<string>? _diagnosticLog;
    private readonly object _poolLock = new();
    private readonly SemaphoreSlim _interactiveGate = new(1, 1);
    private PoolState _poolState;
    private ReaderSlot? _interactiveSlot;
    private int _budgetGeneration;
    private int _writerBudgetGeneration = -1;
    private volatile bool _writerBorrowed;
    private volatile int _activeWriterCacheKb;
    private int _shrinkMemoryCount;
    private volatile bool _disposed;
    private readonly Timer _idleShrinkTimer;
    internal int IdleShrinkDelayMs { get; set; } = 15_000;

    private sealed class ReaderSlot
    {
        public SqliteConnection? Connection;
        public int Generation = -1;
        public bool InUse;
        public bool HadProgressHandler;
    }

    private sealed class PoolState(SemaphoreSlim gate, ReaderSlot[] slots)
    {
        public SemaphoreSlim Gate { get; } = gate;
        public ReaderSlot[] Slots { get; } = slots;
        public bool Retired { get; set; }
    }

    private readonly struct ReaderLease(CatalogueRepository repo, ReaderSlot slot, PoolState? poolState, bool interactive) : IDisposable
    {
        public SqliteConnection Connection => slot.Connection!;

        public void Dispose() => repo.ReturnReader(slot, poolState, interactive);
    }

    public SqlitePoolDiagnostics GetDiagnostics()
    {
        var b = _budget;
        return new SqlitePoolDiagnostics(
            b.Mode,
            b.ReadPoolSize,
            ReservedReaders: 1,
            b.PerConnectionCacheKb,
            b.WriterBorrowCacheKb,
            _activeWriterCacheKb > 0 ? _activeWriterCacheKb : b.PerConnectionCacheKb,
            _writerBorrowed,
            b.MmapSizeBytes,
            b.TempStorePragma,
            Volatile.Read(ref _shrinkMemoryCount));
    }

    public void SetBudgetProfile(SqliteBudgetProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        lock (_poolLock)
        {
            if (Equals(_budget, profile)) return;
            _budget = profile;
            _budgetGeneration++;
            var oldState = _poolState;
            oldState.Retired = true;
            foreach (var slot in oldState.Slots)
            {
                if (!slot.InUse)
                    DisposeSlotConnection(slot);
            }
            _poolState = CreatePoolState(profile);
        }
        _diagnosticLog?.Invoke($"SQLite profile switched to {profile.Mode}: pool={profile.ReadPoolSize}+1 reserved, cache={profile.CacheBudgetMb} MB ({profile.PerConnectionCacheKb} KB/conn), borrow={profile.WriterBorrowCacheKb} KB, mmap={profile.MmapSizeBytes / (1024 * 1024)} MB, temp={profile.TempStorePragma}");
    }

    private static PoolState CreatePoolState(SqliteBudgetProfile profile)
    {
        var slots = new ReaderSlot[profile.ReadPoolSize];
        for (int i = 0; i < slots.Length; i++)
            slots[i] = new ReaderSlot();
        return new PoolState(new SemaphoreSlim(profile.ReadPoolSize, profile.ReadPoolSize), slots);
    }

    private ReaderLease OpenReadOnly(CancellationToken token = default, bool interactive = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        token.ThrowIfCancellationRequested();

        if (interactive)
        {
            _interactiveGate.Wait(token);
            try
            {
                ReaderSlot slot;
                lock (_poolLock)
                {
                    _interactiveSlot ??= new ReaderSlot();
                    slot = _interactiveSlot;
                    slot.InUse = true;
                }
                EnsureReaderConfigured(slot, token);
                return new ReaderLease(this, slot, null, interactive: true);
            }
            catch
            {
                lock (_poolLock)
                {
                    if (_interactiveSlot is not null) _interactiveSlot.InUse = false;
                }
                _interactiveGate.Release();
                throw;
            }
        }

        while (true)
        {
            var state = Volatile.Read(ref _poolState);
            state.Gate.Wait(token);
            ReaderSlot? picked = null;
            try
            {
                lock (_poolLock)
                {
                    if (state.Retired || _disposed)
                    {
                        state.Gate.Release();
                        if (_disposed) throw new ObjectDisposedException(nameof(CatalogueRepository));
                        continue;
                    }
                    foreach (var s in state.Slots)
                    {
                        if (!s.InUse)
                        {
                            s.InUse = true;
                            picked = s;
                            break;
                        }
                    }
                }
                if (picked is null)
                {
                    state.Gate.Release();
                    continue;
                }
                EnsureReaderConfigured(picked, token);
                return new ReaderLease(this, picked, state, interactive: false);
            }
            catch
            {
                if (picked is not null)
                {
                    lock (_poolLock) { picked.InUse = false; }
                }
                state.Gate.Release();
                throw;
            }
        }
    }

    private void EnsureReaderConfigured(ReaderSlot slot, CancellationToken token)
    {
        var gen = Volatile.Read(ref _budgetGeneration);
        var budget = _budget;
        if (slot.Connection is null)
        {
            var conn = new SqliteConnection(new SqliteConnectionStringBuilder(_connectionString)
                { Mode = SqliteOpenMode.ReadOnly }.ToString());
            try
            {
                conn.Open();
                ConfigureReaderFunctions(conn);
                ApplyReaderPragmas(conn, budget);
                slot.Connection = conn;
                slot.Generation = gen;
            }
            catch
            {
                conn.Dispose();
                throw;
            }
        }
        else if (slot.Generation != gen)
        {
            ApplyReaderPragmas(slot.Connection, budget);
            slot.Generation = gen;
        }

        if (token.CanBeCanceled)
        {
            SQLitePCL.raw.sqlite3_progress_handler(slot.Connection.Handle, 4096,
                static state => ((CancellationToken)state).IsCancellationRequested ? 1 : 0, token);
            slot.HadProgressHandler = true;
        }
        else if (slot.HadProgressHandler)
        {
            SQLitePCL.raw.sqlite3_progress_handler(slot.Connection.Handle, 0, null!, null!);
            slot.HadProgressHandler = false;
        }
    }

    private void ReturnReader(ReaderSlot slot, PoolState? poolState, bool interactive)
    {
        try
        {
            if (slot.Connection is not null && slot.HadProgressHandler)
            {
                SQLitePCL.raw.sqlite3_progress_handler(slot.Connection.Handle, 0, null!, null!);
                slot.HadProgressHandler = false;
            }
        }
        catch { /* ignore on return */ }

        bool shouldDispose = false;
        lock (_poolLock)
        {
            slot.InUse = false;
            if (_disposed || (!interactive && poolState?.Retired == true))
            {
                DisposeSlotConnection(slot);
                shouldDispose = true;
            }
        }

        if (interactive)
        {
            _interactiveGate.Release();
        }
        else if (poolState is not null)
        {
            if (!shouldDispose)
                poolState.Gate.Release();
            else if (poolState.Retired)
                poolState.Gate.Release();
        }

        TouchActivityTimer();
    }

    private void TouchActivityTimer()
    {
        if (_disposed) return;
        var delay = IdleShrinkDelayMs;
        if (delay > 0)
        {
            try { _idleShrinkTimer.Change(delay, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        }
    }

    private void OnIdleShrinkTimer(object? _)
    {
        if (_disposed) return;
        try { _ = ShrinkMemoryNowAsync(); }
        catch { /* best-effort background trim */ }
    }

    public Task ShrinkMemoryNowAsync(CancellationToken token = default)
    {
        if (_disposed) return Task.CompletedTask;
        int trimmed = 0;
        lock (_poolLock)
        {
            if (_disposed) return Task.CompletedTask;
            foreach (var slot in _poolState.Slots)
            {
                if (!slot.InUse && slot.Connection is not null)
                {
                    RunShrinkPragma(slot.Connection);
                    trimmed++;
                }
            }
            if (_interactiveSlot is { InUse: false, Connection: not null })
            {
                RunShrinkPragma(_interactiveSlot.Connection);
                trimmed++;
            }
        }
        return WriteAsync(conn =>
        {
            RunShrinkPragma(conn);
            Interlocked.Add(ref _shrinkMemoryCount, trimmed + 1);
            return Task.CompletedTask;
        }, token);
    }

    private void CloseAllReaders()
    {
        lock (_poolLock)
        {
            foreach (var slot in _poolState.Slots)
            {
                if (!slot.InUse) DisposeSlotConnection(slot);
            }
            if (_interactiveSlot is { InUse: false })
                DisposeSlotConnection(_interactiveSlot);
        }
    }

    private static void DisposeSlotConnection(ReaderSlot slot)
    {
        try { slot.Connection?.Dispose(); }
        catch { }
        slot.Connection = null;
        slot.Generation = -1;
        slot.HadProgressHandler = false;
    }

    private static void RunShrinkPragma(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA shrink_memory;";
        cmd.ExecuteNonQuery();
    }

    private static void ApplyReaderPragmas(SqliteConnection connection, SqliteBudgetProfile budget)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA trusted_schema=OFF; PRAGMA busy_timeout=5000; PRAGMA cache_size=-{budget.PerConnectionCacheKb}; PRAGMA temp_store={budget.TempStorePragma}; PRAGMA mmap_size={budget.MmapSizeBytes};";
        cmd.ExecuteNonQuery();
    }

    private void ApplyWriterBaselinePragmas(SqliteConnection connection, bool force = false)
    {
        var gen = Volatile.Read(ref _budgetGeneration);
        if (!force && _writerBudgetGeneration == gen) return;
        var b = _budget;
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA trusted_schema=OFF; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000; PRAGMA cache_size=-{b.PerConnectionCacheKb}; PRAGMA temp_store={b.TempStorePragma}; PRAGMA mmap_size={b.MmapSizeBytes};";
        cmd.ExecuteNonQuery();
        _writerBudgetGeneration = gen;
        _activeWriterCacheKb = b.PerConnectionCacheKb;
    }

    private static void ConfigureReaderFunctions(SqliteConnection connection)
    {
        connection.CreateFunction<string, string, bool>("contains_ci", static (value, query) => value.Contains(query, StringComparison.OrdinalIgnoreCase), true);
        connection.CreateFunction<string, string, bool>("equals_ci", static (value, query) => string.Equals(value, query, StringComparison.OrdinalIgnoreCase), true);
        connection.CreateFunction<string, bool>("is_system_ext", static name => SystemFileFilter.IsSystemExtension(name), true);
        connection.CreateFunction<string, string, int, bool>("is_system_entry", static (name, path, kind) => SystemFileFilter.IsExcludedEntry(name, path, (CatalogueItemKind)kind), true);
    }

    private static void EnsureFtsTriggers(SqliteConnection connection, SqliteTransaction? tx)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TRIGGER IF NOT EXISTS tr_nodes_fts_ai AFTER INSERT ON catalogue_nodes BEGIN
                INSERT INTO catalogue_nodes_fts(rowid, name) VALUES (new.id, new.name);
            END;
            CREATE TRIGGER IF NOT EXISTS tr_nodes_fts_ad AFTER DELETE ON catalogue_nodes BEGIN
                INSERT INTO catalogue_nodes_fts(catalogue_nodes_fts, rowid, name) VALUES ('delete', old.id, old.name);
            END;
            CREATE TRIGGER IF NOT EXISTS tr_nodes_fts_au AFTER UPDATE OF name ON catalogue_nodes BEGIN
                INSERT INTO catalogue_nodes_fts(catalogue_nodes_fts, rowid, name) VALUES ('delete', old.id, old.name);
                INSERT INTO catalogue_nodes_fts(rowid, name) VALUES (new.id, new.name);
            END;
            """;
        cmd.ExecuteNonQuery();
    }

    private static void DropFtsTriggers(SqliteConnection connection, SqliteTransaction? tx)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DROP TRIGGER IF EXISTS tr_nodes_fts_ai;
            DROP TRIGGER IF EXISTS tr_nodes_fts_ad;
            DROP TRIGGER IF EXISTS tr_nodes_fts_au;
            """;
        cmd.ExecuteNonQuery();
    }

    private static (string Lo, string Hi) PrefixBounds(string textNorm)
    {
        if (string.IsNullOrEmpty(textNorm)) return ("", "\uffff");
        var last = textNorm[^1];
        if (last < '\uffff')
        {
            var chars = textNorm.ToCharArray();
            chars[^1] = (char)(last + 1);
            return (textNorm, new string(chars));
        }
        return (textNorm, textNorm + "\uffff");
    }

    private static string? ToFtsTrigramMatch(string text)
    {
        if (text.Length < 3) return null;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}
