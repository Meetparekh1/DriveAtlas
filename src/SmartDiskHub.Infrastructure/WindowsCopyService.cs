using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using SmartDiskHub.Application;
using SmartDiskHub.Domain;

namespace SmartDiskHub.Infrastructure;

/// <summary>Copies one connected file to an adjacent temporary path, optionally verifies it from disk, preserves metadata, and atomically publishes it.</summary>
public sealed class WindowsCopyService : ICopyService
{
    public const long NoBufferingThresholdBytes = 256L * 1024 * 1024; // 256 MB
    internal const int StreamBufferSize = 512 * 1024; // 512 KB (within 256 KB–1 MB)
    internal const int VerifyReadBufferSize = 1024 * 1024; // 1 MB (sector-aligned multiple of 4096)
    private const int DefaultSectorAlignment = 4096;

    // CopyFileEx flags
    internal const uint FailIfExists = 0x00000001;
    internal const uint CopyFileNoBuffering = 0x00001000;
    private const int ProgressContinue = 0;
    private const int ProgressCancel = 1;

    // Win32 CreateFileW / ReadFile flags
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint OpenExisting = 3;
    private const uint FileFlagNoBuffering = 0x20000000;
    private const uint FileFlagSequentialScan = 0x08000000;

    private const FileAttributes PreservedAttributesMask =
        FileAttributes.ReadOnly |
        FileAttributes.Hidden |
        FileAttributes.System |
        FileAttributes.Archive |
        FileAttributes.NotContentIndexed |
        FileAttributes.Temporary;

    private readonly FeatureFlags _featureFlags;
    private readonly ITempFileJournal? _tempFileJournal;

    // Internal test seams for deterministic fault-injection and cancellation testing.
    internal Action<string>? BeforeVerifyReadHook { get; set; }
    internal Action<long>? AfterChunkCopiedHook { get; set; }

    public WindowsCopyService(FeatureFlags? featureFlags = null, ITempFileJournal? tempFileJournal = null)
    {
        _featureFlags = featureFlags ?? FeatureFlags.Default;
        _tempFileJournal = tempFileJournal;
    }

    internal static uint GetCopyFileExFlags(long fileLength) =>
        fileLength > NoBufferingThresholdBytes ? FailIfExists | CopyFileNoBuffering : FailIfExists;

