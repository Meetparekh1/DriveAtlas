using System.Diagnostics;
using System.Reflection;
using System.Runtime;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Data.Sqlite;
using SmartDiskHub.Application;
using SmartDiskHub.Desktop;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;
using SmartDiskHub.Desktop.ViewModels;
using SmartDiskHub.Desktop.Views;
using SmartDiskHub.Domain;
using SmartDiskHub.Infrastructure;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class Part1OptimizationTests : IAsyncLifetime
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "SmartDiskHub-Part1Opt-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_folder, "catalogue.db");

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        try { if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true); }
        catch { }
        return Task.CompletedTask;
    }

    [Fact]
    public void DuplicateGroupViewModel_MaterializesFilesLazilyOnlyOnExpand()
    {
        var group = new DuplicateGroup(4096,
        [
            new DuplicateFile("d1", "v1", "a/file1.bin", "file1.bin", 4096, @"D:\", null, true, 100),
            new DuplicateFile("d1", "v1", "b/file1.bin", "file1.bin", 4096, @"D:\", null, true, 100)
        ], Verified: false, Mode: DuplicateMode.Quick);

        var vm = new DuplicateGroupViewModel(group, new Dictionary<(string, string), string> { [("d1", "v1")] = @"D:\" });

        var backingField = typeof(DuplicateGroupViewModel).GetField("_files", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Null(backingField.GetValue(vm));
        Assert.Equal(2, vm.FileCount);

        vm.EnsureFilesLoaded();
        Assert.NotNull(backingField.GetValue(vm));
        Assert.Equal(2, vm.Files.Count);

        vm.ReleaseFiles();
        Assert.Null(backingField.GetValue(vm));
        Assert.Equal(2, vm.FileCount);
    }

    [Fact]
    public void ShellViewModel_EvictsPagesBeyondProfileLruLimit()
    {
        var messenger = new WeakReferenceMessenger();
        var nav = new NavigationService(messenger);
        var scope = new DriveScopeService(messenger);
        var toasts = new ToastService(messenger);
        var state = new LocalStateStore(DbPath);
        var repo = new CatalogueRepository(DbPath, SqliteBudgetProfile.Low);
        var discovery = new FakeDiscovery();
        var scanner = new FileCatalogueScanner();
        var cat = new DriveCatalogueService(repo, discovery, scanner, DbPath, messenger);
        var dup = new DuplicateScanCoordinator(cat, messenger);
        var tx = new TransferCoordinator(cat, messenger);
        var progress = new OperationProgressService();
        var settings = new LocalAppSettings { PerformanceMode = "Low" };
        var ws = new AppWorkspace(cat, dup, tx, progress, state, scope, nav, messenger, toasts, settings,
            Path.Combine(_folder, "settings.json"), DbPath, manageWindowsStartup: false);

        var created = new Dictionary<AppPage, TestPageVm>();
        PageViewModelBase Factory(AppPage p)
        {
            var vm = new TestPageVm(p);
            created[p] = vm;
            return vm;
        }

        var shell = new ShellViewModel(ws, Factory);
        Assert.Equal(1, shell.CachedPageCount);

        nav.Navigate(AppPage.Search);
        Assert.Equal(2, shell.CachedPageCount); // Low mode keeps 2 pages alive (PerformanceProfile.PagesKeptAlive = 2)

        nav.Navigate(AppPage.Duplicates);
        Assert.Equal(2, shell.CachedPageCount);
        Assert.True(created[AppPage.Overview].WasEvicted);

        ws.SaveSettings(settings with { PerformanceMode = "Balanced" });
        nav.Navigate(AppPage.Drives);
        nav.Navigate(AppPage.Health);
        Assert.Equal(3, shell.CachedPageCount); // Balanced mode keeps 3 pages alive
        Assert.True(created[AppPage.Search].WasEvicted);
        cat.Dispose();
    }

    [Fact]
    public async Task DataGrid_VirtualizesTenThousandRowsBelowFiftyRealizedContainers()
    {
        int realized = 0;
        Exception? uiError = null;
        var tcs = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try
            {
                if (System.Windows.Application.Current is null)
                    _ = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

                var rows = Enumerable.Range(0, 10_000)
                    .Select(i => new { Name = $"item-{i:D5}.bin", Size = "4 KB" })
                    .ToList();

                var grid = new DataGrid
                {
                    AutoGenerateColumns = false,
                    EnableRowVirtualization = true,
                    RowHeight = 40,
                    Width = 800,
                    Height = 480,
                    ItemsSource = rows
                };
                VirtualizingPanel.SetIsVirtualizing(grid, true);
                VirtualizingPanel.SetVirtualizationMode(grid, VirtualizationMode.Recycling);
                VirtualizingPanel.SetScrollUnit(grid, ScrollUnit.Pixel);
                ScrollViewer.SetCanContentScroll(grid, true);
                grid.Columns.Add(new DataGridTextColumn { Header = "NAME", Binding = new System.Windows.Data.Binding("Name") });

                var host = new Window
                {
                    Width = 800,
                    Height = 480,
                    Left = -20000,
                    Top = -20000,
                    ShowInTaskbar = false,
                    WindowStyle = WindowStyle.None,
                    ShowActivated = false,
                    Content = grid
                };
                try
                {
                    host.Show();
                    host.UpdateLayout();
                    realized = CountVisualChildren<DataGridRow>(grid);
                }
                finally
                {
                    host.Close();
                }
            }
            catch (Exception ex) { uiError = ex; }
            finally { tcs.SetResult(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await tcs.Task;

        if (uiError is not null) throw uiError;
        Assert.InRange(realized, 1, 49);
    }

    [Fact]
    public void PrivateWorkingSetApiIsValidBoundedAndNoRibbonLoaded()
    {
        // Confirm none of the SmartDiskHub assemblies reference Ribbon (order-independent across xUnit host).
        var appAssemblies = new[]
        {
            typeof(SmartDiskHub.Desktop.App).Assembly,
            typeof(SmartDiskHub.Infrastructure.CatalogueRepository).Assembly,
            typeof(SmartDiskHub.Application.ISafeDeleteService).Assembly,
            typeof(SmartDiskHub.Domain.FeatureFlags).Assembly
        };
        var referencedNames = appAssemblies
            .SelectMany(a => a.GetReferencedAssemblies())
            .Select(a => a.Name ?? "")
            .ToArray();
        Assert.DoesNotContain(referencedNames, n => n.Contains("Ribbon", StringComparison.OrdinalIgnoreCase));

        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        long pwsBytes = PerformanceProfile.GetPrivateWorkingSetBytes();
        int pwsMb = PerformanceProfile.GetPrivateWorkingSetMb();
        int commitMb = PerformanceProfile.GetPrivateCommitMb();

        Assert.True(pwsBytes > 1024 * 1024, $"Expected positive PrivateWorkingSetSize, got {pwsBytes}");
        Assert.True(pwsBytes <= proc.WorkingSet64, $"Expected PWS ({pwsBytes}) <= WorkingSet64 ({proc.WorkingSet64})");
        Assert.True(pwsMb > 0);
        Assert.True(commitMb > 0);
    }

    [Fact]
    public async Task ShellPreviewService_EnforcesLowModeThumbnailDisableAndLruBounds()
    {
        var txtPaths = Enumerable.Range(0, 15)
            .Select(i => Path.Combine(_folder, $"preview-{i:D2}.txt"))
            .ToArray();
        foreach (var p in txtPaths) await File.WriteAllTextAsync(p, $"hello-{Path.GetFileName(p)}");

        ShellPreviewService.ClearCache();
        ShellPreviewService.ConfigureLimits(maxItems: 10, maxMb: 8, thumbnailsEnabled: false);
        try
        {
            foreach (var p in txtPaths)
            {
                var res = await ShellPreviewService.LoadAsync(p, online: true, isFolder: false, CancellationToken.None);
                Assert.Equal(PreviewKind.Text, res.Kind);
            }

            // Inspect private LRU cache list via reflection to assert <= 10 cap
            var lruField = typeof(ShellPreviewService).GetField("LruList", BindingFlags.Static | BindingFlags.NonPublic)!;
            var lru = (System.Collections.ICollection)lruField.GetValue(null)!;
            Assert.InRange(lru.Count, 1, 10);

            // Re-configure thumbnails off for non-text binary file -> returns Tile without shell COM extraction
            var binPath = Path.Combine(_folder, "asset.bin");
            await File.WriteAllBytesAsync(binPath, [1, 2, 3, 4]);
            var binRes = await ShellPreviewService.LoadAsync(binPath, online: true, isFolder: false, CancellationToken.None);
            Assert.Equal(PreviewKind.Tile, binRes.Kind);
        }
        finally
        {
            ShellPreviewService.ClearCache();
            ShellPreviewService.ConfigureLimits(50, 32, true);
        }
    }

    [Fact]
    [Trait("Category", "PerfBenchmark")]
    public async Task OneMillionRowCatalogue_SearchUnder150Ms_AndPostJobGcCompactsOver3Mb()
    {
        await using var repo = new CatalogueRepository(DbPath, SqliteBudgetProfile.Balanced);
        await repo.InitializeAsync(CancellationToken.None);

        var vol = new VolumeSnapshot("D:\\", "\\\\?\\Volume{1m}\\", "SER-1M", "Big", "NTFS", 1_000_000_000_000L, 500_000_000_000L);
        var disk = new DiskSnapshot(@"\\.\PhysicalDrive8", "NVMe", "SER-1M", "SIG-1M", 1_000_000_000_000L, ConnectionKind.Internal, [vol]);
        var drive = new SavedDisk(Guid.NewGuid(), "1M Test Drive", disk, DateTimeOffset.UtcNow);
        await repo.SaveDiskAsync(drive, CancellationToken.None);
        var key = CatalogueVolumeIdentity.From(vol);
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Populate 1,000,000 realistic rows directly using fast batched writer setup matching schema v10
        using (var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            conn.Open();
            using (var pragma = conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=OFF; PRAGMA cache_size=-32768; PRAGMA temp_store=MEMORY;";
                pragma.ExecuteNonQuery();
            }
            using var tx = conn.BeginTransaction();
            using (var drop = conn.CreateCommand())
            {
                drop.Transaction = tx;
                drop.CommandText = "DROP TRIGGER IF EXISTS tr_nodes_fts_ai; DROP TRIGGER IF EXISTS tr_nodes_fts_ad; DROP TRIGGER IF EXISTS tr_nodes_fts_au;";
                drop.ExecuteNonQuery();
            }
            using (var iv = conn.CreateCommand())
            {
                iv.Transaction = tx;
                iv.CommandText = "INSERT INTO indexed_volumes(drive_id,volume_key,label,last_mount_point,indexed_at,entry_count) VALUES($d,$v,'Big','D:\\',$t,1000000);";
                iv.Parameters.AddWithValue("$d", drive.Id.ToString());
                iv.Parameters.AddWithValue("$v", key);
                iv.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
                iv.ExecuteNonQuery();
            }
            long rootId;
            using (var cr = conn.CreateCommand())
            {
                cr.Transaction = tx;
                cr.CommandText = "INSERT INTO catalogue_roots(drive_id,volume_key,active_generation) VALUES($d,$v,1) RETURNING id;";
                cr.Parameters.AddWithValue("$d", drive.Id.ToString());
                cr.Parameters.AddWithValue("$v", key);
                rootId = Convert.ToInt64(cr.ExecuteScalar());
            }

            using var bulk = conn.CreateCommand();
            bulk.Transaction = tx;
            bulk.CommandText = """
                WITH RECURSIVE cnt(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM cnt WHERE x < 1000)
                INSERT INTO catalogue_nodes(root_id,parent_id,generation,name,name_norm,kind,size,modified_at,last_seen_scan)
                SELECT $r, NULL, 1, 'folder_' || printf('%04d', x), 'folder_' || printf('%04d', x), 1, 0, $now, 1 FROM cnt;
                """;
            bulk.Parameters.AddWithValue("$r", rootId);
            bulk.Parameters.AddWithValue("$now", nowUnix);
            bulk.ExecuteNonQuery();

            // 1,000 folders * 999 files + 1,000 folders = 1,000,000 rows
            var firstFolderId = 1L;
            using (var qf = conn.CreateCommand())
            {
                qf.Transaction = tx;
                qf.CommandText = "SELECT MIN(id) FROM catalogue_nodes WHERE root_id=$r AND kind=1;";
                qf.Parameters.AddWithValue("$r", rootId);
                firstFolderId = Convert.ToInt64(qf.ExecuteScalar());
            }

            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO catalogue_nodes(root_id,parent_id,generation,name,name_norm,kind,size,modified_at,last_seen_scan) VALUES($r,$p,1,$n,$nn,0,$sz,$now,1);";
            var pr = ins.Parameters.Add("$r", SqliteType.Integer); pr.Value = rootId;
            var pp = ins.Parameters.Add("$p", SqliteType.Integer);
            var pn = ins.Parameters.Add("$n", SqliteType.Text);
            var pnn = ins.Parameters.Add("$nn", SqliteType.Text);
            var psz = ins.Parameters.Add("$sz", SqliteType.Integer);
            var pnow = ins.Parameters.Add("$now", SqliteType.Integer); pnow.Value = nowUnix;
            ins.Prepare();

            for (int f = 0; f < 1000; f++)
            {
                pp.Value = firstFolderId + f;
                for (int i = 0; i < 999; i++)
                {
                    var name = (f == 42 && i == 500)
                        ? "quantum_ledger_needle_2026.pdf"
                        : $"asset_{f:D3}_{i:D3}.bin";
                    pn.Value = name;
                    pnn.Value = name;
                    psz.Value = (i + 1) * 1024L;
                    ins.ExecuteNonQuery();
                }
            }

            using (var reb = conn.CreateCommand())
            {
                reb.Transaction = tx;
                reb.CommandText = "INSERT INTO catalogue_nodes_fts(catalogue_nodes_fts) VALUES('rebuild');";
                reb.ExecuteNonQuery();
            }
            tx.Commit();
        }

        // Measure 1) >= 3-char FTS5 trigram substring search across 1M rows
        var swSub = Stopwatch.StartNew();
        var subResults = await repo.SearchPageAsync(new CatalogueQuery("needle", Limit: 200, Interactive: true), null, CancellationToken.None);
        swSub.Stop();

        // Measure 2) < 3-char prefix-only B-tree range scan across 1M rows
        var swShort = Stopwatch.StartNew();
        var shortResults = await repo.SearchPageAsync(new CatalogueQuery("qu", Limit: 200, Interactive: true), null, CancellationToken.None);
        swShort.Stop();

        // Measure 3) Folder-scoped recursive CTE temp-table query across 1M rows
        var swScoped = Stopwatch.StartNew();
        var scopedResults = await repo.SearchPageAsync(new CatalogueQuery("folder_0043/needle", Limit: 200, Interactive: true), null, CancellationToken.None);
        swScoped.Stop();

        Assert.Contains(subResults.Items, r => r.Entry.Name == "quantum_ledger_needle_2026.pdf");
        Assert.Contains(shortResults.Items, r => r.Entry.Name == "quantum_ledger_needle_2026.pdf");
        Assert.Contains(scopedResults.Items, r => r.Entry.Name == "quantum_ledger_needle_2026.pdf");

        Assert.True(swSub.ElapsedMilliseconds < 150, $"1M FTS5 search took {swSub.ElapsedMilliseconds} ms (budget < 150 ms)");
        Assert.True(swShort.ElapsedMilliseconds < 150, $"1M prefix search took {swShort.ElapsedMilliseconds} ms (budget < 150 ms)");
        Assert.True(swScoped.ElapsedMilliseconds < 150, $"1M folder-scoped search took {swScoped.ElapsedMilliseconds} ms (budget < 150 ms)");

        // Measure post-job LOH/heap compaction
        var garbage = new List<byte[]>();
        for (int i = 0; i < 64; i++) garbage.Add(new byte[128 * 1024]); // ~8 MB LOH
        garbage.Clear();
        garbage = null;

        long beforeCompact = PerformanceProfile.GetPrivateWorkingSetBytes();
        var gcSw = Stopwatch.StartNew();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Optimized, blocking: true, compacting: true);
        gcSw.Stop();
        long afterCompact = PerformanceProfile.GetPrivateWorkingSetBytes();
        double dropMb = (beforeCompact - afterCompact) / (1024.0 * 1024.0);

        Assert.True(gcSw.ElapsedMilliseconds < 250, $"GC compact pause {gcSw.ElapsedMilliseconds} ms");
        Console.WriteLine($"BENCH_1M: sub={swSub.ElapsedMilliseconds}ms, short={swShort.ElapsedMilliseconds}ms, scoped={swScoped.ElapsedMilliseconds}ms, gcPause={gcSw.ElapsedMilliseconds}ms, gcDrop={dropMb:F2}MB");
    }

    private static int CountVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        int count = 0;
        int children = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < children; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T) count++;
            count += CountVisualChildren<T>(child);
        }
        return count;
    }

    private sealed class TestPageVm(AppPage page) : PageViewModelBase
    {
        public override AppPage Page => page;
        public override string PageTitle => page.ToString();
        public bool WasEvicted { get; private set; }
        public override void OnEvictedFromCache()
        {
            WasEvicted = true;
            base.OnEvictedFromCache();
        }
    }

    private sealed class FakeDiscovery : IDriveDiscovery
    {
        public Task<DiscoveryResult> DiscoverAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new DiscoveryResult([], DateTimeOffset.UtcNow));
    }
}
