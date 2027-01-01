using System.IO.Enumeration;
using SmartDiskHub.Application;
using SmartDiskHub.Domain;
using SmartDiskHub.Domain.Safety;

namespace SmartDiskHub.Infrastructure;

public sealed record CleanerScanOptions(
    bool IncludeTempFiles=true,
    bool IncludeEmptyFiles=true,
    bool IncludeEmptyFolders=true,
    bool IncludeBackupAndOldFiles=true,
    TimeSpan? MinimumFileAge=null)
{
    public TimeSpan EffectiveMinimumFileAge => MinimumFileAge ?? TimeSpan.FromHours(24);
}

public sealed record CleanerCandidate(
    string Name,
    string FullPath,
    string Category,
    long Size,
    bool IsFolder,
    DateTimeOffset ModifiedAt);

public sealed record CleanerDeleteResult(
    int Deleted,
    int Failed,
    long ReclaimedBytes,
    string? Error,
    IReadOnlyList<string>? SucceededPaths = null,
    IReadOnlyList<DeleteFailedItem>? FailedItems = null,
    IReadOnlyList<DeleteBlockedItem>? BlockedItems = null,
    bool RequiresPermanentConfirmation = false);

public sealed class StorageCleanerService
{
    public const string CategoryTempJunk = "Temp / Junk";
    public const string CategoryBackupAndOld = "Backup & old files (review)";
    public const string CategoryEmptyFile = "Empty file";
    public const string CategoryEmptyFolder = "Empty folder";

    private static readonly string[] TempExtensions=[".tmp",".temp",".chk",".gid"];
    private static readonly string[] BackupAndOldExtensions=[".bak",".old"];
    private static readonly HashSet<string> JunkFileNames=new(StringComparer.OrdinalIgnoreCase)
    {
        "Thumbs.db",".DS_Store"
    };
    private static readonly string[] DisallowedEmptyFolderRoots = BuildDisallowedEmptyFolderRoots();

    private static string[] BuildDisallowedEmptyFolderRoots()
    {
        string[] raw =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        ];
        return raw
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private readonly ISafeDeleteService? _safeDelete;
    private readonly FeatureFlags _featureFlags;
    private readonly IPathSafetyGuard _safetyGuard;

    public StorageCleanerService(
        ISafeDeleteService? safeDelete = null,
        FeatureFlags? featureFlags = null,
        IPathSafetyGuard? safetyGuard = null)
    {
        _safeDelete = safeDelete;
        _featureFlags = featureFlags ?? FeatureFlags.Default;
        _safetyGuard = safetyGuard ?? SystemFileFilter.Guard;
    }

