using Microsoft.Data.Sqlite;
using SmartDiskHub.Desktop;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Domain;
using SmartDiskHub.Infrastructure;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class Phase4StorageAndStateTests : IDisposable
{
    private readonly string _tempDir;

    public Phase4StorageAndStateTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "SmartDiskHubPhase4Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static void SeedFreelist(string dbPath, int rowCount, bool incrementalAutoVacuum)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        if (incrementalAutoVacuum)
        {
            using var av = conn.CreateCommand();
            av.CommandText = "PRAGMA auto_vacuum=INCREMENTAL; VACUUM;";
            av.ExecuteNonQuery();
        }
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS vacuum_test (id INTEGER PRIMARY KEY, payload TEXT NOT NULL);
            DELETE FROM vacuum_test;
            """;
        cmd.ExecuteNonQuery();
        using (var tx = conn.BeginTransaction())
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO vacuum_test(payload) VALUES($p);";
            var p = ins.Parameters.Add("$p", SqliteType.Text);
            ins.Prepare();
            var blob = new string('X', 2000);
            for (var i = 0; i < rowCount; i++)
            {
                p.Value = blob;
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }
        using var del = conn.CreateCommand();
        del.CommandText = "DELETE FROM vacuum_test;";
        del.ExecuteNonQuery();
    }

    [Theory]
    [InlineData(4096, 1000, 2000, 50L * 1024 * 1024, 0.25, false)] // 50% ratio, but < 50 MB
    [InlineData(4096, 15000, 100000, 50L * 1024 * 1024, 0.25, false)] // > 50 MB, but only 15% ratio
    [InlineData(4096, 12800, 51200, 50L * 1024 * 1024, 0.25, true)] // exact 50 MB and exact 25%
    [InlineData(4096, 20000, 40000, 50L * 1024 * 1024, 0.25, true)] // > 50 MB and 50%
    [InlineData(4096, 0, 1000, 0, 0.0, false)] // zero freelist
    public void ShouldRunFullVacuum_EnforcesBothByteAndRatioThresholds(
        long pageSize, long freelistCount, long pageCount,
        long minBytes, double minRatio, bool expected)
    {
        var actual = CatalogueRepository.ShouldRunFullVacuum(pageSize, freelistCount, pageCount, minBytes, minRatio);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task OptimizeStorage_ScaledVacuum_SkipsWhenBelowThreshold()
    {
        var dbPath = Path.Combine(_tempDir, "cat-skip.db");
        var flags = new FeatureFlags { ScaledVacuum = true };
        await using var repo = new CatalogueRepository(
            dbPath,
            featureFlags: flags,
            vacuumMinFreelistBytes: 50L * 1024 * 1024,
            vacuumMinFreelistRatio: 0.25);
        await repo.InitializeAsync(CancellationToken.None);
        SeedFreelist(dbPath, rowCount: 100, incrementalAutoVacuum: false);

        var result = await repo.OptimizeStorageWithResultAsync(CancellationToken.None);
        Assert.False(result.RanFullVacuum);
        Assert.True(result.RanIncrementalVacuum); // New DBs default to auto_vacuum=INCREMENTAL
        Assert.True(result.FreelistBytes >= 0);
    }

    [Fact]
    public async Task OptimizeStorage_ScaledVacuum_RunsIncrementalVacuumWhenConfigured()
    {
        var dbPath = Path.Combine(_tempDir, "cat-inc.db");
        var flags = new FeatureFlags { ScaledVacuum = true };
        await using var repo = new CatalogueRepository(
            dbPath,
            featureFlags: flags,
            vacuumMinFreelistBytes: 50L * 1024 * 1024,
            vacuumMinFreelistRatio: 0.25);
        await repo.InitializeAsync(CancellationToken.None);
        SeedFreelist(dbPath, rowCount: 100, incrementalAutoVacuum: true);

        var result = await repo.OptimizeStorageWithResultAsync(CancellationToken.None);
        Assert.False(result.RanFullVacuum);
        Assert.True(result.RanIncrementalVacuum);
        Assert.Equal(2, result.AutoVacuumMode);
    }

    [Fact]
    public async Task OptimizeStorage_ScaledVacuum_RunsFullVacuumWhenBothThresholdsMet()
    {
        var dbPath = Path.Combine(_tempDir, "cat-full.db");
        var flags = new FeatureFlags { ScaledVacuum = true };
        await using var repo = new CatalogueRepository(
            dbPath,
            featureFlags: flags,
            vacuumMinFreelistBytes: 32L * 1024, // lowered for fast unit test
            vacuumMinFreelistRatio: 0.25);
        await repo.InitializeAsync(CancellationToken.None);
        SeedFreelist(dbPath, rowCount: 120, incrementalAutoVacuum: false);

        var result = await repo.OptimizeStorageWithResultAsync(CancellationToken.None);
        Assert.True(result.RanFullVacuum);
    }

    [Fact]
    public async Task LocalStateStore_LogDeletedBatchAsync_InsertsAllInOneTransaction()
    {
        var dbPath = Path.Combine(_tempDir, "cat-batch.db");
        using var store = new LocalStateStore(dbPath);
        var entries = Enumerable.Range(1, 50)
            .Select(i => new DeletionLogEntry($@"C:\Temp\file-{i}.tmp", i * 10, "Cleaner"))
            .ToList();

        var inserted = await store.LogDeletedBatchAsync(entries);
        Assert.Equal(50, inserted);

        var loaded = await store.LoadDeletedAsync(100);
        Assert.Equal(50, loaded.Count);
        Assert.All(loaded, row => Assert.Equal("Cleaner", row.SourceTool));
    }

    [Fact]
    public async Task LocalStateStore_LogDeletedBatchAsync_RollsBackAtomicallyOnError()
    {
        var dbPath = Path.Combine(_tempDir, "cat-rollback.db");
        using var store = new LocalStateStore(dbPath);
        var entries = new[]
        {
            new DeletionLogEntry(@"C:\Temp\valid-1.tmp", 100, "Cleaner"),
            new DeletionLogEntry(@"C:\Temp\valid-2.tmp", 200, "Cleaner"),
            new DeletionLogEntry("", 300, "Cleaner") // triggers rollback
        };

        await Assert.ThrowsAsync<ArgumentException>(() => store.LogDeletedBatchAsync(entries));
        var loaded = await store.LoadDeletedAsync(100);
        Assert.Empty(loaded);
    }

    [Fact]
    public async Task LocalStateStore_PruneDeletedLogAsync_EnforcesAgeAndRowCap()
    {
        var dbPath = Path.Combine(_tempDir, "cat-prune.db");
        using var store = new LocalStateStore(dbPath);
        var now = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

        var entries = new List<DeletionLogEntry>
        {
            new(@"C:\Temp\old-1.tmp", 1, "Cleaner", DeletedAt: now.AddDays(-120)),
            new(@"C:\Temp\old-2.tmp", 2, "Cleaner", DeletedAt: now.AddDays(-91)),
            new(@"C:\Temp\keep-1.tmp", 3, "Cleaner", DeletedAt: now.AddDays(-30)),
            new(@"C:\Temp\keep-2.tmp", 4, "Cleaner", DeletedAt: now.AddDays(-10)),
            new(@"C:\Temp\keep-3.tmp", 5, "Cleaner", DeletedAt: now.AddDays(-2)),
            new(@"C:\Temp\keep-4.tmp", 6, "Cleaner", DeletedAt: now.AddDays(-1))
        };
        await store.LogDeletedBatchAsync(entries);

        var pruned = await store.PruneDeletedLogAsync(maxAgeDays: 90, maxRows: 3, now: now);
        Assert.Equal(3, pruned); // 2 expired + 1 over maxRows=3

        var remaining = await store.LoadDeletedAsync(50);
        Assert.Equal(3, remaining.Count);
        Assert.Contains(remaining, r => r.Name == "keep-4.tmp");
        Assert.Contains(remaining, r => r.Name == "keep-3.tmp");
        Assert.Contains(remaining, r => r.Name == "keep-2.tmp");
    }

    [Fact]
    public void LocalStateStore_Dispose_IsIdempotent()
    {
        var dbPath = Path.Combine(_tempDir, "cat-dispose.db");
        var store = new LocalStateStore(dbPath);
        store.Dispose();
        store.Dispose();
    }

    [Fact]
    public void TrayService_ShouldRecordTemperature_EnforcesDeltaAndInterval()
    {
        using var tray = new TrayService();
        var t0 = new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);

        // First reading always recorded
        Assert.True(tray.ShouldRecordTemperature(@"\\.\PhysicalDrive0", 40, t0));
        tray.MarkTemperatureRecorded(@"\\.\PhysicalDrive0", 40, t0);

        // Delta >= 2C even when < 30 min -> record immediately to catch overheat spikes
        Assert.True(tray.ShouldRecordTemperature(@"\\.\PhysicalDrive0", 45, t0.AddMinutes(29)));

        // >= 30 min heartbeat even when |delta| < 2C -> record to keep 24h chart complete
        Assert.True(tray.ShouldRecordTemperature(@"\\.\PhysicalDrive0", 41, t0.AddMinutes(35)));

        // Steady temp within 30 min -> skip
        Assert.False(tray.ShouldRecordTemperature(@"\\.\PhysicalDrive0", 40, t0.AddMinutes(5)));

        // >= 30 min AND |delta| >= 2C -> record
        Assert.True(tray.ShouldRecordTemperature(@"\\.\PhysicalDrive0", 42, t0.AddMinutes(30)));

        // Independent drive has no prior reading -> record
        Assert.True(tray.ShouldRecordTemperature(@"\\.\PhysicalDrive1", 40, t0.AddMinutes(1)));
    }

    [Fact]
    public async Task SettingsStore_ReadsFromMemoryAndDebouncesAtomicSave()
    {
        var settingsPath = Path.Combine(_tempDir, "settings.json");
        using var store = new SettingsStore(settingsPath, new LocalAppSettings(), TimeSpan.FromMilliseconds(120));

        // Multiple rapid updates stay in memory immediately
        store.Update(store.Current with { PauseTemperature = 55 });
        store.Update(store.Current with { PauseTemperature = 62 });
        store.Update(store.Current with { PauseTemperature = 70 });

        Assert.Equal(70, store.Current.PauseTemperature);
        Assert.False(File.Exists(settingsPath));

        // After debounce window, latest value is atomically saved once
        await Task.Delay(350);
        Assert.True(File.Exists(settingsPath));
        var reloaded = LocalAppSettings.Load(settingsPath);
        Assert.Equal(70, reloaded.PauseTemperature);
    }
}
