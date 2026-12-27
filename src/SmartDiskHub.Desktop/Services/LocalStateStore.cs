using System.IO;
using Microsoft.Data.Sqlite;
using SmartDiskHub.Application;
using SmartDiskHub.Infrastructure;

namespace SmartDiskHub.Desktop.Services;

public sealed record DeletedLogEntry(long Id, string FullPath, string Name, string Folder, long Size, DateTimeOffset DeletedAt, string? RecycleBinId, string SourceTool);
public sealed record DeletionLogEntry(string FullPath, long Size, string SourceTool, string? RecycleBinId = null, DateTimeOffset? DeletedAt = null);
public sealed record TempSample(DateTimeOffset RecordedAt, int TempCelsius);
public sealed record HealthBaselineRecord(string DevicePath, DateTimeOffset ObservedAt, int? EnduranceUsed, int? AvailableSpare,
    long? MediaErrors, int? CriticalWarning, long? UnsafeShutdowns, long? PowerOnHours, long? DataWrittenBytes, int? TempCelsius);
public sealed record FolderDeltaRecord(string FolderPath, long DeltaBytes);
public sealed record ActivityEntry(long Id, string Kind, string Title, string Detail, DateTimeOffset Timestamp);
public sealed record SyncProfileRecord(string Id, string Name, string SourceFolder, string? LocalTarget, string? CloudProvider,
    string? CloudTarget, string Schedule, bool Enabled, bool DeleteExtra, bool VerifyCopy);
public sealed record SyncRunRecord(long Id, string ProfileId, string JobName, string Destination, DateTimeOffset StartedAt,
    int FilesCount, long SizeBytes, string Result, string Tone);

/// <summary>
/// Desktop-layer SQLite store for v2 UI telemetry, Recycle Bin history, temperature samples,
/// folder-delta snapshots, dual-target sync profiles/runs, and activity log.
/// Keeps Domain, Application, and Infrastructure untouched.
/// </summary>
public sealed class LocalStateStore : IDisposable, ITempFileJournal
{
    private const int CurrentSchemaVersion = 2;
    public const int DefaultDeletedLogMaxAgeDays = 90;
    public const int DefaultDeletedLogMaxRows = 10_000;
    private const string ConnectionPragmas = "PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000; PRAGMA cache_size=-2048; PRAGMA temp_store=MEMORY;";
    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _initialized;
    private bool _disposed;

    public LocalStateStore(string catalogueDbPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(catalogueDbPath))!;
        Directory.CreateDirectory(dir);
        _dbPath = Path.Combine(dir, "hub-state.db");
        _connectionString = new SqliteConnectionStringBuilder { DataSource = _dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _gate.Dispose();
    }

