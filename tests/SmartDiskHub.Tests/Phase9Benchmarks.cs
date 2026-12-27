using System.Diagnostics;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Application;
using SmartDiskHub.Desktop;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;
using SmartDiskHub.Desktop.ViewModels;
using SmartDiskHub.Domain;
using SmartDiskHub.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace SmartDiskHub.Tests;

/// <summary>
/// Non-blocking Phase 9.2 benchmark and memory-leak verification suite.
/// Invoked by tools/Run-Phase9Benchmarks.ps1 with SDH_RUN_PHASE9_BENCHMARKS=1.
/// </summary>
public sealed class Phase9Benchmarks(ITestOutputHelper output)
{
    private static bool IsEnabled() =>
        string.Equals(Environment.GetEnvironmentVariable("SDH_RUN_PHASE9_BENCHMARKS"), "1", StringComparison.Ordinal);

    [Fact]
    [Trait("Category", "Benchmark")]
    public void DuplicateScan_TwentyThousandGroups_AddRangeUnder50Ms()
    {
        if (!IsEnabled())
        {
            output.WriteLine("Skipped (set SDH_RUN_PHASE9_BENCHMARKS=1 or run tools/Run-Phase9Benchmarks.ps1).");
            return;
        }

        const int groupCount = 20_000;
        var mounts = new Dictionary<(string, string), string> { [("d1", "v1")] = @"C:\Bench" };
        var batch = new List<DuplicateGroupViewModel>(groupCount);
        for (var i = 0; i < groupCount; i++)
        {
            var f1 = new DuplicateFile("d1", "v1", $"a-{i}.bin", $"f/{i}/a.bin", 1024 + i, @"C:\Bench", $"H{i}", true);
            var f2 = new DuplicateFile("d1", "v1", $"b-{i}.bin", $"f/{i}/b.bin", 1024 + i, @"C:\Bench", $"H{i}", true);
            batch.Add(new DuplicateGroupViewModel(new DuplicateGroup(1024 + i, [f1, f2], true, DuplicateMode.Exact), mounts));
        }

        var collection = new RangeObservableCollection<DuplicateGroupViewModel>();
        var notifyCount = 0;
        var rangeAddedCount = 0;
        collection.CollectionChanged += (_, _) => notifyCount++;
        collection.RangeAdded += added => rangeAddedCount += added.Count;

        var sw = Stopwatch.StartNew();
        collection.AddRange(batch);
        sw.Stop();

        output.WriteLine($"Added {collection.Count:N0} duplicate groups in {sw.Elapsed.TotalMilliseconds:F2} ms (CollectionChanged={notifyCount}, RangeAdded={rangeAddedCount}).");
        Assert.Equal(groupCount, collection.Count);
        Assert.Equal(1, notifyCount);
        Assert.Equal(groupCount, rangeAddedCount);
        Assert.True(sw.Elapsed.TotalMilliseconds < 50.0,
            $"20,000-group AddRange took {sw.Elapsed.TotalMilliseconds:F2} ms (target < 50 ms).");
    }

    [Fact]
    [Trait("Category", "Benchmark")]
    public async Task Navigation_FiftyCycles_EvictedPagesDoNotLeak()
    {
        if (!IsEnabled())
        {
            output.WriteLine("Skipped (set SDH_RUN_PHASE9_BENCHMARKS=1 or run tools/Run-Phase9Benchmarks.ps1).");
            return;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "sdh-p9-leak-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "state.db");
            var settingsPath = Path.Combine(tempDir, "settings.json");
            var messenger = new WeakReferenceMessenger();
            var repo = new CatalogueRepository(dbPath, SqliteBudgetProfile.Low);
            await repo.InitializeAsync(CancellationToken.None);
            using var stateStore = new LocalStateStore(dbPath);
            var catalogue = new DriveCatalogueService(repo, new FakeDiscovery(), new FileCatalogueScanner(), dbPath, messenger);
            var progress = new OperationProgressService();
            var dupes = new DuplicateScanCoordinator(catalogue, messenger, null, progress);
            var transfers = new TransferCoordinator(catalogue, messenger);
            var driveScope = new DriveScopeService(messenger);
            var nav = new NavigationService(messenger);
            var toasts = new ToastService(messenger);
            var settings = new LocalAppSettings { PerformanceMode = "Low" };

            using var ws = new AppWorkspace(
                catalogue, dupes, transfers, progress, stateStore, driveScope, nav, messenger, toasts,
                settings, settingsPath, dbPath, manageWindowsStartup: false);

            var weakRefs = new List<WeakReference<PageViewModelBase>>();
            PageViewModelBase Factory(AppPage page)
            {
                PageViewModelBase vm = page switch
                {
                    AppPage.Overview => new OverviewViewModel(ws),
                    AppPage.Drives => new DrivesViewModel(ws),
                    AppPage.Search => new SearchViewModel(ws),
                    AppPage.Duplicates => new DuplicatesViewModel(ws),
                    AppPage.Compare => new CompareViewModel(ws),
                    AppPage.Analyzer => new AnalyzerViewModel(ws),
                    AppPage.Transfers => new TransfersViewModel(ws),
                    AppPage.Sync => new SyncViewModel(ws),
                    AppPage.Health => new HealthViewModel(ws),
                    AppPage.Cleaner => new CleanerViewModel(ws),
                    AppPage.Settings => new SettingsViewModel(ws),
                    AppPage.ThemeLab => new ThemeLabViewModel(ws),
                    _ => new OverviewViewModel(ws)
                };
                weakRefs.Add(new WeakReference<PageViewModelBase>(vm));
                return vm;
            }

            var shell = new ShellViewModel(ws, Factory);

            // Cycle through pages 50 times so LRU eviction drops older instances.
            var pages = new[]
            {
                AppPage.Overview, AppPage.Drives, AppPage.Search, AppPage.Duplicates,
                AppPage.Compare, AppPage.Analyzer, AppPage.Transfers, AppPage.Sync,
                AppPage.Health, AppPage.Cleaner, AppPage.Settings, AppPage.ThemeLab
            };

            for (var i = 0; i < 50; i++)
                nav.Navigate(pages[i % pages.Length]);

            // Force GC of evicted page instances.
            for (var g = 0; g < 3; g++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            var alive = weakRefs.Count(wr => wr.TryGetTarget(out _));
            output.WriteLine($"After 50 navigations: {alive} of {weakRefs.Count} created page instances still alive (Low LRU cache holds 1).");
            Assert.True(alive <= 2, $"Expected evicted page VMs to be collected, but {alive} remain alive (cached={shell.CachedPageCount}).");
            await repo.DisposeAsync();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); }
            catch { }
        }
    }

    private sealed class FakeDiscovery : IDriveDiscovery
    {
        public Task<DiscoveryResult> DiscoverAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new DiscoveryResult([], DateTimeOffset.UtcNow));
    }
}