    public Task<IReadOnlyList<CleanerCandidate>> ScanAsync(
        string rootPath,
        CleanerScanOptions options,
        IProgress<string>? progress,
        CancellationToken token)=>Task.Run<IReadOnlyList<CleanerCandidate>>(() =>
    {
        if(string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
            throw new DirectoryNotFoundException($"Folder not found: {rootPath}");

        var minAge = options.EffectiveMinimumFileAge;
        var cutoffUtc = DateTime.UtcNow - minAge;
        var rootFull = Path.GetFullPath(rootPath);
        var results=new List<CleanerCandidate>();
        var stack=new Stack<string>();
        stack.Push(rootFull);
        var scannedCount=0;

        while(stack.Count>0)
        {
            token.ThrowIfCancellationRequested();
            var dir=stack.Pop();
            var dirName=Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar));
            if(!string.IsNullOrEmpty(dirName) && _safetyGuard.IsAlwaysBlockedFolderName(dirName)) continue;

            var hasAnyEntry=false;
            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            try
            {
                var enumerable = new FileSystemEnumerable<(string Name, string FullPath, long Length, bool IsDir, DateTime LastWriteUtc)>(
                    dir,
                    (ref FileSystemEntry e) => (
                        e.FileName.ToString(),
                        e.ToFullPath(),
                        e.IsDirectory ? 0L : e.Length,
                        e.IsDirectory,
                        e.LastWriteTimeUtc.UtcDateTime),
                    enumOptions);

                foreach (var entry in enumerable)
                {
                    token.ThrowIfCancellationRequested();
                    hasAnyEntry = true;
                    scannedCount++;
                    if (scannedCount % 500 == 0) progress?.Report(entry.FullPath);

                    if (entry.IsDir)
                    {
                        if (string.IsNullOrEmpty(entry.Name) || !_safetyGuard.IsAlwaysBlockedFolderName(entry.Name))
                            stack.Push(entry.FullPath);
                        continue;
                    }

                    // Filter by filename/extension and Length == 0 before secondary path or age checks.
                    var name = entry.Name;
                    if (IsOfficeLockFile(name))
                        continue;

                    string? category = null;
                    if (options.IncludeTempFiles && IsTempOrJunkFile(name))
                        category = CategoryTempJunk;
                    else if (options.IncludeBackupAndOldFiles && IsBackupOrOldFile(name))
                        category = CategoryBackupAndOld;
                    else if (options.IncludeEmptyFiles && entry.Length == 0)
                        category = CategoryEmptyFile;

                    if (category is null)
                        continue;

                    if (minAge > TimeSpan.Zero && entry.LastWriteUtc > cutoffUtc)
                        continue;

                    var rel = Path.GetRelativePath(rootFull, entry.FullPath);
                    if (SystemFileFilter.IsExcludedEntry(name, rel, CatalogueItemKind.File))
                        continue;

                    results.Add(new(name, entry.FullPath, category, category == CategoryEmptyFile ? 0 : entry.Length, false, entry.LastWriteUtc));
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                continue;
            }

            if(options.IncludeEmptyFolders
               && !hasAnyEntry
               && !string.Equals(dir,rootFull,StringComparison.OrdinalIgnoreCase)
               && !IsEmptyFolderDisallowedRoot(dir)
               && IsConfirmedAccessibleEmptyDirectory(dir))
            {
                try
                {
                    var info=new DirectoryInfo(dir);
                    results.Add(new(info.Name,dir,CategoryEmptyFolder,0,true,info.LastWriteTimeUtc));
                }
                catch(Exception ex) when(ex is UnauthorizedAccessException or IOException) { }
            }
        }

        return results
            .OrderByDescending(x=>x.Size)
            .ThenBy(x=>x.Category,StringComparer.Ordinal)
            .ThenBy(x=>x.Name,StringComparer.OrdinalIgnoreCase)
            .ToList();
    },token);

