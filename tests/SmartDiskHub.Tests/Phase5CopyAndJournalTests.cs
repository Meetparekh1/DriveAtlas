using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using SmartDiskHub.Application;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Domain;
using SmartDiskHub.Infrastructure;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class Phase5CopyAndJournalTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _srcDir;
    private readonly string _dstDir;
    private readonly string _stateDir;

    public Phase5CopyAndJournalTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "SmartDiskHubPhase5Tests_" + Guid.NewGuid().ToString("N"));
        _srcDir = Path.Combine(_tempDir, "src");
        _dstDir = Path.Combine(_tempDir, "dst");
        _stateDir = Path.Combine(_tempDir, "state");
        Directory.CreateDirectory(_srcDir);
        Directory.CreateDirectory(_dstDir);
        Directory.CreateDirectory(_stateDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                foreach (var file in Directory.EnumerateFiles(_tempDir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var attrs = File.GetAttributes(file);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                    }
                    catch { }
                }
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    private static byte[] CreateDeterministicFile(string path, int size)
    {
        var data = new byte[size];
        Random.Shared.NextBytes(data);
        File.WriteAllBytes(path, data);
        return SHA256.HashData(data);
    }

    [Theory]
    [InlineData(0L, false)]
    [InlineData(1024L, false)]
    [InlineData(256L * 1024 * 1024, false)]
    [InlineData((256L * 1024 * 1024) + 1L, true)]
    [InlineData(1024L * 1024 * 1024, true)]
    public void GetCopyFileExFlags_EnablesNoBufferingAbove256Mb(long size, bool expectNoBuffering)
    {
        var flags = WindowsCopyService.GetCopyFileExFlags(size);
        Assert.True((flags & WindowsCopyService.FailIfExists) != 0);
        Assert.Equal(expectNoBuffering, (flags & WindowsCopyService.CopyFileNoBuffering) != 0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4097)]
    [InlineData((1024 * 1024) + (256 * 1024) + 17)]
    public async Task SinglePassVerifiedCopy_SucceedsAcrossSizes_AndCleansJournal(int size)
    {
        var src = Path.Combine(_srcDir, $"sample-{size}.bin");
        var dst = Path.Combine(_dstDir, $"sample-{size}.bin");
        var expectedHash = CreateDeterministicFile(src, size);

        var journal = new RecordingJournal();
        var service = new WindowsCopyService(new FeatureFlags { SinglePassVerifiedCopy = true }, journal);

        var outcome = await service.CopyFileAsync(src, dst, replace: false, verify: true, progress: null, CancellationToken.None);

        Assert.True(outcome.Verified);
        Assert.Equal(size, outcome.BytesCopied);
        Assert.Equal(expectedHash, SHA256.HashData(File.ReadAllBytes(dst)));
        Assert.Empty(Directory.GetFiles(_dstDir, ".~sdh_tmp-*"));
        Assert.Single(journal.Recorded);
        Assert.StartsWith(".~sdh_tmp-", Path.GetFileName(journal.Recorded[0]));
        Assert.Empty(journal.Active);
    }

    [Fact]
    public async Task SinglePassVerifiedCopy_CorruptedDestinationByte_FailsVerificationAndPreservesOriginal()
    {
        var src = Path.Combine(_srcDir, "source.bin");
        var dst = Path.Combine(_dstDir, "target.bin");
        CreateDeterministicFile(src, (600 * 1024) + 33);
        var originalDstContent = "ORIGINAL-GOOD-DESTINATION"u8.ToArray();
        await File.WriteAllBytesAsync(dst, originalDstContent);

        var journal = new RecordingJournal();
        var service = new WindowsCopyService(new FeatureFlags { SinglePassVerifiedCopy = true }, journal)
        {
            BeforeVerifyReadHook = tempPath =>
            {
                using var fs = new FileStream(tempPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                fs.Position = 12345;
                var b = fs.ReadByte();
                fs.Position = 12345;
                fs.WriteByte((byte)(b ^ 0xFF));
                fs.Flush(flushToDisk: true);
            }
        };

        var ex = await Assert.ThrowsAsync<IOException>(() =>
            service.CopyFileAsync(src, dst, replace: true, verify: true, progress: null, CancellationToken.None));

        Assert.Contains("SHA-256 verification failed", ex.Message);
        Assert.Equal(originalDstContent, await File.ReadAllBytesAsync(dst));
        Assert.Empty(Directory.GetFiles(_dstDir, ".~sdh_tmp-*"));
        Assert.Empty(journal.Active);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task CopyFileAsync_PreservesCreationWriteTimeAttributesAndReadOnly(bool verify, bool singlePass)
    {
        var src = Path.Combine(_srcDir, $"meta-{verify}-{singlePass}.txt");
        var dst = Path.Combine(_dstDir, $"meta-{verify}-{singlePass}.txt");
        await File.WriteAllTextAsync(src, "Metadata preservation payload");

        var creationUtc = new DateTime(2023, 5, 14, 8, 30, 15, DateTimeKind.Utc);
        var writeUtc = new DateTime(2024, 11, 2, 19, 45, 30, DateTimeKind.Utc);
        File.SetCreationTimeUtc(src, creationUtc);
        File.SetLastWriteTimeUtc(src, writeUtc);
        File.SetAttributes(src, FileAttributes.Archive | FileAttributes.Hidden | FileAttributes.ReadOnly);

        var service = new WindowsCopyService(new FeatureFlags { SinglePassVerifiedCopy = singlePass });
        await service.CopyFileAsync(src, dst, replace: false, verify: verify, progress: null, CancellationToken.None);

        var dstInfo = new FileInfo(dst);
        Assert.Equal(creationUtc, dstInfo.CreationTimeUtc);
        Assert.Equal(writeUtc, dstInfo.LastWriteTimeUtc);
        Assert.True((dstInfo.Attributes & FileAttributes.ReadOnly) != 0);
        Assert.True((dstInfo.Attributes & FileAttributes.Hidden) != 0);
        Assert.True((dstInfo.Attributes & FileAttributes.Archive) != 0);
    }

    [Fact]
    public async Task SinglePassVerifiedCopy_Cancellation_DeletesTempFileAndClearsJournal()
    {
        var src = Path.Combine(_srcDir, "cancel.bin");
        var dst = Path.Combine(_dstDir, "cancel.bin");
        CreateDeterministicFile(src, 3 * 1024 * 1024); // 3 MB -> multiple 512 KB chunks

        using var cts = new CancellationTokenSource();
        var journal = new RecordingJournal();
        var service = new WindowsCopyService(new FeatureFlags { SinglePassVerifiedCopy = true }, journal)
        {
            AfterChunkCopiedHook = copied =>
            {
                if (copied >= 512 * 1024)
                    cts.Cancel();
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.CopyFileAsync(src, dst, replace: false, verify: true, progress: null, cts.Token));

        Assert.False(File.Exists(dst));
        Assert.Empty(Directory.GetFiles(_dstDir, ".~sdh_tmp-*"));
        Assert.Single(journal.Recorded);
        Assert.Empty(journal.Active);
    }

    [Fact]
    public async Task TempFileJournal_RecordsBeforeWrite_AndStartupDeletesOrphansSkippingInUse()
    {
        var catDb = Path.Combine(_stateDir, "catalogue.db");
        var hubDb = Path.Combine(_stateDir, "hub-state.db");
        using var store = new LocalStateStore(catDb);

        var orphanPath = Path.Combine(_dstDir, ".~sdh_tmp-" + Guid.NewGuid().ToString("N"));
        var readOnlyOrphan = Path.Combine(_dstDir, ".~sdh_tmp-" + Guid.NewGuid().ToString("N"));
        var missingPath = Path.Combine(_dstDir, ".~sdh_tmp-" + Guid.NewGuid().ToString("N"));
        var inUsePath = Path.Combine(_dstDir, ".~sdh_tmp-" + Guid.NewGuid().ToString("N"));

        await File.WriteAllTextAsync(orphanPath, "stale");
        await File.WriteAllTextAsync(readOnlyOrphan, "readonly stale");
        File.SetAttributes(readOnlyOrphan, FileAttributes.ReadOnly);
        await File.WriteAllTextAsync(inUsePath, "locked");

        await store.RecordAsync(orphanPath);
        await store.RecordAsync(readOnlyOrphan);
        await store.RecordAsync(missingPath);
        await store.RecordAsync(inUsePath);

        using (var lockHandle = new FileStream(inUsePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var report = await StartupRecoveryService.RunStartupChecksAsync(catDb, hubDb, _stateDir, store, null, null);
            Assert.Equal(2, report.CleanedTempFiles);
            Assert.False(File.Exists(orphanPath));
            Assert.False(File.Exists(readOnlyOrphan));
            Assert.True(File.Exists(inUsePath));

            var remainingAfterLocked = await store.LoadJournaledTempFilesAsync();
            Assert.Single(remainingAfterLocked);
            Assert.Equal(inUsePath, remainingAfterLocked[0]);
        }

        // Once unlocked, next cleanup deletes the file and clears the journal completely.
        var deletedSecondPass = await store.CleanupJournaledTempFilesAsync();
        Assert.Equal(1, deletedSecondPass);
        Assert.False(File.Exists(inUsePath));
        Assert.Empty(await store.LoadJournaledTempFilesAsync());
    }

    private sealed class RecordingJournal : ITempFileJournal
    {
        public List<string> Recorded { get; } = [];
        public HashSet<string> Active { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task RecordAsync(string tempPath, CancellationToken cancellationToken = default)
        {
            Recorded.Add(tempPath);
            Active.Add(tempPath);
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string tempPath, CancellationToken cancellationToken = default)
        {
            Active.Remove(tempPath);
            return Task.CompletedTask;
        }
    }
}