    private async Task<SqliteConnection> OpenStateConnectionAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var pragma = conn.CreateCommand();
        pragma.CommandText = ConnectionPragmas;
        await pragma.ExecuteNonQueryAsync();
        return conn;
    }

    private async Task EnsureInitAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initialized) return;
        await _gate.WaitAsync();
        try
        {
            if (_initialized) return;
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using (var wal = conn.CreateCommand())
            {
                wal.CommandText = "PRAGMA journal_mode=WAL; " + ConnectionPragmas;
                await wal.ExecuteNonQueryAsync();
            }
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS deleted_log (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    path TEXT NOT NULL,
                    name TEXT NOT NULL,
                    folder TEXT NOT NULL,
                    size INTEGER NOT NULL,
                    deleted_at TEXT NOT NULL,
                    recycle_bin_id TEXT,
                    source_tool TEXT NOT NULL,
                    state TEXT NOT NULL DEFAULT 'done',
                    modified_ticks INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE IF NOT EXISTS temp_history (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    device_path TEXT NOT NULL,
                    recorded_at TEXT NOT NULL,
                    temp_c INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_temp_device_time ON temp_history(device_path, recorded_at);
                CREATE TABLE IF NOT EXISTS health_baselines (
                    device_path TEXT PRIMARY KEY,
                    observed_at TEXT NOT NULL,
                    endurance_used INTEGER,
                    available_spare INTEGER,
                    media_errors INTEGER,
                    critical_warning INTEGER,
                    unsafe_shutdowns INTEGER,
                    power_on_hours INTEGER,
                    data_written_bytes INTEGER,
                    temp_c INTEGER
                );
                CREATE TABLE IF NOT EXISTS folder_snapshots (
                    drive_id TEXT NOT NULL,
                    folder_path TEXT NOT NULL,
                    total_bytes INTEGER NOT NULL,
                    captured_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_fsnap_drive ON folder_snapshots(drive_id, captured_at);
                CREATE TABLE IF NOT EXISTS activity_log (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    kind TEXT NOT NULL,
                    title TEXT NOT NULL,
                    detail TEXT NOT NULL,
                    ts TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS sync_profiles (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    source_folder TEXT NOT NULL,
                    local_target TEXT,
                    cloud_provider TEXT,
                    cloud_target TEXT,
                    schedule TEXT NOT NULL,
                    enabled INTEGER NOT NULL,
                    delete_extra INTEGER NOT NULL,
                    verify_copy INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS sync_runs (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    profile_id TEXT NOT NULL,
                    job_name TEXT NOT NULL,
                    destination TEXT NOT NULL,
                    started_at TEXT NOT NULL,
                    files_count INTEGER NOT NULL,
                    size_bytes INTEGER NOT NULL,
                    result TEXT NOT NULL,
                    tone TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS cloud_links (
                    provider TEXT PRIMARY KEY,
                    local_folder TEXT NOT NULL
                );
                """;
            await cmd.ExecuteNonQueryAsync();
            await EnsureDeletedLogColumnsAsync(conn);
            DatabaseMigrationRunner.Migrate(conn, _dbPath, [new InitialHubStateMigration(), new TempFileJournalMigration()], CurrentSchemaVersion);
            _initialized = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task EnsureDeletedLogColumnsAsync(SqliteConnection conn)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var info = conn.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(deleted_log);";
            await using var r = await info.ExecuteReaderAsync();
            while (await r.ReadAsync()) existing.Add(r.GetString(1));
        }
        if (!existing.Contains("state"))
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE deleted_log ADD COLUMN state TEXT NOT NULL DEFAULT 'done';";
            await alter.ExecuteNonQueryAsync();
        }
        if (!existing.Contains("modified_ticks"))
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE deleted_log ADD COLUMN modified_ticks INTEGER NOT NULL DEFAULT 0;";
            await alter.ExecuteNonQueryAsync();
        }
    }

    public async Task<long> BeginDeleteIntentAsync(string fullPath, long size, long modifiedTicks, string sourceTool)
    {
        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO deleted_log(path, name, folder, size, deleted_at, recycle_bin_id, source_tool, state, modified_ticks)
            VALUES($p, $n, $f, $s, $t, NULL, $src, 'pending', $mt) RETURNING id;
            """;
        cmd.Parameters.AddWithValue("$p", fullPath);
        cmd.Parameters.AddWithValue("$n", Path.GetFileName(fullPath));
        cmd.Parameters.AddWithValue("$f", Path.GetDirectoryName(fullPath) ?? "");
        cmd.Parameters.AddWithValue("$s", size);
        cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$src", sourceTool);
        cmd.Parameters.AddWithValue("$mt", modifiedTicks);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    public async Task MarkDeleteSentAsync(long id, string? recycleBinId = null)
    {
        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE deleted_log SET state='sent', recycle_bin_id=COALESCE($r, recycle_bin_id), deleted_at=$t WHERE id=$id;";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$r", (object?)recycleBinId ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task MarkDeleteDoneAsync(long id, string? recycleBinId = null)
    {
        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE deleted_log SET state='done', recycle_bin_id=COALESCE($r, recycle_bin_id) WHERE id=$id;";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$r", (object?)recycleBinId ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task AbortDeleteIntentAsync(long id)
    {
        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM deleted_log WHERE id=$id AND state IN ('pending','sent');";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<int> ReconcilePendingDeletesAsync(Func<string, bool>? fileExists = null)
    {
        await EnsureInitAsync();
        fileExists ??= static p => File.Exists(p) || Directory.Exists(p);
        await using var conn = await OpenStateConnectionAsync();
        var pending = new List<(long Id, string FullPath)>();
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT id, path FROM deleted_log WHERE state IN ('pending', 'sent');";
            await using var r = await q.ExecuteReaderAsync();
            while (await r.ReadAsync()) pending.Add((r.GetInt64(0), r.GetString(1)));
        }
        if (pending.Count == 0) return 0;

        int updated = 0;
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
        foreach (var item in pending)
        {
            bool stillOnDisk = fileExists(item.FullPath);
            await using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = stillOnDisk
                ? "DELETE FROM deleted_log WHERE id=$id;"
                : "UPDATE deleted_log SET state='done' WHERE id=$id;";
            upd.Parameters.AddWithValue("$id", item.Id);
            await upd.ExecuteNonQueryAsync();
            updated++;
        }
        await tx.CommitAsync();
        return updated;
    }

    public async Task LogDeletedAsync(string fullPath, long size, string sourceTool, string? recycleBinId = null)
    {
        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO deleted_log(path, name, folder, size, deleted_at, recycle_bin_id, source_tool, state, modified_ticks)
            VALUES($p, $n, $f, $s, $t, $r, $src, 'done', 0);
            """;
        cmd.Parameters.AddWithValue("$p", fullPath);
        cmd.Parameters.AddWithValue("$n", Path.GetFileName(fullPath));
        cmd.Parameters.AddWithValue("$f", Path.GetDirectoryName(fullPath) ?? "");
        cmd.Parameters.AddWithValue("$s", size);
        cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$r", (object?)recycleBinId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$src", sourceTool);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<int> LogDeletedBatchAsync(IEnumerable<DeletionLogEntry> entries, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var list = entries as ICollection<DeletionLogEntry> ?? entries.ToList();
        if (list.Count == 0) return 0;

        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO deleted_log(path, name, folder, size, deleted_at, recycle_bin_id, source_tool, state, modified_ticks)
            VALUES($p, $n, $f, $s, $t, $r, $src, 'done', 0);
            """;
        var pPath = cmd.Parameters.Add("$p", SqliteType.Text);
        var pName = cmd.Parameters.Add("$n", SqliteType.Text);
        var pFolder = cmd.Parameters.Add("$f", SqliteType.Text);
        var pSize = cmd.Parameters.Add("$s", SqliteType.Integer);
        var pDeletedAt = cmd.Parameters.Add("$t", SqliteType.Text);
        var pBinId = cmd.Parameters.Add("$r", SqliteType.Text);
        var pSource = cmd.Parameters.Add("$src", SqliteType.Text);
        cmd.Prepare();

        var defaultTime = DateTimeOffset.UtcNow;
        var count = 0;
        foreach (var entry in list)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(entry.FullPath))
                throw new ArgumentException("Deletion log entry FullPath cannot be empty.", nameof(entries));
            pPath.Value = entry.FullPath;
            pName.Value = Path.GetFileName(entry.FullPath);
            pFolder.Value = Path.GetDirectoryName(entry.FullPath) ?? "";
            pSize.Value = entry.Size;
            pDeletedAt.Value = (entry.DeletedAt ?? defaultTime).ToString("O");
            pBinId.Value = (object?)entry.RecycleBinId ?? DBNull.Value;
            pSource.Value = entry.SourceTool ?? "";
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            count++;
        }

        await tx.CommitAsync(cancellationToken);
        return count;
    }

    public async Task<int> PruneDeletedLogAsync(
        int maxAgeDays = DefaultDeletedLogMaxAgeDays,
        int maxRows = DefaultDeletedLogMaxRows,
        DateTimeOffset? now = null,
        CancellationToken cancellationToken = default)
    {
        if (maxAgeDays < 0) throw new ArgumentOutOfRangeException(nameof(maxAgeDays));
        if (maxRows < 0) throw new ArgumentOutOfRangeException(nameof(maxRows));

        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
        var cutoff = (now ?? DateTimeOffset.UtcNow).AddDays(-maxAgeDays).ToString("O");

        int removed;
        await using (var byAge = conn.CreateCommand())
        {
            byAge.Transaction = tx;
            byAge.CommandText = "DELETE FROM deleted_log WHERE deleted_at < $cutoff;";
            byAge.Parameters.AddWithValue("$cutoff", cutoff);
            removed = await byAge.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var byCount = conn.CreateCommand())
        {
            byCount.Transaction = tx;
            byCount.CommandText = """
                DELETE FROM deleted_log
                WHERE id NOT IN (
                    SELECT id FROM deleted_log
                    ORDER BY deleted_at DESC, id DESC
                    LIMIT $maxRows
                );
                """;
            byCount.Parameters.AddWithValue("$maxRows", maxRows);
            removed += await byCount.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return removed;
    }

    public async Task<IReadOnlyList<DeletedLogEntry>> LoadDeletedAsync(int limit = 200)
    {
        await EnsureInitAsync();
        var list = new List<DeletedLogEntry>();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, path, name, folder, size, deleted_at, recycle_bin_id, source_tool FROM deleted_log WHERE state='done' ORDER BY id DESC LIMIT $l;";
        cmd.Parameters.AddWithValue("$l", limit);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            list.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4),
                DateTimeOffset.Parse(r.GetString(5)), r.IsDBNull(6) ? null : r.GetString(6), r.GetString(7)));
        }
        return list;
    }

    public async Task DeleteLogEntryAsync(long id)
    {
        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM deleted_log WHERE id=$id;";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task MarkDeletedNotInBinAsync(long id)
    {
        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE deleted_log SET state='not_in_bin' WHERE id=$id;";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task RecordTempAsync(string devicePath, int tempC)
    {
        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO temp_history(device_path, recorded_at, temp_c) VALUES($d, $t, $c);";
        cmd.Parameters.AddWithValue("$d", devicePath);
        cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$c", tempC);
        await cmd.ExecuteNonQueryAsync();

        // Trim samples older than 7 days
        await using var trim = conn.CreateCommand();
        trim.CommandText = "DELETE FROM temp_history WHERE recorded_at < $cutoff;";
        trim.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-7).ToString("O"));
        await trim.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<TempSample>> LoadTempHistory24hAsync(string devicePath)
    {
        await EnsureInitAsync();
        var list = new List<TempSample>();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT recorded_at, temp_c FROM temp_history WHERE device_path=$d AND recorded_at >= $c ORDER BY recorded_at ASC;";
        cmd.Parameters.AddWithValue("$d", devicePath);
        cmd.Parameters.AddWithValue("$c", DateTimeOffset.UtcNow.AddHours(-24).ToString("O"));
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new(DateTimeOffset.Parse(r.GetString(0)), r.GetInt32(1)));
        return list;
    }

    public async Task<HealthBaselineRecord?> GetOrSaveBaselineAsync(HealthBaselineRecord current)
    {
        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var read = conn.CreateCommand();
        read.CommandText = """
            SELECT device_path, observed_at, endurance_used, available_spare, media_errors,
                   critical_warning, unsafe_shutdowns, power_on_hours, data_written_bytes, temp_c
            FROM health_baselines WHERE device_path=$d;
            """;
        read.Parameters.AddWithValue("$d", current.DevicePath);
        await using (var r = await read.ExecuteReaderAsync())
        {
            if (await r.ReadAsync())
            {
                return new(r.GetString(0), DateTimeOffset.Parse(r.GetString(1)),
                    r.IsDBNull(2) ? null : r.GetInt32(2), r.IsDBNull(3) ? null : r.GetInt32(3),
                    r.IsDBNull(4) ? null : r.GetInt64(4), r.IsDBNull(5) ? null : r.GetInt32(5),
                    r.IsDBNull(6) ? null : r.GetInt64(6), r.IsDBNull(7) ? null : r.GetInt64(7),
                    r.IsDBNull(8) ? null : r.GetInt64(8), r.IsDBNull(9) ? null : r.GetInt32(9));
            }
        }

        await using var ins = conn.CreateCommand();
        ins.CommandText = """
            INSERT OR REPLACE INTO health_baselines(device_path, observed_at, endurance_used, available_spare, media_errors,
                critical_warning, unsafe_shutdowns, power_on_hours, data_written_bytes, temp_c)
            VALUES($d,$o,$e,$sp,$me,$cw,$us,$po,$dw,$tc);
            """;
        ins.Parameters.AddWithValue("$d", current.DevicePath);
        ins.Parameters.AddWithValue("$o", current.ObservedAt.ToString("O"));
        ins.Parameters.AddWithValue("$e", (object?)current.EnduranceUsed ?? DBNull.Value);
        ins.Parameters.AddWithValue("$sp", (object?)current.AvailableSpare ?? DBNull.Value);
        ins.Parameters.AddWithValue("$me", (object?)current.MediaErrors ?? DBNull.Value);
        ins.Parameters.AddWithValue("$cw", (object?)current.CriticalWarning ?? DBNull.Value);
        ins.Parameters.AddWithValue("$us", (object?)current.UnsafeShutdowns ?? DBNull.Value);
        ins.Parameters.AddWithValue("$po", (object?)current.PowerOnHours ?? DBNull.Value);
        ins.Parameters.AddWithValue("$dw", (object?)current.DataWrittenBytes ?? DBNull.Value);
        ins.Parameters.AddWithValue("$tc", (object?)current.TempCelsius ?? DBNull.Value);
        await ins.ExecuteNonQueryAsync();
        return current;
    }

    public async Task SaveFolderSnapshotAsync(Guid driveId, IEnumerable<(string Path, long Bytes)> folders)
    {
        await EnsureInitAsync();
        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var conn = await OpenStateConnectionAsync();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
        foreach (var (path, bytes) in folders)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO folder_snapshots(drive_id, folder_path, total_bytes, captured_at) VALUES($d,$p,$b,$t);";
            cmd.Parameters.AddWithValue("$d", driveId.ToString());
            cmd.Parameters.AddWithValue("$p", path);
            cmd.Parameters.AddWithValue("$b", bytes);
            cmd.Parameters.AddWithValue("$t", now);
            await cmd.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
    }

    public async Task<IReadOnlyList<FolderDeltaRecord>> ComputeWeeklyDeltasAsync(Guid driveId, IReadOnlyDictionary<string, long> currentSizes)
    {
        await EnsureInitAsync();
        var weekAgo = DateTimeOffset.UtcNow.AddDays(-7).ToString("O");
        var baseline = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT folder_path, total_bytes FROM folder_snapshots
            WHERE drive_id=$d AND captured_at >= $w
            ORDER BY captured_at ASC;
            """;
        cmd.Parameters.AddWithValue("$d", driveId.ToString());
        cmd.Parameters.AddWithValue("$w", weekAgo);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var p = r.GetString(0);
            if (!baseline.ContainsKey(p)) baseline[p] = r.GetInt64(1);
        }

        if (baseline.Count == 0) return [];
        var deltas = new List<FolderDeltaRecord>();
        foreach (var (path, nowBytes) in currentSizes)
        {
            if (baseline.TryGetValue(path, out var oldBytes))
            {
                var diff = nowBytes - oldBytes;
                if (Math.Abs(diff) > 1024 * 1024) deltas.Add(new(path, diff));
            }
        }
        return deltas.OrderByDescending(d => Math.Abs(d.DeltaBytes)).Take(6).ToList();
    }

    public async Task<Dictionary<string, long>> LoadWeeklyFolderBaselineAsync(Guid driveId)
    {
        await EnsureInitAsync();
        var weekAgo = DateTimeOffset.UtcNow.AddDays(-7).ToString("O");
        var baseline = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT folder_path, total_bytes FROM folder_snapshots
            WHERE drive_id=$d AND captured_at >= $w
            ORDER BY captured_at ASC;
            """;
        cmd.Parameters.AddWithValue("$d", driveId.ToString());
        cmd.Parameters.AddWithValue("$w", weekAgo);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var p = r.GetString(0);
            if (!baseline.ContainsKey(p)) baseline[p] = r.GetInt64(1);
        }
        return baseline;
    }

    public async Task SaveFolderSnapshotIfStaleAsync(Guid driveId, IEnumerable<(string Path, long Bytes)> folders, TimeSpan minInterval)
    {
        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT MAX(captured_at) FROM folder_snapshots WHERE drive_id=$d;";
            check.Parameters.AddWithValue("$d", driveId.ToString());
            var raw = await check.ExecuteScalarAsync() as string;
            if (!string.IsNullOrWhiteSpace(raw) && DateTimeOffset.TryParse(raw, out var last) &&
                DateTimeOffset.UtcNow - last < minInterval)
                return;
        }
        await SaveFolderSnapshotAsync(driveId, folders);
    }

    public async Task LogActivityAsync(string kind, string title, string detail)
    {
        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO activity_log(kind, title, detail, ts) VALUES($k,$t,$d,$ts);";
        cmd.Parameters.AddWithValue("$k", kind);
        cmd.Parameters.AddWithValue("$t", title);
        cmd.Parameters.AddWithValue("$d", detail);
        cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<ActivityEntry>> LoadRecentActivityAsync(int limit = 20)
    {
        await EnsureInitAsync();
        var list = new List<ActivityEntry>();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, kind, title, detail, ts FROM activity_log ORDER BY id DESC LIMIT $l;";
        cmd.Parameters.AddWithValue("$l", limit);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), DateTimeOffset.Parse(r.GetString(4))));
        return list;
    }

    public async Task SaveSyncProfileAsync(SyncProfileRecord p)
    {
        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO sync_profiles(id, name, source_folder, local_target, cloud_provider, cloud_target, schedule, enabled, delete_extra, verify_copy)
            VALUES($id,$n,$s,$lt,$cp,$ct,$sc,$en,$de,$vc);
            """;
        cmd.Parameters.AddWithValue("$id", p.Id);
        cmd.Parameters.AddWithValue("$n", p.Name);
        cmd.Parameters.AddWithValue("$s", p.SourceFolder);
        cmd.Parameters.AddWithValue("$lt", (object?)p.LocalTarget ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cp", (object?)p.CloudProvider ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ct", (object?)p.CloudTarget ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sc", p.Schedule);
        cmd.Parameters.AddWithValue("$en", p.Enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$de", p.DeleteExtra ? 1 : 0);
        cmd.Parameters.AddWithValue("$vc", p.VerifyCopy ? 1 : 0);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task DeleteSyncProfileAsync(string id)
    {
        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM sync_profiles WHERE id=$id;";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<SyncProfileRecord>> LoadSyncProfilesAsync()
    {
        await EnsureInitAsync();
        var list = new List<SyncProfileRecord>();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, source_folder, local_target, cloud_provider, cloud_target, schedule, enabled, delete_extra, verify_copy FROM sync_profiles ORDER BY name;";
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            list.Add(new(r.GetString(0), r.GetString(1), r.GetString(2),
                r.IsDBNull(3) ? null : r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5),
                r.GetString(6), r.GetInt32(7) != 0, r.GetInt32(8) != 0, r.GetInt32(9) != 0));
        }
        return list;
    }

    public async Task RecordSyncRunAsync(string profileId, string jobName, string destination, int filesCount, long sizeBytes, string result, string tone)
    {
        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO sync_runs(profile_id, job_name, destination, started_at, files_count, size_bytes, result, tone)
            VALUES($pid,$jn,$d,$s,$f,$sz,$r,$t);
            """;
        cmd.Parameters.AddWithValue("$pid", profileId);
        cmd.Parameters.AddWithValue("$jn", jobName);
        cmd.Parameters.AddWithValue("$d", destination);
        cmd.Parameters.AddWithValue("$s", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$f", filesCount);
        cmd.Parameters.AddWithValue("$sz", sizeBytes);
        cmd.Parameters.AddWithValue("$r", result);
        cmd.Parameters.AddWithValue("$t", tone);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<SyncRunRecord>> LoadSyncRunsAsync(string? profileId = null, int limit = 50)
    {
        await EnsureInitAsync();
        var list = new List<SyncRunRecord>();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = profileId is null
            ? "SELECT id, profile_id, job_name, destination, started_at, files_count, size_bytes, result, tone FROM sync_runs ORDER BY id DESC LIMIT $l;"
            : "SELECT id, profile_id, job_name, destination, started_at, files_count, size_bytes, result, tone FROM sync_runs WHERE profile_id=$p ORDER BY id DESC LIMIT $l;";
        if (profileId is not null) cmd.Parameters.AddWithValue("$p", profileId);
        cmd.Parameters.AddWithValue("$l", limit);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            list.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3),
                DateTimeOffset.Parse(r.GetString(4)), r.GetInt32(5), r.GetInt64(6), r.GetString(7), r.GetString(8)));
        }
        return list;
    }

    public async Task<long> LoadTotalFreedThisYearAsync()
    {
        await EnsureInitAsync();
        var start = new DateTimeOffset(DateTimeOffset.UtcNow.Year, 1, 1, 0, 0, 0, TimeSpan.Zero).ToString("O");
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(SUM(size), 0) FROM deleted_log WHERE state = 'done' AND deleted_at >= $s;";
        cmd.Parameters.AddWithValue("$s", start);
        var res = await cmd.ExecuteScalarAsync();
        return res is long l ? l : Convert.ToInt64(res ?? 0L);
    }

    public async Task SaveCloudLinkAsync(string provider, string localFolder)
    {
        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO cloud_links(provider, local_folder) VALUES($p, $f);";
        cmd.Parameters.AddWithValue("$p", provider);
        cmd.Parameters.AddWithValue("$f", localFolder);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task DeleteCloudLinkAsync(string provider)
    {
        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM cloud_links WHERE provider=$p;";
        cmd.Parameters.AddWithValue("$p", provider);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<Dictionary<string, string>> LoadCloudLinksAsync()
    {
        await EnsureInitAsync();
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT provider, local_folder FROM cloud_links;";
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            dict[r.GetString(0)] = r.GetString(1);
        return dict;
    }

    public async Task RecordAsync(string tempPath, CancellationToken cancellationToken = default)
    {
        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO temp_file_journal(path, created_at) VALUES($p, $t);";
        cmd.Parameters.AddWithValue("$p", tempPath);
        cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RemoveAsync(string tempPath, CancellationToken cancellationToken = default)
    {
        await EnsureInitAsync();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM temp_file_journal WHERE path=$p;";
        cmd.Parameters.AddWithValue("$p", tempPath);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>> LoadJournaledTempFilesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitAsync();
        var paths = new List<string>();
        await using var conn = await OpenStateConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT path FROM temp_file_journal;";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            paths.Add(reader.GetString(0));
        return paths;
    }

    public async Task<int> CleanupJournaledTempFilesAsync(Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        var paths = await LoadJournaledTempFilesAsync(cancellationToken);
        if (paths.Count == 0) return 0;

        int deleted = 0;
        var stillInUse = new List<string>();
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(path))
                continue;

            if (IsFileInUse(path))
            {
                stillInUse.Add(path);
                log?.Invoke($"Skipped in-use temp file: {AppLogService.RedactPath(path)}");
                continue;
            }

            try
            {
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
                File.Delete(path);
                deleted++;
            }
            catch (IOException)
            {
                stillInUse.Add(path);
                log?.Invoke($"Could not delete busy temp file: {AppLogService.RedactPath(path)}");
            }
            catch (UnauthorizedAccessException)
            {
                stillInUse.Add(path);
                log?.Invoke($"Access denied deleting temp file: {AppLogService.RedactPath(path)}");
            }
        }

        await using var conn = await OpenStateConnectionAsync();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
        await using (var clear = conn.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = "DELETE FROM temp_file_journal;";
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }

        if (stillInUse.Count > 0)
        {
            await using var reinsert = conn.CreateCommand();
            reinsert.Transaction = tx;
            reinsert.CommandText = "INSERT OR REPLACE INTO temp_file_journal(path, created_at) VALUES($p, $t);";
            var pPath = reinsert.Parameters.Add("$p", SqliteType.Text);
            var pTime = reinsert.Parameters.Add("$t", SqliteType.Text);
            var now = DateTimeOffset.UtcNow.ToString("O");
            foreach (var p in stillInUse)
            {
                pPath.Value = p;
                pTime.Value = now;
                await reinsert.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await tx.CommitAsync(cancellationToken);
        return deleted;
    }

    private static bool IsFileInUse(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException ex)
        {
            var win32 = ex.HResult & 0xFFFF;
            return win32 is 32 or 33; // ERROR_SHARING_VIOLATION or ERROR_LOCK_VIOLATION
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed class InitialHubStateMigration : IDatabaseMigration
    {
        public int Version => 1;
        public string Description => "Initial hub-state.db schema baseline";

        public void Apply(SqliteConnection connection, SqliteTransaction transaction)
        {
            // Baseline migration: tables and legacy columns are ensured idempotently in EnsureInitAsync
            // before Migrate runs. This records version 1 in schema_version inside a transaction.
        }
    }

    private sealed class TempFileJournalMigration : IDatabaseMigration
    {
        public int Version => 2;
        public string Description => "Add temp_file_journal table for copy crash cleanup";

        public void Apply(SqliteConnection connection, SqliteTransaction transaction)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS temp_file_journal (
                    path TEXT PRIMARY KEY,
                    created_at TEXT NOT NULL
                );
                """;
            cmd.ExecuteNonQuery();
        }
    }
}