    private static bool IsConfirmedAccessibleEmptyDirectory(string dir)
    {
        try
        {
            return !Directory.EnumerateFileSystemEntries(dir).Any();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public async Task<CleanerDeleteResult> DeleteAsync(
        IEnumerable<CleanerCandidate> items,
        bool permanent,
        CancellationToken token)
    {
        if (_featureFlags.SafeDeleteService)
        {
            if (_safeDelete is null)
                throw new InvalidOperationException("FeatureFlags.SafeDeleteService is enabled, but no ISafeDeleteService was provided.");

            var ordered = items
                .OrderBy(x => x.IsFolder ? 1 : 0)
                .ThenByDescending(x => x.FullPath.Length)
                .ToList();

            var files = ordered.Where(x => !x.IsFolder).Select(x => x.FullPath).ToList();
            var folders = ordered.Where(x => x.IsFolder).Select(x => x.FullPath).ToList();

            var succeeded = new List<string>();
            var failed = new List<DeleteFailedItem>();
            var blocked = new List<DeleteBlockedItem>();
            var requiresPerm = false;
            long reclaimed = 0;

            var options = new SafeDeleteOptions
            {
                ConfirmPermanentDelete = permanent,
                PreferPermanentDelete = permanent
            };

            if (files.Count > 0)
            {
                var fileResult = await _safeDelete.DeleteAsync(files, DeletionScope.AutoCleaner, options, token);
                succeeded.AddRange(fileResult.SucceededPaths);
                failed.AddRange(fileResult.FailedItems);
                blocked.AddRange(fileResult.BlockedItems);
                requiresPerm |= fileResult.RequiresPermanentConfirmation;
                reclaimed += fileResult.ReclaimedBytes;
            }

            if (folders.Count > 0)
            {
                var folderResult = await _safeDelete.DeleteAsync(folders, DeletionScope.AutoCleaner, options, token);
                succeeded.AddRange(folderResult.SucceededPaths);
                failed.AddRange(folderResult.FailedItems);
                blocked.AddRange(folderResult.BlockedItems);
                requiresPerm |= folderResult.RequiresPermanentConfirmation;
                reclaimed += folderResult.ReclaimedBytes;
            }

            var firstError = failed.FirstOrDefault()?.Error ?? blocked.FirstOrDefault()?.Message;
            return new CleanerDeleteResult(
                succeeded.Count,
                failed.Count,
                reclaimed,
                firstError,
                succeeded,
                failed,
                blocked,
                requiresPerm);
        }

#pragma warning disable CS0618
        return await DeleteLegacyAsync(items, permanent, token);
#pragma warning restore CS0618
    }

    [Obsolete("Remove after Phase 9 sign-off")]
    private Task<CleanerDeleteResult> DeleteLegacyAsync(
        IEnumerable<CleanerCandidate> items,
        bool permanent,
        CancellationToken token)=>Task.Run(() =>
    {
        var succeeded = new List<string>();
        var failedItems = new List<DeleteFailedItem>();
        long reclaimed=0;
        string? firstError=null;

        // Delete files first, then folders (deepest first).
        var ordered=items
            .OrderBy(x=>x.IsFolder?1:0)
            .ThenByDescending(x=>x.FullPath.Length)
            .ToList();

        foreach(var item in ordered)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if(item.IsFolder)
                {
                    if(Directory.Exists(item.FullPath))
                    {
                        if(permanent)
                            Directory.Delete(item.FullPath,false);
                        else
                            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(
                                item.FullPath,
                                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                        succeeded.Add(item.FullPath);
                    }
                }
                else
                {
                    if(File.Exists(item.FullPath))
                    {
                        var len=new FileInfo(item.FullPath).Length;
                        if(permanent)
                            File.Delete(item.FullPath);
                        else
                            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                                item.FullPath,
                                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                        succeeded.Add(item.FullPath);
                        reclaimed+=len;
                    }
                }
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                var err=$"{item.Name}: {ex.Message}";
                failedItems.Add(new DeleteFailedItem(item.FullPath, err, ex.HResult));
                firstError??=err;
            }
        }

        return new CleanerDeleteResult(succeeded.Count,failedItems.Count,reclaimed,firstError,succeeded,failedItems,[]);
    },token);

    public static bool IsTempOrJunkFile(string fileName)
    {
        if(JunkFileNames.Contains(fileName)) return true;
        var ext=Path.GetExtension(fileName);
        return TempExtensions.Any(e=>string.Equals(e,ext,StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsBackupOrOldFile(string fileName)
    {
        var ext=Path.GetExtension(fileName);
        return BackupAndOldExtensions.Any(e=>string.Equals(e,ext,StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsOfficeLockFile(string fileName) =>
        fileName.StartsWith("~$",StringComparison.Ordinal);

    public static bool IsFileOpenByAnotherProcess(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private bool IsEmptyFolderDisallowedRoot(string path)
    {
        if (!_safetyGuard.Check(path, DeletionScope.AutoCleaner).IsAllowed)
            return true;

        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var normRoot in DisallowedEmptyFolderRoots)
        {
            if (string.Equals(full, normRoot, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
