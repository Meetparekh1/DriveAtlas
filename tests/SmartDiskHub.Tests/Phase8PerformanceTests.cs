using System.Collections.Specialized;
using System.IO;
using System.Windows.Media;
using SmartDiskHub.Desktop;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Domain;
using SmartDiskHub.Infrastructure;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class Phase8PerformanceTests
{
    [Fact]
    public void RangeObservableCollection_AddRange_RaisesSingleResetAndRangeAdded()
    {
        var col = new RangeObservableCollection<int>();
        var events = new List<NotifyCollectionChangedAction>();
        IReadOnlyList<int>? batchSeen = null;

        col.CollectionChanged += (_, e) => events.Add(e.Action);
        col.RangeAdded += batch => batchSeen = batch;

        col.AddRange(Enumerable.Range(1, 500));

        Assert.Equal(500, col.Count);
        Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Reset, events[0]);
        Assert.NotNull(batchSeen);
        Assert.Equal(500, batchSeen!.Count);
    }

    [Fact]
    public void HealthMonitor_PollIntervals_MatchPerformanceProfiles()
    {
        Assert.Equal(TimeSpan.FromMinutes(30), HealthMonitor.GetPollInterval("Low"));
        Assert.Equal(TimeSpan.FromMinutes(10), HealthMonitor.GetPollInterval("Balanced"));
        Assert.Equal(TimeSpan.FromMinutes(5), HealthMonitor.GetPollInterval("High"));
        Assert.Equal(TimeSpan.FromMinutes(10), HealthMonitor.GetPollInterval(null));
    }

    [Fact]
    public void HealthMonitor_ShouldPollDrive_SkipsIdleOver10MinutesWhenSkipSleeping()
    {
        using var monitor = new HealthMonitor();
        var disk = new DiskSnapshot(@"\\.\PhysicalDrive99", "Test SSD", "S1", "SIG", 1_000_000, ConnectionKind.Internal, []);
        var now = DateTimeOffset.UtcNow;

        // First sighting (no history) -> allowed
        Assert.True(monitor.ShouldPollDrive(disk, skipSleeping: true, now));

        // Recent I/O (2 min ago) -> allowed
        monitor.RecordDriveActivity(disk.DevicePath, now.AddMinutes(-2));
        Assert.True(monitor.ShouldPollDrive(disk, skipSleeping: true, now));

        // Idle for 11 min -> skipped when skipSleeping is true
        monitor.RecordDriveActivity(disk.DevicePath, now.AddMinutes(-11));
        Assert.False(monitor.ShouldPollDrive(disk, skipSleeping: true, now));

        // Allowed when skipSleeping is false
        Assert.True(monitor.ShouldPollDrive(disk, skipSleeping: false, now));
    }

    [Fact]
    public void GlassBackdropService_MaxRenderBudgetIs30Ms_AndNeedsRebuildInitially()
    {
        Assert.Equal(30.0, GlassBackdropService.MaxRenderBudgetMs);
        var svc = new GlassBackdropService();
        Assert.True(svc.NeedsRebuild(1440, 900, 1.0, 1.0));
    }

    [Fact]
    public async Task Search_MatchInFolderNames_IsOptIn()
    {
        var tempDir = Directory.CreateTempSubdirectory("sdh-p8-search-");
        try
        {
            var dbPath = Path.Combine(tempDir.FullName, "catalogue.db");
            await using var repo = new CatalogueRepository(dbPath);
            await repo.InitializeAsync(CancellationToken.None);

            var driveId = Guid.NewGuid();
            var vol = new VolumeSnapshot("Z:\\", "VOL-GUID-1", "SER1", "Data", "NTFS", 1_000_000, 500_000);
            var disk = new DiskSnapshot("DEV1", "Test", "SER1", "SIG1", 1_000_000, ConnectionKind.Internal, [vol]);
            await repo.SaveDiskAsync(new SavedDisk(driveId, "Test", disk, DateTimeOffset.UtcNow), CancellationToken.None);

            var volKey = CatalogueVolumeIdentity.From(vol);
            var indexedVol = new IndexedVolume(driveId, volKey, "Data", "Z:\\", DateTimeOffset.UtcNow, 2);

            async IAsyncEnumerable<CatalogueEntry> Entries()
            {
                yield return new CatalogueEntry(driveId, volKey, "UniqueFolderToken", "", "UniqueFolderToken", "", CatalogueItemKind.Folder, 0, DateTimeOffset.UtcNow);
                yield return new CatalogueEntry(driveId, volKey, "UniqueFolderToken/photo.jpg", "UniqueFolderToken", "photo.jpg", "jpg", CatalogueItemKind.File, 1234, DateTimeOffset.UtcNow);
                await Task.CompletedTask;
            }

            await repo.ReplaceVolumeEntriesAsync(indexedVol, Entries(), CancellationToken.None);

            var nameOnly = await repo.SearchPageAsync(new CatalogueQuery("UniqueFolderToken", Kind: CatalogueItemKind.File, MatchInFolderNames: false), null, CancellationToken.None);
            Assert.Empty(nameOnly.Items);

            var withFolders = await repo.SearchPageAsync(new CatalogueQuery("UniqueFolderToken", Kind: CatalogueItemKind.File, MatchInFolderNames: true), null, CancellationToken.None);
            Assert.Single(withFolders.Items);
            Assert.Equal("photo.jpg", withFolders.Items[0].Entry.Name);
        }
        finally
        {
            try { tempDir.Delete(true); } catch { }
        }
    }

    [Fact]
    public void HashingIoCap_DefaultsOff_WithSuggestedSsdAndHddCaps()
    {
        var flags = FeatureFlags.Default;
        Assert.False(flags.HashingIoCap);

        var settings = new LocalAppSettings();
        Assert.False(settings.LimitHashingReadSpeed);
        Assert.Equal(150, settings.HashingMaxReadMiBpsSsd);
        Assert.Equal(50, settings.HashingMaxReadMiBpsHdd);
    }

    [Fact]
    public void EstimateRamMb_ScalesWithRealWindowSizeAndDpi()
    {
        var profile = PerformanceProfile.For(PerformanceMode.Balanced);
        var (idleSmall, _) = profile.EstimateRamMb(1280, 720, 1.0, glassActive: true);
        var (idle4K, _) = profile.EstimateRamMb(3840, 2160, 2.0, glassActive: true);
        Assert.True(idle4K >= idleSmall, $"Expected 4K@2x ({idle4K} MB) >= 720p@1x ({idleSmall} MB)");
    }

    [Fact]
    public void AllPageViewModelsWithSubscriptions_UnregisterInOnEvictedFromCache()
    {
        var vmDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "src", "SmartDiskHub.Desktop", "ViewModels"));
        var pageVms = Directory.GetFiles(vmDir, "*ViewModel.cs")
            .Where(p => !Path.GetFileName(p).Equals("ShellViewModel.cs", StringComparison.OrdinalIgnoreCase)
                        && !Path.GetFileName(p).Equals("PageViewModelBase.cs", StringComparison.OrdinalIgnoreCase));

        foreach (var file in pageVms)
        {
            var text = File.ReadAllText(file);
            if (!text.Contains("Messenger.Register", StringComparison.Ordinal)) continue;
            Assert.Contains("override void OnEvictedFromCache()", text);
            Assert.Contains("Messenger.UnregisterAll(this)", text);
        }
    }
}
