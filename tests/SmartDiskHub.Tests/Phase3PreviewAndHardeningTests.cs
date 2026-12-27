using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Application;
using SmartDiskHub.Desktop;
using SmartDiskHub.Desktop.Controls;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.ViewModels;
using SmartDiskHub.Domain;
using SmartDiskHub.Domain.Safety;
using SmartDiskHub.Infrastructure;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class Phase3PreviewAndHardeningTests : IDisposable
{
    private readonly string _tempRoot;

    public Phase3PreviewAndHardeningTests()
    {
        // Use a dedicated folder under the system temp root; note Temp under LocalAppData is treated as disallowed for empty folders.
        _tempRoot = Path.Combine(Path.GetTempPath(), "SmartDiskHubPhase3Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    private sealed class FakeSafeDeleteService(bool recycleBinAvailable = true, Func<string, bool>? shouldSucceed = null) : ISafeDeleteService
    {
        public List<IReadOnlyList<string>> RecordedBatches { get; } = [];
        public List<DeletionScope> RecordedScopes { get; } = [];
        public List<SafeDeleteOptions> RecordedOptions { get; } = [];

        public bool IsRecycleBinAvailable(string path, out string reason)
        {
            reason = recycleBinAvailable ? "Available" : "No Recycle Bin (fake)";
            return recycleBinAvailable;
        }

        public Task<SafeDeleteResult> DeleteAsync(
            IEnumerable<string> paths,
            DeletionScope scope,
            SafeDeleteOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var list = paths.ToList();
            RecordedBatches.Add(list);
            RecordedScopes.Add(scope);
            RecordedOptions.Add(options ?? SafeDeleteOptions.Default);

            var succeeded = new List<string>();
            var failed = new List<DeleteFailedItem>();
            long reclaimed = 0;

            foreach (var p in list)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (shouldSucceed is null || shouldSucceed(p))
                {
                    succeeded.Add(p);
                    if (File.Exists(p)) reclaimed += new FileInfo(p).Length;
                }
                else
                {
                    failed.Add(new DeleteFailedItem(p, "Simulated failure"));
                }
            }

            return Task.FromResult(new SafeDeleteResult(
                succeeded,
                failed,
                [],
                RequiresPermanentConfirmation: !recycleBinAvailable && !(options?.ConfirmPermanentDelete ?? false),
                reclaimed));
        }
    }

    private sealed class FakeDiscovery : IDriveDiscovery
    {
        public Task<DiscoveryResult> DiscoverAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new DiscoveryResult([], DateTimeOffset.UtcNow));
    }

    private async Task<AppWorkspace> CreateWorkspaceAsync(ISafeDeleteService safeDelete)
    {
        var dbPath = Path.Combine(_tempRoot, "state_" + Guid.NewGuid().ToString("N") + ".db");
        var settingsPath = Path.Combine(_tempRoot, "settings_" + Guid.NewGuid().ToString("N") + ".json");
        var flags = new FeatureFlags { SafeDeleteService = true };
        var messenger = new WeakReferenceMessenger();
        var repo = new CatalogueRepository(dbPath, SqliteBudgetProfile.Low);
        await repo.InitializeAsync(CancellationToken.None);
        var stateStore = new LocalStateStore(dbPath);
        var catalogue = new DriveCatalogueService(repo, new FakeDiscovery(), new FileCatalogueScanner(), dbPath, messenger);
        var progress = new OperationProgressService();
        var dupes = new DuplicateScanCoordinator(catalogue, messenger, null, progress, safeDelete, flags);
        var transfers = new TransferCoordinator(catalogue, messenger);
        var driveScope = new DriveScopeService(messenger);
        var nav = new NavigationService(messenger);
        var toasts = new ToastService(messenger);
        var settings = new LocalAppSettings();

        return new AppWorkspace(
            catalogue, dupes, transfers, progress, stateStore, driveScope, nav, messenger, toasts,
            settings, settingsPath, dbPath, manageWindowsStartup: false, featureFlags: flags, safeDelete: safeDelete);
    }

    [Fact]
    public async Task Cleaner_CategorizesBakOldSeparately_SkipsOfficeLock_AndEnforces24hMinAge()
    {
        var scanDir = Path.Combine(_tempRoot, "cleaner-scan");
        Directory.CreateDirectory(scanDir);

        var oldTmp = Path.Combine(scanDir, "old.tmp");
        var freshTmp = Path.Combine(scanDir, "fresh.tmp");
        var oldBak = Path.Combine(scanDir, "doc.bak");
        var oldOld = Path.Combine(scanDir, "config.old");
        var officeLock = Path.Combine(scanDir, "~$report.docx");
        var openTmp = Path.Combine(scanDir, "inuse.tmp");

        foreach (var f in new[] { oldTmp, freshTmp, oldBak, oldOld, officeLock, openTmp })
            await File.WriteAllTextAsync(f, "data");

        var oldTime = DateTime.UtcNow.AddHours(-30);
        File.SetLastWriteTimeUtc(oldTmp, oldTime);
        File.SetLastWriteTimeUtc(oldBak, oldTime);
        File.SetLastWriteTimeUtc(oldOld, oldTime);
        File.SetLastWriteTimeUtc(officeLock, oldTime);
        File.SetLastWriteTimeUtc(openTmp, oldTime);
        // freshTmp stays at UtcNow

        using var openHandle = new FileStream(openTmp, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var cleaner = new StorageCleanerService();
        var items = await cleaner.ScanAsync(scanDir, new CleanerScanOptions(), null, CancellationToken.None);

        Assert.Contains(items, i => i.Name == "old.tmp" && i.Category == StorageCleanerService.CategoryTempJunk);
        Assert.DoesNotContain(items, i => i.Name == "fresh.tmp");
        // Scanning avoids exclusive file opens; locked files are handled safely during deletion.
        Assert.Contains(items, i => i.Name == "inuse.tmp" && i.Category == StorageCleanerService.CategoryTempJunk);
        Assert.DoesNotContain(items, i => i.Name == "~$report.docx");
        Assert.Contains(items, i => i.Name == "doc.bak" && i.Category == StorageCleanerService.CategoryBackupAndOld);
        Assert.Contains(items, i => i.Name == "config.old" && i.Category == StorageCleanerService.CategoryBackupAndOld);
    }

    [Fact]
    public async Task CleanerViewModel_DefaultUncheckedCategories_UsesPreview_AndLogsOnlySucceededPaths()
    {
        var fileOk = Path.Combine(_tempRoot, "ok.tmp");
        var fileFail = Path.Combine(_tempRoot, "fail.tmp");
        var fileUnchecked = Path.Combine(_tempRoot, "keep.tmp");
        await File.WriteAllTextAsync(fileOk, "111");
        await File.WriteAllTextAsync(fileFail, "222");
        await File.WriteAllTextAsync(fileUnchecked, "333");

        var fake = new FakeSafeDeleteService(recycleBinAvailable: true, shouldSucceed: p => !string.Equals(p, fileFail, StringComparison.OrdinalIgnoreCase));
        using var ws = await CreateWorkspaceAsync(fake);

        DeletePreviewRequest? captured = null;
        ws.DeletePreviewCallback = req =>
        {
            captured = req;
            // User unchecks keep.tmp inside preview
            return new DeletePreviewResult(true, false, [fileOk, fileFail]);
        };

        var vm = new CleanerViewModel(ws);
        Assert.False(vm.Categories.Single(c => c.Name == "Backup & old files (review)").IsChecked);
        Assert.False(vm.Categories.Single(c => c.Name == "Empty folders").IsChecked);
        Assert.True(vm.Categories.Single(c => c.Name == "Temp & junk files").IsChecked);

        var tempCat = vm.Categories.Single(c => c.Name == "Temp & junk files");
        tempCat.Items.Add(new CleanerCandidate("ok.tmp", fileOk, StorageCleanerService.CategoryTempJunk, 3, false, DateTimeOffset.UtcNow.AddDays(-2)));
        tempCat.Items.Add(new CleanerCandidate("fail.tmp", fileFail, StorageCleanerService.CategoryTempJunk, 3, false, DateTimeOffset.UtcNow.AddDays(-2)));
        tempCat.Items.Add(new CleanerCandidate("keep.tmp", fileUnchecked, StorageCleanerService.CategoryTempJunk, 3, false, DateTimeOffset.UtcNow.AddDays(-2)));

        await vm.CleanSelectedCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.True(captured!.AllowItemSelection);
        Assert.Equal(3, captured.Items.Count);
        Assert.Single(fake.RecordedBatches);
        Assert.Equal(2, fake.RecordedBatches[0].Count);
        Assert.Contains(fileOk, fake.RecordedBatches[0]);
        Assert.Contains(fileFail, fake.RecordedBatches[0]);

        var logged = await ws.StateStore.LoadDeletedAsync(50);
        Assert.Single(logged);
        Assert.Equal(fileOk, logged[0].FullPath);
    }

    [Fact]
    public async Task DuplicatesViewModel_WiresSkipSystemAndKeepNewestRules()
    {
        var fake = new FakeSafeDeleteService();
        using var ws = await CreateWorkspaceAsync(fake);
        var vm = new DuplicatesViewModel(ws);

        Assert.True(vm.RuleSkipSystem);
        Assert.True(ws.Duplicates.SkipSystemAndHidden);
        Assert.True(vm.RuleKeepNewest);
        Assert.True(ws.Duplicates.AutoKeepNewest);

        vm.RuleSkipSystem = false;
        Assert.False(ws.Duplicates.SkipSystemAndHidden);

        var older = Path.Combine(_tempRoot, "older.bin");
        var newer = Path.Combine(_tempRoot, "newer.bin");
        await File.WriteAllTextAsync(older, "abc");
        await File.WriteAllTextAsync(newer, "abc");
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddDays(-5));
        File.SetLastWriteTimeUtc(newer, DateTime.UtcNow.AddDays(-1));

        var dfOld = new DuplicateFile("d1", "v1", "older.bin", "older.bin", 3, _tempRoot, "HASH", true, LastWriteUtcTicks: File.GetLastWriteTimeUtc(older).Ticks);
        var dfNew = new DuplicateFile("d1", "v1", "newer.bin", "newer.bin", 3, _tempRoot, "HASH", true, LastWriteUtcTicks: File.GetLastWriteTimeUtc(newer).Ticks);
        var group = new DuplicateGroupViewModel(
            new DuplicateGroup(3, [dfOld, dfNew], Verified: true, DuplicateMode.Exact),
            new Dictionary<(string, string), string> { [("d1", "v1")] = _tempRoot });

        ws.Duplicates.Groups.Add(group);
        ws.Duplicates.SelectedDuplicateGroup = group;

        var rowOld = group.Files.Single(f => f.Location == older);
        var rowNew = group.Files.Single(f => f.Location == newer);
        Assert.True(rowOld.Selected);
        Assert.False(rowNew.Selected);
    }

    [Fact]
    public async Task CompareViewModel_ShowsPreview_UsesSafeDelete_AndLogsOnlySucceededPaths()
    {
        var fileOk = Path.Combine(_tempRoot, "cmp-ok.txt");
        var fileFail = Path.Combine(_tempRoot, "cmp-fail.txt");
        await File.WriteAllTextAsync(fileOk, "hello");
        await File.WriteAllTextAsync(fileFail, "world");

        var fake = new FakeSafeDeleteService(recycleBinAvailable: true, shouldSucceed: p => string.Equals(p, fileOk, StringComparison.OrdinalIgnoreCase));
        using var ws = await CreateWorkspaceAsync(fake);

        DeletePreviewRequest? captured = null;
        ws.DeletePreviewCallback = req =>
        {
            captured = req;
            return new DeletePreviewResult(true, false, [fileOk, fileFail]);
        };

        var vm = new CompareViewModel(ws);
        vm.CompareResults.Add(new FolderCompareItemViewModel(new FolderCompareItem(
            FolderCompareMatchKind.Duplicate, "cmp-ok.txt", "cmp-ok.txt", fileOk, 5, "cmp-ok.txt", fileOk, 5, true)) { Selected = true });
        vm.CompareResults.Add(new FolderCompareItemViewModel(new FolderCompareItem(
            FolderCompareMatchKind.Duplicate, "cmp-fail.txt", "cmp-fail.txt", fileFail, 5, "cmp-fail.txt", fileFail, 5, true)) { Selected = true });

        await vm.DeleteCheckedBCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal(2, captured!.Items.Count);
        Assert.Equal(DeletionScope.UserConfirmedCompare, Assert.Single(fake.RecordedScopes));

        var logged = await ws.StateStore.LoadDeletedAsync(50);
        Assert.Single(logged);
        Assert.Equal(fileOk, logged[0].FullPath);
    }

    [Fact]
    public async Task SyncService_BlocksUnconfirmedDeleteExtra_AndRespectsCancellation()
    {
        var dstDir = Path.Combine(_tempRoot, "sync-dst");
        Directory.CreateDirectory(dstDir);
        var extra = Path.Combine(dstDir, "extra.txt");
        await File.WriteAllTextAsync(extra, "extra");

        var fake = new FakeSafeDeleteService();
        var flags = new FeatureFlags { SafeDeleteService = true };
        var sync = new FolderSyncService(new WindowsCopyService(), fake, flags);
        var plan = new SyncPlan([new SyncPlanItem("extra.txt", "", extra, SyncActionKind.DeleteExtra, 5)], 0, 0);

        var unconfirmed = await sync.ExecutePlanAsync(plan, verify: true, null, CancellationToken.None, confirmDeleteExtra: false);
        Assert.Equal(0, unconfirmed.Deleted);
        Assert.Single(unconfirmed.BlockedDeleteItems!);
        Assert.Empty(fake.RecordedBatches);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            sync.ExecutePlanAsync(plan, verify: true, null, cts.Token, confirmDeleteExtra: true));
    }

    [Fact]
    public async Task SyncViewModel_TruncatesPreviewTo15_AndWarnsWhenNoRecycleBin()
    {
        var srcDir = Path.Combine(_tempRoot, "sync-vm-src");
        var dstDir = Path.Combine(_tempRoot, "sync-vm-dst");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);

        for (int i = 0; i < 20; i++)
            await File.WriteAllTextAsync(Path.Combine(dstDir, $"extra_{i:D2}.txt"), "x");

        var fake = new FakeSafeDeleteService(recycleBinAvailable: false);
        using var ws = await CreateWorkspaceAsync(fake);

        DeletePreviewRequest? captured = null;
        ws.DeletePreviewCallback = req =>
        {
            captured = req;
            return DeletePreviewResult.Cancelled; // user cancels
        };

        var vm = new SyncViewModel(ws);
        var card = new SyncProfileCardVm(
            new SyncProfileRecord("p1", "Test Sync", srcDir, dstDir, null, null, "Daily · 2:00 AM", true, DeleteExtra: true, VerifyCopy: true),
            "Test Sync", srcDir, dstDir, "Not set", false, "Daily · 2:00 AM", "On", "ok", []);

        await vm.RunJobCommand.ExecuteAsync(card);

        Assert.NotNull(captured);
        Assert.Equal(20, captured!.Items.Count);
        Assert.Equal(15, captured.MaxDisplayedItems);
        Assert.True(captured.RequiresPermanentConfirmation);
        Assert.Contains("no Recycle Bin", captured.RecycleBinWarning, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fake.RecordedBatches);
    }
}
