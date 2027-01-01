using System.IO;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Application;
using SmartDiskHub.Desktop;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Domain;
using SmartDiskHub.Infrastructure;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class Part5DuplicatesAndRecycleBinTests : IDisposable
{
    private readonly string _root;
    private readonly string _dbPath;

    public Part5DuplicatesAndRecycleBinTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "sdh-part5-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "test.db");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task DuplicateModes_ExactHasNoFalsePositives_AndQuickBalancedInstantWork()
    {
        var driveDir = Path.Combine(_root, "DriveA");
        Directory.CreateDirectory(driveDir);

        // Create 2 MB files: A1 and A2 are truly identical; B has identical first/last 4KB & 16 sample blocks,
        // but differs at byte 50_000 (between sample 0 and sample 1).
        var size = 2 * 1024 * 1024;
        var dataA = new byte[size];
        new Random(42).NextBytes(dataA);
        var dataB = (byte[])dataA.Clone();
        dataB[50_000] ^= 0xFF;

        var pathA1 = Path.Combine(driveDir, "a1.bin");
        var pathA2 = Path.Combine(driveDir, "a2.bin");
        var pathB = Path.Combine(driveDir, "b.bin");
        await File.WriteAllBytesAsync(pathA1, dataA);
        await File.WriteAllBytesAsync(pathA2, dataA);
        await File.WriteAllBytesAsync(pathB, dataB);

        var repo = new CatalogueRepository(_dbPath, SqliteBudgetProfile.Balanced);
        var driveId = Guid.NewGuid();
        await repo.InitializeAsync(CancellationToken.None);

        var vol = new VolumeSnapshot(driveDir, @"\\?\Volume{part5}\", "1234-5678", "Test", "NTFS", size * 4L, size);
        var volKey = CatalogueVolumeIdentity.From(vol);
        var disk = new DiskSnapshot(@"\\.\PhysicalDrive99", "TestSSD", "1234-5678", "SIG-P5", size * 4L, ConnectionKind.Internal, [vol]);
        await repo.SaveDiskAsync(new SavedDisk(driveId, "TestSSD", disk, DateTimeOffset.UtcNow), CancellationToken.None);

        var now = DateTimeOffset.UtcNow;
        var entries = new[]
        {
            new CatalogueEntry(driveId, volKey, "a1.bin", "", "a1.bin", ".bin", CatalogueItemKind.File, size, now),
            new CatalogueEntry(driveId, volKey, "a2.bin", "", "a2.bin", ".bin", CatalogueItemKind.File, size, now),
            new CatalogueEntry(driveId, volKey, "b.bin", "", "b.bin", ".bin", CatalogueItemKind.File, size, now)
        };
        var indexedVol = new IndexedVolume(driveId, volKey, "Test", driveDir, now, 3, 3, 0);
        await repo.ReplaceVolumeEntriesAsync(indexedVol, AsAsync(entries), CancellationToken.None);

        var volumes = new Dictionary<(string, string), string> { [(driveId.ToString(), volKey)] = driveDir };
        var svc = new DuplicateDetectionService(repo, _dbPath);

        // 1. Before any scan, Instant has no saved fingerprints
        Assert.False(await repo.HasSavedFingerprintsAsync([driveId.ToString()], CancellationToken.None));

        // 2. Quick mode: A1, A2, B all match first 4K + last 4K -> 1 unverified group of 3
        var quick = await svc.ScanAsync(volumes, null, CancellationToken.None, new DuplicateScanOptions(1, false, DuplicateMode.Quick));
        Assert.Single(quick);
        Assert.False(quick[0].Verified);
        Assert.Equal("Possible duplicates", quick[0].VerificationLabel);
        Assert.Equal(3, quick[0].Files.Count);

        // 3. Re-running Quick hits the SQLite hash cache (FromCache = true)
        var quickCached = await svc.ScanAsync(volumes, null, CancellationToken.None, new DuplicateScanOptions(1, false, DuplicateMode.Quick));
        Assert.Single(quickCached);
        Assert.True(quickCached[0].Cached);
        Assert.All(quickCached[0].Files, f => Assert.True(f.FromCache));

        // 4. Balanced mode: 16x64KB samples -> A1, A2, B still match (unverified)
        var balanced = await svc.ScanAsync(volumes, null, CancellationToken.None, new DuplicateScanOptions(1, false, DuplicateMode.Balanced));
        Assert.Single(balanced);
        Assert.False(balanced[0].Verified);

        // 5. Exact mode: full SHA-256 -> only A1 and A2 match (B is excluded! Zero false positives!)
        var exact = await svc.ScanAsync(volumes, null, CancellationToken.None, new DuplicateScanOptions(1, false, DuplicateMode.Exact));
        Assert.Single(exact);
        Assert.True(exact[0].Verified);
        Assert.Equal("Duplicates", exact[0].VerificationLabel);
        Assert.Equal(2, exact[0].Files.Count);
        Assert.DoesNotContain(exact[0].Files, f => f.Name == "b.bin");

        // 6. Instant mode now sees saved fingerprints
        Assert.True(await repo.HasSavedFingerprintsAsync([driveId.ToString()], CancellationToken.None));
        var instant = await svc.ScanAsync(volumes, null, CancellationToken.None, new DuplicateScanOptions(1, false, DuplicateMode.Instant));
        Assert.Single(instant);
        Assert.Equal("May be outdated", instant[0].VerificationLabel);
        Assert.False(instant[0].Verified);

        // 7. Modifying a1.bin invalidates cache for a1.bin
        dataA[0] ^= 0x01;
        await File.WriteAllBytesAsync(pathA1, dataA);
        var exactAfterEdit = await svc.ScanAsync(volumes, null, CancellationToken.None, new DuplicateScanOptions(1, false, DuplicateMode.Exact));
        Assert.Empty(exactAfterEdit);
    }

    [Fact]
    public async Task DeleteSafety_BlocksUnverifiedGroups_AndBlocksModifiedKeptOrTargetFiles()
    {
        var dir = Path.Combine(_root, "Safety");
        Directory.CreateDirectory(dir);
        var f1 = Path.Combine(dir, "keep.txt");
        var f2 = Path.Combine(dir, "dup.txt");
        await File.WriteAllTextAsync(f1, "identical-content-12345");
        await File.WriteAllTextAsync(f2, "identical-content-12345");

        var sha = await DuplicateDetectionService.ComputeFullSha256Async(f1);
        var ticks2 = File.GetLastWriteTimeUtc(f2).Ticks;
        var size = new FileInfo(f1).Length;

        var repo = new CatalogueRepository(_dbPath, SqliteBudgetProfile.Low);
        var messenger = new WeakReferenceMessenger();
        var cat = new DriveCatalogueService(repo, new FakeDiscovery(), new FileCatalogueScanner(), _dbPath, messenger);
        var coord = new DuplicateScanCoordinator(cat, messenger, featureFlags: new SmartDiskHub.Domain.FeatureFlags { SafeDeleteService = false });

        var df1 = new DuplicateFile("d1", "v1", "keep.txt", "keep.txt", size, dir, sha, true, LastWriteUtcTicks: File.GetLastWriteTimeUtc(f1).Ticks);
        var df2 = new DuplicateFile("d1", "v1", "dup.txt", "dup.txt", size, dir, sha, true, LastWriteUtcTicks: ticks2);
        var mounts = new Dictionary<(string, string), string> { [("d1", "v1")] = dir };

        // 1. Unverified group MUST be blocked
        var unverifiedVm = new DuplicateGroupViewModel(new DuplicateGroup(size, [df1, df2], Verified: false, DuplicateMode.Balanced), mounts);
        unverifiedVm.EnsureFilesLoaded();
        unverifiedVm.Files[1].Selected = true;
        coord.Groups.Add(unverifiedVm);
        coord.SelectedDuplicateGroup = unverifiedVm;

        var unverifiedRes = await coord.DeleteSelectedDuplicatesAsync(permanent: true);
        Assert.Equal(0, unverifiedRes.Deleted);
        Assert.True(File.Exists(f2));

        // 2. Verified group where kept file content changed MUST abort before deleting
        var verifiedVm = new DuplicateGroupViewModel(new DuplicateGroup(size, [df1, df2], Verified: true, DuplicateMode.Exact), mounts);
        verifiedVm.EnsureFilesLoaded();
        verifiedVm.Files[1].Selected = true;
        coord.Groups[0] = verifiedVm;
        coord.SelectedDuplicateGroup = verifiedVm;

        await File.WriteAllTextAsync(f1, "tampered!-content-12345"); // same length, different bytes
        var keptChangedRes = await coord.DeleteSelectedDuplicatesAsync(permanent: true);
        Assert.Equal(0, keptChangedRes.Deleted);
        Assert.True(File.Exists(f2));

        // Restore kept file, now tamper with target's mtime
        await File.WriteAllTextAsync(f1, "identical-content-12345");
        File.SetLastWriteTimeUtc(f2, DateTime.UtcNow.AddMinutes(5));
        var targetChangedRes = await coord.DeleteSelectedDuplicatesAsync(permanent: true);
        Assert.Equal(0, targetChangedRes.Deleted);
        Assert.True(File.Exists(f2));
    }

    [Fact]
    public async Task RecycleBin_DeleteAndRestore_SameNameSameSecondDifferentFolders()
    {
        // Use LocalApplicationData temp dir on C: (fixed NTFS drive with Recycle Bin) if %TEMP% doesn't have one
        var baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SmartDiskHubTests", Guid.NewGuid().ToString("N"));
        var dirA = Path.Combine(baseDir, "FolderA");
        var dirB = Path.Combine(baseDir, "FolderB");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        try
        {
            if (!RecycleBinService.SupportsRecycleBin(baseDir))
                return; // Skip only if environment has no Recycle Bin on LocalAppData drive

            var fileA = Path.Combine(dirA, "report.txt");
            var fileB = Path.Combine(dirB, "report.txt");
            await File.WriteAllTextAsync(fileA, "CONTENT_FROM_A");
            await File.WriteAllTextAsync(fileB, "CONTENT_FROM_B");

            var sentA = DateTimeOffset.UtcNow;
            var (okA, msgA) = await RecycleBinService.MoveToRecycleBinAsync(fileA);
            Assert.True(okA, msgA);

            var sentB = DateTimeOffset.UtcNow;
            var (okB, msgB) = await RecycleBinService.MoveToRecycleBinAsync(fileB);
            Assert.True(okB, msgB);

            Assert.False(File.Exists(fileA));
            Assert.False(File.Exists(fileB));

            // Restore A and verify exact content returned to FolderA
            var resA = await RecycleBinService.RestoreAsync(fileA, sentA);
            Assert.Equal(RecycleBinRestoreStatus.Restored, resA.Status);
            Assert.True(File.Exists(fileA));
            Assert.Equal("CONTENT_FROM_A", await File.ReadAllTextAsync(fileA));

            // Restore B and verify exact content returned to FolderB
            var resB = await RecycleBinService.RestoreAsync(fileB, sentB);
            Assert.Equal(RecycleBinRestoreStatus.Restored, resB.Status);
            Assert.True(File.Exists(fileB));
            Assert.Equal("CONTENT_FROM_B", await File.ReadAllTextAsync(fileB));

            // Restoring when already exists returns TargetExists
            var dupRes = await RecycleBinService.RestoreAsync(fileA, sentA);
            Assert.True(dupRes.Status is RecycleBinRestoreStatus.NotInBin or RecycleBinRestoreStatus.TargetExists);

            // Restoring a non-existent file returns NotInBin
            var missingRes = await RecycleBinService.RestoreAsync(Path.Combine(dirA, "never_deleted.txt"), DateTimeOffset.UtcNow);
            Assert.Equal(RecycleBinRestoreStatus.NotInBin, missingRes.Status);
        }
        finally
        {
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    private static async IAsyncEnumerable<CatalogueEntry> AsAsync(IEnumerable<CatalogueEntry> items)
    {
        foreach (var item in items) yield return item;
        await Task.CompletedTask;
    }

    private sealed class FakeDiscovery : IDriveDiscovery
    {
        public Task<DiscoveryResult> DiscoverAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new DiscoveryResult([], DateTimeOffset.UtcNow));
    }
}
