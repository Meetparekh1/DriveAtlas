using System.Diagnostics;
using Microsoft.Data.Sqlite;
using SmartDiskHub.Application;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Domain;
using SmartDiskHub.Infrastructure;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class SqliteAndMemoryTests : IAsyncLifetime
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "SmartDiskHub-Part1-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_folder, "catalogue.db");
    private CatalogueRepository? _repo;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        _repo = new CatalogueRepository(DbPath, SqliteBudgetProfile.Low);
        await _repo.InitializeAsync(default);
    }

    public async Task DisposeAsync()
    {
        if (_repo is not null) await _repo.DisposeAsync();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private static SavedDisk SampleDisk()
    {
        var vol = new VolumeSnapshot("D:\\", "\\\\?\\Volume{part1}\\", "SER-P1", "Data", "NTFS", 100_000_000_000L, 50_000_000_000L);
        var disk = new DiskSnapshot(@"\\.\PhysicalDrive9", "NVMe", "SER-9", "SIG-9", 100_000_000_000L, ConnectionKind.Internal, [vol])
        {
            SolidState = true
        };
        return new SavedDisk(Guid.NewGuid(), "Work Drive", disk, DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Fts5TrigramTriggersSyncOnSingleRowRenameAndDelete()
    {
        var disk = SampleDisk();
        await _repo!.SaveDiskAsync(disk, default);
        var vol = disk.Evidence.Volumes[0];
        var key = CatalogueVolumeIdentity.From(vol);
        var indexed = new IndexedVolume(disk.Id, key, vol.Label, vol.MountPoint, DateTimeOffset.UtcNow, 0);

        async IAsyncEnumerable<CatalogueEntry> Seed()
        {
            await Task.Yield();
            yield return new(disk.Id, key, "Docs", "", "Docs", "", CatalogueItemKind.Folder, 0, DateTimeOffset.UtcNow);
            yield return new(disk.Id, key, "Docs/budget_2025.xlsx", "Docs", "budget_2025.xlsx", ".xlsx", CatalogueItemKind.File, 1234, DateTimeOffset.UtcNow);
        }

        await _repo.ReplaceVolumeEntriesAsync(indexed, Seed(), default);
        Assert.Single(await _repo.SearchAsync(new("udget"), default));

        // Simulate single-row USN rename (triggers must remove old trigrams & insert new ones)
        using (var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE catalogue_nodes SET name='forecast_2026.xlsx', name_norm='forecast_2026.xlsx' WHERE name='budget_2025.xlsx';";
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }

        Assert.Empty(await _repo.SearchAsync(new("udget"), default));
        Assert.Equal("forecast_2026.xlsx", Assert.Single(await _repo.SearchAsync(new("orecast"), default)).Entry.Name);

        // Simulate single-row delete (trigger must remove entry from FTS5)
        using (var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM catalogue_nodes WHERE name='forecast_2026.xlsx';";
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }

        Assert.Empty(await _repo.SearchAsync(new("orecast"), default));
    }

    [Fact]
    public async Task WriterBorrowsHalfBudgetDuringIndexingAndRestoresBaselineAfterward()
    {
        var logs = new List<string>();
        await _repo!.DisposeAsync();
        _repo = new CatalogueRepository(DbPath, SqliteBudgetProfile.Balanced, msg => { lock (logs) logs.Add(msg); });
        await _repo.InitializeAsync(default);

        var disk = SampleDisk();
        await _repo.SaveDiskAsync(disk, default);
        var vol = disk.Evidence.Volumes[0];
        var key = CatalogueVolumeIdentity.From(vol);
        var indexed = new IndexedVolume(disk.Id, key, vol.Label, vol.MountPoint, DateTimeOffset.UtcNow, 0);

        async IAsyncEnumerable<CatalogueEntry> Entries()
        {
            await Task.Yield();
            yield return new(disk.Id, key, "alpha.txt", "", "alpha.txt", ".txt", CatalogueItemKind.File, 10, DateTimeOffset.UtcNow);
        }

        await _repo.ReplaceVolumeEntriesAsync(indexed, Entries(), default);

        var diag = _repo.GetDiagnostics();
        Assert.False(diag.IsWriterBorrowed);
        Assert.Equal(SqliteBudgetProfile.Balanced.PerConnectionCacheKb, diag.ActiveWriterCacheKb);
        Assert.Contains(logs, l => l.Contains("borrowing 16384 KB", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(logs, l => l.Contains("PRAGMA shrink_memory", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ReservedInteractiveReaderServesSearchWhilePoolReadersAreBusy()
    {
        var disk = SampleDisk();
        await _repo!.SaveDiskAsync(disk, default);
        var vol = disk.Evidence.Volumes[0];
        var key = CatalogueVolumeIdentity.From(vol);
        var indexed = new IndexedVolume(disk.Id, key, vol.Label, vol.MountPoint, DateTimeOffset.UtcNow, 0);

        async IAsyncEnumerable<CatalogueEntry> Entries()
        {
            await Task.Yield();
            yield return new(disk.Id, key, "quarter_report.pdf", "", "quarter_report.pdf", ".pdf", CatalogueItemKind.File, 500, DateTimeOffset.UtcNow);
        }
        await _repo.ReplaceVolumeEntriesAsync(indexed, Entries(), default);

        // Hammer the Low pool (2 readers) with background reads while issuing an interactive search
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var backgroundTasks = Enumerable.Range(0, 6)
            .Select(_ => _repo.LoadIndexedVolumesAsync(cts.Token))
            .ToArray();

        var sw = Stopwatch.StartNew();
        var results = await _repo.SearchPageAsync(new CatalogueQuery("quarter", Interactive: true), null, cts.Token);
        sw.Stop();

        await Task.WhenAll(backgroundTasks);
        Assert.Single(results.Items);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Interactive search took too long: {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task LocalStateStoreUsesWalFullAndReconcilesPendingDeletes()
    {
        var store = new LocalStateStore(DbPath);
        var goneFile = Path.Combine(_folder, "deleted-already.txt");
        var keptFile = Path.Combine(_folder, "still-on-disk.txt");
        await File.WriteAllTextAsync(keptFile, "keep");

        var goneId = await store.BeginDeleteIntentAsync(goneFile, 42, 123, "Cleaner");
        await store.MarkDeleteSentAsync(goneId, "bin-1");
        var keptId = await store.BeginDeleteIntentAsync(keptFile, 4, 123, "Cleaner");

        // While pending/sent, they should not appear in LoadDeletedAsync (only 'done')
        Assert.Empty(await store.LoadDeletedAsync());

        // Simulate crash recovery reconciliation
        var reconciled = await store.ReconcilePendingDeletesAsync();
        Assert.Equal(2, reconciled);

        var loaded = await store.LoadDeletedAsync();
        var promoted = Assert.Single(loaded);
        Assert.Equal(goneId, promoted.Id);
        Assert.Equal(goneFile, promoted.FullPath);

        // Also check WAL mode on hub-state.db
        var hubDb = Path.Combine(_folder, "hub-state.db");
        using var conn = new SqliteConnection($"Data Source={hubDb};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode;";
        Assert.Equal("wal", Convert.ToString(cmd.ExecuteScalar())?.ToLowerInvariant());
    }
}