    private delegate int CopyProgressRoutine(long total, long transferred, long streamSize, long streamTransferred,
        uint streamNumber, uint callbackReason, IntPtr source, IntPtr destination, IntPtr data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CopyFileExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CopyFileEx(string existing, string destination, CopyProgressRoutine callback,
        IntPtr data, ref bool cancel, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(SafeFileHandle hFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(SafeFileHandle hFile, IntPtr lpBuffer, uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetDiskFreeSpaceW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpace(string? lpRootPathName, out uint lpSectorsPerCluster,
        out uint lpBytesPerSector, out uint lpNumberOfFreeClusters, out uint lpTotalNumberOfClusters);

    public async Task<CopyOutcome> CopyFileAsync(string sourcePath, string destinationPath, bool replace, bool verify,
        IProgress<CopyProgress>? progress, CancellationToken cancellationToken) =>
        await CopyFileAsync(sourcePath, destinationPath, replace, verify, progress, null, cancellationToken).ConfigureAwait(false);

    public async Task<CopyOutcome> CopyFileAsync(string sourcePath, string destinationPath, bool replace, bool verify,
        IProgress<CopyProgress>? progress, ManualResetEventSlim? running, CancellationToken cancellationToken)
    {
        sourcePath = Path.GetFullPath(sourcePath);
        destinationPath = Path.GetFullPath(destinationPath);
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("The source file is not available on a connected drive.", sourcePath);
        if (string.Equals(sourcePath, destinationPath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Source and destination are the same file.");
        var destinationFolder = Path.GetDirectoryName(destinationPath)
            ?? throw new IOException("The destination folder is invalid.");
        if (!Directory.Exists(destinationFolder))
            throw new DirectoryNotFoundException("The destination folder is not available.");
        if (File.Exists(destinationPath) && !replace)
            throw new IOException("The destination already exists.");

        var sourceBefore = new FileInfo(sourcePath);
        var length = sourceBefore.Length;
        var creationTimeUtc = sourceBefore.CreationTimeUtc;
        var modified = sourceBefore.LastWriteTimeUtc;
        var sourceAttributes = sourceBefore.Attributes;

        var temp = Path.Combine(destinationFolder, ".~sdh_tmp-" + Guid.NewGuid().ToString("N"));
        var timer = Stopwatch.StartNew();
        var journalRecorded = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_tempFileJournal is not null)
            {
                await _tempFileJournal.RecordAsync(temp, cancellationToken).ConfigureAwait(false);
                journalRecorded = true;
            }

            if (verify && _featureFlags.SinglePassVerifiedCopy)
            {
                await CopyVerifiedSinglePassAsync(
                    sourcePath, temp, destinationFolder, length, modified, progress, running, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await CopyWithCopyFileExAsync(
                    sourcePath, temp, length, modified, verify, progress, running, cancellationToken)
                    .ConfigureAwait(false);
            }

            running?.Wait(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            var targetAttributes = NormalizeAttributes(sourceAttributes);
            var hasReadOnly = (targetAttributes & FileAttributes.ReadOnly) != 0;

            // Apply timestamps and non-ReadOnly attributes while temp is writable, then publish atomically.
            ApplyMetadataBeforeRename(temp, creationTimeUtc, modified, targetAttributes);

            if (replace)
            {
                if (File.Exists(destinationPath))
                    File.Replace(temp, destinationPath, null, ignoreMetadataErrors: true);
                else
                    File.Move(temp, destinationPath, overwrite: true);
            }
            else
            {
                File.Move(temp, destinationPath);
            }

            // Re-apply full attributes (including ReadOnly) on the final destination after atomic rename.
            if (hasReadOnly)
                File.SetAttributes(destinationPath, targetAttributes);

            timer.Stop();
            progress?.Report(new(length, length));
            return new(sourcePath, destinationPath, length, timer.Elapsed, verify);
        }
        finally
        {
            TryDeleteTempFile(temp);
            if (journalRecorded && _tempFileJournal is not null && !File.Exists(temp))
            {
                try { await _tempFileJournal.RemoveAsync(temp, CancellationToken.None).ConfigureAwait(false); }
                catch { }
            }
        }
    }

    private async Task CopyVerifiedSinglePassAsync(
        string sourcePath,
        string tempPath,
        string destinationFolder,
        long expectedLength,
        DateTime expectedModifiedUtc,
        IProgress<CopyProgress>? progress,
        ManualResetEventSlim? running,
        CancellationToken cancellationToken)
    {
        byte[] sourceHash;
        long totalCopied = 0;

        // Read source once in a streaming loop with a pooled 512 KB buffer, hashing and writing to temp.
        using (var sourceHashAlg = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
            try
            {
                await using (var src = new FileStream(
                    sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    StreamBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await using (var dst = new FileStream(
                    tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    StreamBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    while (true)
                    {
                        running?.Wait(cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();

                        var read = await src.ReadAsync(buffer.AsMemory(0, StreamBufferSize), cancellationToken).ConfigureAwait(false);
                        if (read == 0) break;

                        running?.Wait(cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();

                        sourceHashAlg.AppendData(buffer, 0, read);
                        await dst.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        totalCopied += read;
                        progress?.Report(new(totalCopied, Math.Max(totalCopied, expectedLength)));
                        AfterChunkCopiedHook?.Invoke(totalCopied);
                    }

                    await dst.FlushAsync(cancellationToken).ConfigureAwait(false);
                    if (!FlushFileBuffers(dst.SafeFileHandle))
                    {
                        var err = Marshal.GetLastWin32Error();
                        throw new Win32Exception(err, "Windows could not flush the temporary file to disk.");
                    }
                } // dst and src handles are flushed and completely closed here.
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            sourceHash = sourceHashAlg.GetHashAndReset();
        }

        cancellationToken.ThrowIfCancellationRequested();
        EnsureSourceUnchanged(sourcePath, expectedLength, expectedModifiedUtc);

        BeforeVerifyReadHook?.Invoke(tempPath);

        // Re-open temp file with FILE_FLAG_NO_BUFFERING using a sector-aligned buffer to bypass Windows cache.
        var copyHash = await HashFileUnbufferedAsync(tempPath, destinationFolder, totalCopied, running, cancellationToken)
            .ConfigureAwait(false);

        if (!CryptographicOperations.FixedTimeEquals(sourceHash, copyHash))
            throw new IOException("SHA-256 verification failed. The destination was not replaced.");
    }

    private async Task CopyWithCopyFileExAsync(
        string sourcePath,
        string tempPath,
        long expectedLength,
        DateTime expectedModifiedUtc,
        bool verify,
        IProgress<CopyProgress>? progress,
        ManualResetEventSlim? running,
        CancellationToken cancellationToken)
    {
        bool cancel = false;
        var flags = GetCopyFileExFlags(expectedLength);
        CopyProgressRoutine callback = (total, transferred, _, __, ___, ____, _____, ______, _______) =>
        {
            try { running?.Wait(cancellationToken); }
            catch (OperationCanceledException) { cancel = true; return ProgressCancel; }
            if (cancellationToken.IsCancellationRequested) { cancel = true; return ProgressCancel; }
            progress?.Report(new(Math.Max(0, transferred), Math.Max(0, total)));
            return ProgressContinue;
        };

        await Task.Run(() =>
        {
            running?.Wait(cancellationToken);
            if (!CopyFileEx(sourcePath, tempPath, callback, IntPtr.Zero, ref cancel, flags))
            {
                var error = Marshal.GetLastWin32Error();
                cancellationToken.ThrowIfCancellationRequested();
                throw new Win32Exception(error, "Windows could not copy the source file.");
            }
            GC.KeepAlive(callback);
        }, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        EnsureSourceUnchanged(sourcePath, expectedLength, expectedModifiedUtc);

        if (verify)
        {
            BeforeVerifyReadHook?.Invoke(tempPath);
            var sourceHash = await HashAsync(sourcePath, running, cancellationToken).ConfigureAwait(false);
            var copyHash = await HashAsync(tempPath, running, cancellationToken).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(sourceHash, copyHash))
                throw new IOException("SHA-256 verification failed. The destination was not replaced.");
        }
    }

    private static void EnsureSourceUnchanged(string sourcePath, long expectedLength, DateTime expectedModifiedUtc)
    {
        var sourceAfter = new FileInfo(sourcePath);
        if (sourceAfter.Length != expectedLength || sourceAfter.LastWriteTimeUtc != expectedModifiedUtc)
            throw new IOException("The source changed during copying. The destination was not replaced.");
    }

    private static void ApplyMetadataBeforeRename(string tempPath, DateTime creationTimeUtc, DateTime lastWriteTimeUtc, FileAttributes targetAttributes)
    {
        // Clear ReadOnly on temp if CopyFileEx already propagated it so timestamp setters succeed.
        var current = File.GetAttributes(tempPath);
        if ((current & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(tempPath, current & ~FileAttributes.ReadOnly);

        File.SetCreationTimeUtc(tempPath, creationTimeUtc);
        File.SetLastWriteTimeUtc(tempPath, lastWriteTimeUtc);

        var preRenameAttributes = NormalizeAttributes(targetAttributes & ~FileAttributes.ReadOnly);
        File.SetAttributes(tempPath, preRenameAttributes);
    }

    private static FileAttributes NormalizeAttributes(FileAttributes attributes)
    {
        var masked = attributes & PreservedAttributesMask;
        return masked == 0 ? FileAttributes.Normal : masked;
    }

    private static void TryDeleteTempFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            try
            {
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static int GetSectorAlignment(string directoryPath)
    {
        try
        {
            var root = Path.GetPathRoot(directoryPath);
            if (!string.IsNullOrEmpty(root) && GetDiskFreeSpace(root, out _, out var bytesPerSector, out _, out _) && bytesPerSector > 0)
                return Math.Max(DefaultSectorAlignment, (int)bytesPerSector);
        }
        catch { }
        return DefaultSectorAlignment;
    }

    private static Task<byte[]> HashFileUnbufferedAsync(
        string path,
        string directoryPath,
        long expectedLength,
        ManualResetEventSlim? running,
        CancellationToken token) =>
        Task.Run(() =>
        {
            var sectorSize = GetSectorAlignment(directoryPath);
            var readBufferSize = ((VerifyReadBufferSize + sectorSize - 1) / sectorSize) * sectorSize;

            using var handle = CreateFile(
                path,
                GenericRead,
                FileShareRead,
                IntPtr.Zero,
                OpenExisting,
                FileFlagNoBuffering | FileFlagSequentialScan,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                var err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, "Windows could not re-open the temporary file for unbuffered verification.");
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var raw = ArrayPool<byte>.Shared.Rent(readBufferSize + sectorSize);
            var pin = GCHandle.Alloc(raw, GCHandleType.Pinned);
            try
            {
                var baseAddr = pin.AddrOfPinnedObject().ToInt64();
                var misalignment = (int)(baseAddr % sectorSize);
                var offset = misalignment == 0 ? 0 : sectorSize - misalignment;
                var alignedPtr = new IntPtr(baseAddr + offset);
                long totalRead = 0;

                while (true)
                {
                    running?.Wait(token);
                    token.ThrowIfCancellationRequested();

                    if (!ReadFile(handle, alignedPtr, (uint)readBufferSize, out var bytesRead, IntPtr.Zero))
                    {
                        var err = Marshal.GetLastWin32Error();
                        throw new Win32Exception(err, "Windows could not read the temporary file for unbuffered verification.");
                    }

                    if (bytesRead == 0) break;
                    totalRead += bytesRead;
                    hash.AppendData(raw, offset, (int)bytesRead);
                }

                if (totalRead != expectedLength)
                    throw new IOException("SHA-256 verification failed: destination size mismatch. The destination was not replaced.");

                return hash.GetHashAndReset();
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
                ArrayPool<byte>.Shared.Return(raw);
            }
        }, token);

    private static async Task<byte[]> HashAsync(string path, ManualResetEventSlim? running, CancellationToken token)
    {
        const int BufferSize = 256 * 1024;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (true)
            {
                running?.Wait(token);
                token.ThrowIfCancellationRequested();
                var read = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), token).ConfigureAwait(false);
                if (read == 0) return hash.GetHashAndReset();
                hash.AppendData(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
