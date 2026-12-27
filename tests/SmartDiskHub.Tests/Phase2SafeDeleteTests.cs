using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Application;
using SmartDiskHub.Desktop;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Domain;
using SmartDiskHub.Domain.Safety;
using SmartDiskHub.Infrastructure;
using SmartDiskHub.Infrastructure.SafeDelete;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class Phase2SafeDeleteTests : IDisposable
{
    private readonly string _tempDir;
    private readonly PathSafetyGuard _realGuard;

    public Phase2SafeDeleteTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sdh-phase2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        var configPath = Path.Combine(AppContext.BaseDirectory, "config", "safety-rules.json");
        _realGuard = PathSafetyGuard.LoadFromFile(configPath);
        Assert.False(_realGuard.IsFailClosed);
    }

    public void Dispose()
    {
        try { Directory.Delete(ToExtendedLengthPathIfLong(_tempDir), recursive: true); }
        catch { /* best effort */ }
    }

    [Fact]
    public async Task BlockedItem_IsRecordedWithReasonCode_AndNeverCallsExecutor()
    {
        var probe = new FakeRecycleBinProbe(true);
        var executor = new FakeFileOperationExecutor();
        var service = new WindowsSafeDeleteService(_realGuard, probe, executor);

        var protectedPath = @"C:\Windows\System32\cmd.exe";
        var sysExtPath = Path.Combine(_tempDir, "lib.dll");
        await File.WriteAllTextAsync(sysExtPath, "binary");

        var result = await service.DeleteAsync(
            [protectedPath, sysExtPath],
            DeletionScope.AutoCleaner);

        Assert.Empty(result.SucceededPaths);
        Assert.Empty(result.FailedItems);
        Assert.False(result.RequiresPermanentConfirmation);
        Assert.Equal(0, result.ReclaimedBytes);
        Assert.Empty(executor.Calls);

        Assert.Equal(2, result.BlockedItems.Count);
        Assert.Contains(result.BlockedItems, b => b.Path == protectedPath && b.ReasonCode == SafetyReasonCode.ProtectedFolder);
        Assert.Contains(result.BlockedItems, b => b.Path == sysExtPath && b.ReasonCode == SafetyReasonCode.SystemExtension);
        Assert.True(File.Exists(sysExtPath));
    }

    [Fact]
    public async Task NoRecycleBin_WithoutConfirmation_ReturnsRequiresPermanentConfirmation_AndDoesNotDelete()
    {
        var file = Path.Combine(_tempDir, "keep-safe.txt");
        await File.WriteAllTextAsync(file, "important-data");

        var probe = new FakeRecycleBinProbe(false, "Removable FAT32 drive has no Recycle Bin.");
        var executor = new FakeFileOperationExecutor();
        var service = new WindowsSafeDeleteService(_realGuard, probe, executor);

        var result = await service.DeleteAsync(
            [file],
            DeletionScope.UserConfirmedDuplicates,
            new SafeDeleteOptions { ConfirmPermanentDelete = false });

        Assert.True(result.RequiresPermanentConfirmation);
        Assert.Empty(result.SucceededPaths);
        Assert.Empty(result.BlockedItems);
        Assert.Equal(0, result.ReclaimedBytes);
        Assert.Empty(executor.Calls);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task NoRecycleBin_WithExplicitConfirmation_DeletesPermanently_AndReportsReclaimedBytes()
    {
        var file = Path.Combine(_tempDir, "confirmed-perm.txt");
        await File.WriteAllTextAsync(file, "1234567890");

        var probe = new FakeRecycleBinProbe(false, "Network drive has no Recycle Bin.");
        var executor = new FakeFileOperationExecutor();
        var service = new WindowsSafeDeleteService(_realGuard, probe, executor);

        var result = await service.DeleteAsync(
            [file],
            DeletionScope.UserConfirmedCompare,
            new SafeDeleteOptions { ConfirmPermanentDelete = true });

        Assert.False(result.RequiresPermanentConfirmation);
        Assert.Single(result.SucceededPaths);
        Assert.Equal(Path.GetFullPath(file), result.SucceededPaths[0]);
        Assert.Equal(10, result.ReclaimedBytes);
        Assert.False(File.Exists(file));
        Assert.Single(executor.Calls);
        Assert.False(executor.Calls[0].Recycle);
    }

    [Fact]
    public async Task ExecutorReportsRecycleBinUnavailable_WithoutConfirmation_NeverFallsBackSilently()
    {
        var file = Path.Combine(_tempDir, "nuke-warning.txt");
        await File.WriteAllTextAsync(file, "do-not-nuke");

        var probe = new FakeRecycleBinProbe(true);
        var executor = new FakeFileOperationExecutor
        {
            Handler = (_, _, recycle) => recycle
                ? new FileOperationDeleteOutcome(
                    Succeeded: false,
                    RecycleBinUnavailable: true,
                    Aborted: true,
                    HResult: unchecked((int)0x8027003A), // COPYENGINE_E_RECYCLE_BIN_NOT_FOUND
                    ErrorMessage: "Recycle Bin unavailable.")
                : new FileOperationDeleteOutcome(true, false, false, 0, "Deleted permanently.")
        };
        var service = new WindowsSafeDeleteService(_realGuard, probe, executor);

        var result = await service.DeleteAsync(
            [file],
            DeletionScope.UserConfirmedDuplicates,
            new SafeDeleteOptions { ConfirmPermanentDelete = false });

        Assert.True(result.RequiresPermanentConfirmation);
        Assert.Empty(result.SucceededPaths);
        Assert.Equal(0, result.ReclaimedBytes);
        Assert.Single(executor.Calls);
        Assert.True(executor.Calls[0].Recycle);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task ReparsePointRecheck_BlocksInAutoCleaner_EvenWhenGuardInitiallyAllowed()
    {
        var targetDir = Path.Combine(_tempDir, "TargetFolder");
        var linkDir = Path.Combine(_tempDir, "JunctionFolder");
        Directory.CreateDirectory(targetDir);
        var targetFile = Path.Combine(targetDir, "never-delete.txt");
        await File.WriteAllTextAsync(targetFile, "precious");

        if (!TryCreateDirectoryJunction(linkDir, targetDir))
            return; // Skip if environment disallows creating junctions.

        // Guard returns Allowed once (simulating TOCTOU race where path turned into a reparse point before Step 2).
        var permissiveGuard = new AllowAllGuard();
        var executor = new FakeFileOperationExecutor();
        var service = new WindowsSafeDeleteService(permissiveGuard, new FakeRecycleBinProbe(true), executor);

        var result = await service.DeleteAsync([linkDir], DeletionScope.AutoCleaner);

        Assert.Empty(result.SucceededPaths);
        Assert.Single(result.BlockedItems);
        Assert.Equal(SafetyReasonCode.ReparsePointBlockedInAutoCleaner, result.BlockedItems[0].ReasonCode);
        Assert.Empty(executor.Calls);
        Assert.True(File.Exists(targetFile));
    }

    [Fact]
    public async Task ResultContract_SucceededPathsAndFailedItemsAndReclaimedBytes_AreAccurate()
    {
        var goodFile = Path.Combine(_tempDir, "good.txt");
        var lockedFile = Path.Combine(_tempDir, "locked.txt");
        await File.WriteAllTextAsync(goodFile, "hello");
        await File.WriteAllTextAsync(lockedFile, "locked-content");

        var executor = new FakeFileOperationExecutor
        {
            Handler = (path, _, _) =>
            {
                if (path.EndsWith("locked.txt", StringComparison.OrdinalIgnoreCase))
                    return new FileOperationDeleteOutcome(false, false, false, unchecked((int)0x80070020), "Sharing violation.");
                File.Delete(path);
                return new FileOperationDeleteOutcome(true, false, false, 0, "Moved to Recycle Bin.");
            }
        };
        var service = new WindowsSafeDeleteService(_realGuard, new FakeRecycleBinProbe(true), executor);

        var result = await service.DeleteAsync(
            [goodFile, lockedFile, @"C:\Windows\System32\kernel32.dll"],
            DeletionScope.UserConfirmedCompare);

        Assert.Single(result.SucceededPaths);
        Assert.Equal(Path.GetFullPath(goodFile), result.SucceededPaths[0]);
        Assert.Equal(5, result.ReclaimedBytes);
        Assert.Single(result.FailedItems);
        Assert.Equal(Path.GetFullPath(lockedFile), result.FailedItems[0].Path);
        Assert.Contains("Sharing violation", result.FailedItems[0].Error);
        Assert.Single(result.BlockedItems);
        Assert.Equal(SafetyReasonCode.ProtectedFolder, result.BlockedItems[0].ReasonCode);
        Assert.True(File.Exists(lockedFile));
    }

    [Fact]
    public void RecycleBinProbe_RejectsUncAndEmptyPaths()
    {
        var probe = new WindowsRecycleBinProbe();
        Assert.False(probe.IsAvailable("", out _));
        Assert.False(probe.IsAvailable(@"\\server\share\file.txt", out var uncReason));
        Assert.Contains("UNC", uncReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(probe.IsAvailable(@"\\?\UNC\server\share\file.txt", out _));
    }

    [Fact]
    public async Task LongPathOver300Chars_RecyclesViaComIFileOperation()
    {
        var baseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SmartDiskHubTests",
            $"p2long-{Guid.NewGuid():N}");

        var probe = new WindowsRecycleBinProbe();
        if (!probe.IsAvailable(baseDir, out _))
            return; // Skip only if environment has no Recycle Bin on LocalAppData volume.

        var nested = baseDir;
        for (int i = 0; i < 6; i++)
            nested = Path.Combine(nested, $"segment_{i}_{new string('x', 40)}");

        var extNested = ToExtendedLengthPath(nested);
        var longFile = Path.Combine(nested, "very_long_test_file_for_recycle_bin.txt");
        var extLongFile = ToExtendedLengthPath(longFile);
        Assert.True(longFile.Length > 300, $"Expected > 300 chars, got {longFile.Length}");

        try
        {
            Directory.CreateDirectory(extNested);
            var payload = "long-path-recycle-bin-verification-payload";
            await File.WriteAllTextAsync(extLongFile, payload);
            Assert.True(File.Exists(extLongFile));

            var service = new WindowsSafeDeleteService(_realGuard);
            var result = await service.DeleteAsync(
                [longFile],
                DeletionScope.UserConfirmedDuplicates,
                new SafeDeleteOptions { ConfirmPermanentDelete = false });

            Assert.False(result.RequiresPermanentConfirmation);
            Assert.Empty(result.BlockedItems);
            Assert.Empty(result.FailedItems);
            Assert.Single(result.SucceededPaths);
            Assert.Equal(payload.Length, result.ReclaimedBytes);
            Assert.False(File.Exists(extLongFile));
        }
        finally
        {
            try { Directory.Delete(ToExtendedLengthPath(baseDir), recursive: true); }
            catch { /* best effort cleanup */ }
        }
    }

    [Fact]
    public async Task FeatureFlagOn_RoutesAllFourServicesThroughISafeDeleteService()
    {
        var flagsOn = new FeatureFlags { SafeDeleteService = true };

        var cleanerFile = Path.Combine(_tempDir, "clean.tmp");
        var compareFile = Path.Combine(_tempDir, "cmp.txt");
        var syncSrcDir = Path.Combine(_tempDir, "sync-src");
        var syncDstDir = Path.Combine(_tempDir, "sync-dst");
        Directory.CreateDirectory(syncSrcDir);
        Directory.CreateDirectory(syncDstDir);
        var syncExtra = Path.Combine(syncDstDir, "extra.txt");
        var dupKeep = Path.Combine(_tempDir, "dup-keep.txt");
        var dupDel = Path.Combine(_tempDir, "dup-del.txt");

        await File.WriteAllTextAsync(cleanerFile, "tmp");
        await File.WriteAllTextAsync(compareFile, "cmp");
        await File.WriteAllTextAsync(syncExtra, "extra");
        await File.WriteAllTextAsync(dupKeep, "same-dup-content");
        await File.WriteAllTextAsync(dupDel, "same-dup-content");

        // 1. StorageCleanerService
        var cleanerSpy = new SpySafeDeleteService();
        var cleaner = new StorageCleanerService(cleanerSpy, flagsOn);
        var cleanRes = await cleaner.DeleteAsync(
            [new CleanerCandidate("clean.tmp", cleanerFile, "Temp / Junk", 3, false, DateTimeOffset.UtcNow)],
            permanent: false,
            CancellationToken.None);
        Assert.Equal(DeletionScope.AutoCleaner, Assert.Single(cleanerSpy.Scopes));
        Assert.Equal(1, cleanRes.Deleted);
        Assert.Contains(cleanerFile, cleanRes.SucceededPaths!);

        // 2. FolderComparisonService
        var compareSpy = new SpySafeDeleteService();
        var compare = new FolderComparisonService(compareSpy, flagsOn);
        var cmpRes = await compare.DeleteFilesAsync([compareFile], permanent: false, CancellationToken.None);
        Assert.Equal(DeletionScope.UserConfirmedCompare, Assert.Single(compareSpy.Scopes));
        Assert.Equal(1, cmpRes.Deleted);
        Assert.Contains(compareFile, cmpRes.SucceededPaths!);

        // 3. FolderSyncService
        var syncSpy = new SpySafeDeleteService();
        var sync = new FolderSyncService(new WindowsCopyService(), syncSpy, flagsOn);
        var plan = new SyncPlan([new SyncPlanItem("extra.txt", "", syncExtra, SyncActionKind.DeleteExtra, 5)], 0, 0);
        var syncRes = await sync.ExecutePlanAsync(plan, verify: true, null, CancellationToken.None, confirmDeleteExtra: true);
        Assert.Equal(DeletionScope.UserConfirmedSync, Assert.Single(syncSpy.Scopes));
        Assert.Equal(1, syncRes.Deleted);
        Assert.Contains(syncExtra, syncRes.SucceededDeletedPaths!);

        // 4. DuplicateScanCoordinator
        var dupSpy = new SpySafeDeleteService();
        var dbPath = Path.Combine(_tempDir, "dup.db");
        await using var repo = new CatalogueRepository(dbPath, SqliteBudgetProfile.Low);
        var messenger = new WeakReferenceMessenger();
        var cat = new DriveCatalogueService(repo, new FakeDiscovery(), new FileCatalogueScanner(), dbPath, messenger);
        var coord = new DuplicateScanCoordinator(cat, messenger, safeDelete: dupSpy, featureFlags: flagsOn);

        var sha = await DuplicateDetectionService.ComputeFullSha256Async(dupKeep);
        var size = new FileInfo(dupKeep).Length;
        var df1 = new DuplicateFile("d1", "v1", "dup-keep.txt", "dup-keep.txt", size, _tempDir, sha, true, LastWriteUtcTicks: File.GetLastWriteTimeUtc(dupKeep).Ticks);
        var df2 = new DuplicateFile("d1", "v1", "dup-del.txt", "dup-del.txt", size, _tempDir, sha, true, LastWriteUtcTicks: File.GetLastWriteTimeUtc(dupDel).Ticks);
        var mounts = new Dictionary<(string, string), string> { [("d1", "v1")] = _tempDir };
        var groupVm = new DuplicateGroupViewModel(new DuplicateGroup(size, [df1, df2], Verified: true, DuplicateMode.Exact), mounts);
        groupVm.EnsureFilesLoaded();
        groupVm.Files[1].Selected = true;
        coord.Groups.Add(groupVm);
        coord.SelectedDuplicateGroup = groupVm;

        var dupRes = await coord.DeleteSelectedDuplicatesSafeAsync(permanent: false);
        Assert.Equal(DeletionScope.UserConfirmedDuplicates, Assert.Single(dupSpy.Scopes));
        Assert.Single(dupRes.SucceededPaths);
        Assert.Equal(dupDel, dupRes.SucceededPaths[0]);
    }

    [Fact]
    public async Task FeatureFlagOff_UsesLegacyPath_AndDoesNotCallISafeDeleteService()
    {
        var flagsOff = new FeatureFlags { SafeDeleteService = false };
        var spy = new SpySafeDeleteService();

        var cleanerFile = Path.Combine(_tempDir, "legacy-clean.tmp");
        var compareFile = Path.Combine(_tempDir, "legacy-cmp.txt");
        var dupKeep = Path.Combine(_tempDir, "legacy-keep.txt");
        var dupDel = Path.Combine(_tempDir, "legacy-del.txt");
        await File.WriteAllTextAsync(cleanerFile, "tmp");
        await File.WriteAllTextAsync(compareFile, "cmp");
        await File.WriteAllTextAsync(dupKeep, "legacy-same");
        await File.WriteAllTextAsync(dupDel, "legacy-same");

        var cleaner = new StorageCleanerService(spy, flagsOff);
        var cleanRes = await cleaner.DeleteAsync(
            [new CleanerCandidate("legacy-clean.tmp", cleanerFile, "Temp / Junk", 3, false, DateTimeOffset.UtcNow)],
            permanent: true,
            CancellationToken.None);
        Assert.Equal(1, cleanRes.Deleted);
        Assert.False(File.Exists(cleanerFile));

        var compare = new FolderComparisonService(spy, flagsOff);
        var cmpRes = await compare.DeleteFilesAsync([compareFile], permanent: true, CancellationToken.None);
        Assert.Equal(1, cmpRes.Deleted);
        Assert.False(File.Exists(compareFile));

        var dbPath = Path.Combine(_tempDir, "legacy-dup.db");
        await using var repo = new CatalogueRepository(dbPath, SqliteBudgetProfile.Low);
        var messenger = new WeakReferenceMessenger();
        var cat = new DriveCatalogueService(repo, new FakeDiscovery(), new FileCatalogueScanner(), dbPath, messenger);
        var coord = new DuplicateScanCoordinator(cat, messenger, safeDelete: spy, featureFlags: flagsOff);

        var sha = await DuplicateDetectionService.ComputeFullSha256Async(dupKeep);
        var size = new FileInfo(dupKeep).Length;
        var df1 = new DuplicateFile("d1", "v1", "legacy-keep.txt", "legacy-keep.txt", size, _tempDir, sha, true, LastWriteUtcTicks: File.GetLastWriteTimeUtc(dupKeep).Ticks);
        var df2 = new DuplicateFile("d1", "v1", "legacy-del.txt", "legacy-del.txt", size, _tempDir, sha, true, LastWriteUtcTicks: File.GetLastWriteTimeUtc(dupDel).Ticks);
        var mounts = new Dictionary<(string, string), string> { [("d1", "v1")] = _tempDir };
        var groupVm = new DuplicateGroupViewModel(new DuplicateGroup(size, [df1, df2], Verified: true, DuplicateMode.Exact), mounts);
        groupVm.EnsureFilesLoaded();
        groupVm.Files[1].Selected = true;
        coord.Groups.Add(groupVm);
        coord.SelectedDuplicateGroup = groupVm;

        var dupRes = await coord.DeleteSelectedDuplicatesAsync(permanent: true);
        Assert.Equal(1, dupRes.Deleted);
        Assert.False(File.Exists(dupDel));
        Assert.Empty(spy.Scopes);
    }

    [Fact]
    public async Task FeatureFlagOn_WithoutSafeDeleteService_ThrowsInsteadOfSilentFallback()
    {
        var flagsOn = new FeatureFlags { SafeDeleteService = true };
        var file = Path.Combine(_tempDir, "nofallback.tmp");
        await File.WriteAllTextAsync(file, "x");

        var cleaner = new StorageCleanerService(safeDelete: null, featureFlags: flagsOn);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cleaner.DeleteAsync(
                [new CleanerCandidate("nofallback.tmp", file, "Temp / Junk", 1, false, DateTimeOffset.UtcNow)],
                permanent: true,
                CancellationToken.None));

        var compare = new FolderComparisonService(safeDelete: null, featureFlags: flagsOn);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            compare.DeleteFilesAsync([file], permanent: true, CancellationToken.None));

        var sync = new FolderSyncService(new WindowsCopyService(), safeDelete: null, featureFlags: flagsOn);
        var plan = new SyncPlan([new SyncPlanItem("nofallback.tmp", "", file, SyncActionKind.DeleteExtra, 1)], 0, 0);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sync.ExecutePlanAsync(plan, verify: true, null, CancellationToken.None, confirmDeleteExtra: true));

        Assert.True(File.Exists(file));
    }

    private sealed class FakeRecycleBinProbe(bool available, string reason = "Unavailable") : IRecycleBinProbe
    {
        public bool IsAvailable(string path, out string outReason)
        {
            outReason = available ? "Available" : reason;
            return available;
        }
    }

    private sealed class FakeFileOperationExecutor : IFileOperationExecutor
    {
        public List<(string Path, bool IsDirectory, bool Recycle)> Calls { get; } = [];
        public Func<string, bool, bool, FileOperationDeleteOutcome>? Handler { get; set; }

        public FileOperationDeleteOutcome DeleteItem(string fullPath, bool isDirectory, bool recycle)
        {
            Calls.Add((fullPath, isDirectory, recycle));
            if (Handler is not null)
                return Handler(fullPath, isDirectory, recycle);

            var ioPath = ToExtendedLengthPathIfLong(fullPath);
            if (isDirectory && Directory.Exists(ioPath))
                Directory.Delete(ioPath, false);
            else if (!isDirectory && File.Exists(ioPath))
                File.Delete(ioPath);

            return new FileOperationDeleteOutcome(true, false, false, 0, recycle ? "Recycled" : "Deleted");
        }
    }

    private sealed class SpySafeDeleteService : ISafeDeleteService
    {
        public List<DeletionScope> Scopes { get; } = [];
        public List<string> RequestedPaths { get; } = [];

        public bool IsRecycleBinAvailable(string path, out string reason)
        {
            reason = "Available";
            return true;
        }

        public Task<SafeDeleteResult> DeleteAsync(
            IEnumerable<string> paths,
            DeletionScope scope,
            SafeDeleteOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Scopes.Add(scope);
            var list = paths.ToList();
            RequestedPaths.AddRange(list);
            return Task.FromResult(new SafeDeleteResult(list, [], [], false, 0));
        }
    }

    private sealed class AllowAllGuard : IPathSafetyGuard
    {
        public bool IsFailClosed => false;
        public SafetyDecision Check(string path, DeletionScope scope) => SafetyDecision.Allow(SafetyReasonCode.Allowed, "OK");
        public SafetyDecision Check(string path, DeletionScope scope, SafetyCheckContext context) => SafetyDecision.Allow(SafetyReasonCode.Allowed, "OK");
        public bool IsAlwaysBlockedFolderName(string? name) => false;
        public bool IsSystemExtension(string? pathOrName) => false;
        public bool IsCloudPlaceholder(string path) => false;
        public bool IsReparsePoint(string path) => false;
        public bool ShouldSkipDuringScan(string path, out string? skipReason) { skipReason = null; return false; }
        public IReadOnlyDictionary<SafetyReasonCode, long> GetReasonCounts() => new Dictionary<SafetyReasonCode, long>();
    }

    private sealed class FakeDiscovery : IDriveDiscovery
    {
        public Task<DiscoveryResult> DiscoverAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new DiscoveryResult([], DateTimeOffset.UtcNow));
    }

    private static string ToExtendedLengthPath(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + path;

    private static string ToExtendedLengthPathIfLong(string path) =>
        path.Length >= 248 ? ToExtendedLengthPath(path) : path;

    private static bool TryCreateDirectoryJunction(string linkPath, string targetPath)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) return false;
            proc.WaitForExit(5000);
            return proc.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch
        {
            return false;
        }
    }
}
