using SmartDiskHub.Domain;

namespace SmartDiskHub.Infrastructure;

public sealed record CleanerScanOptions(
    bool IncludeTempFiles=true,
    bool IncludeEmptyFiles=true,
    bool IncludeEmptyFolders=true);

public sealed record CleanerCandidate(
    string Name,
    string FullPath,
    string Category,
    long Size,
    bool IsFolder,
    DateTimeOffset ModifiedAt);

public sealed record CleanerDeleteResult(int Deleted,int Failed,long ReclaimedBytes,string? Error);

public sealed class StorageCleanerService
{
    private static readonly string[] TempExtensions=[".tmp",".temp",".bak",".old",".chk",".gid"];
    private static readonly HashSet<string> JunkFileNames=new(StringComparer.OrdinalIgnoreCase)
    {
        "Thumbs.db",".DS_Store"
    };

    public Task<IReadOnlyList<CleanerCandidate>> ScanAsync(
        string rootPath,
        CleanerScanOptions options,
        IProgress<string>? progress,
        CancellationToken token)=>Task.Run<IReadOnlyList<CleanerCandidate>>(() =>
    {
        if(string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
            throw new DirectoryNotFoundException($"Folder not found: {rootPath}");

        var results=new List<CleanerCandidate>();
        var stack=new Stack<string>();
        var visited=new List<(string Path,bool HasEntries)>();
        stack.Push(Path.GetFullPath(rootPath));
        var scannedCount=0;

        while(stack.Count>0)
        {
            token.ThrowIfCancellationRequested();
            var dir=stack.Pop();
            if(IsProtectedFolder(dir)) continue;

            IEnumerable<string> entries;
            try
            {
                entries=Directory.EnumerateFileSystemEntries(dir);
            }
            catch(Exception ex) when(ex is UnauthorizedAccessException or IOException)
            {
                continue;
            }

            var hasAnyEntry=false;
            foreach(var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                hasAnyEntry=true;
                scannedCount++;
                if(scannedCount%500==0) progress?.Report(entry);

                try
                {
                    var attrs=File.GetAttributes(entry);
                    if((attrs & FileAttributes.ReparsePoint)!=0) continue;

                    if((attrs & FileAttributes.Directory)!=0)
                    {
                        if(!IsProtectedFolder(entry))
                            stack.Push(entry);
                    }
                    else
                    {
                        var info=new FileInfo(entry);
                        var name=info.Name;
                        var rel=Path.GetRelativePath(rootPath,entry);
                        if(SystemFileFilter.IsExcludedEntry(name,rel,CatalogueItemKind.File))
                            continue;

                        if(options.IncludeTempFiles && IsTempOrJunkFile(name))
                        {
                            results.Add(new(name,entry,"Temp / Junk",info.Length,false,info.LastWriteTimeUtc));
                        }
                        else if(options.IncludeEmptyFiles && info.Length==0)
                        {
                            results.Add(new(name,entry,"Empty file",0,false,info.LastWriteTimeUtc));
                        }
                    }
                }
                catch(Exception ex) when(ex is UnauthorizedAccessException or IOException)
                {
                    // Skip inaccessible files/folders safely.
                }
            }

            if(options.IncludeEmptyFolders && !hasAnyEntry && !string.Equals(dir,Path.GetFullPath(rootPath),StringComparison.OrdinalIgnoreCase))
            {
                var info=new DirectoryInfo(dir);
                results.Add(new(info.Name,dir,"Empty folder",0,true,info.LastWriteTimeUtc));
            }
        }

        return results
            .OrderByDescending(x=>x.Size)
            .ThenBy(x=>x.Category,StringComparer.Ordinal)
            .ThenBy(x=>x.Name,StringComparer.OrdinalIgnoreCase)
            .ToList();
    },token);

    public Task<CleanerDeleteResult> DeleteAsync(
        IEnumerable<CleanerCandidate> items,
        bool permanent,
        CancellationToken token)=>Task.Run(() =>
    {
        var deleted=0;
        var failed=0;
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
                        deleted++;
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
                        deleted++;
                        reclaimed+=len;
                    }
                }
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                failed++;
                firstError??=$"{item.Name}: {ex.Message}";
            }
        }

        return new CleanerDeleteResult(deleted,failed,reclaimed,firstError);
    },token);

    public static bool IsTempOrJunkFile(string fileName)
    {
        if(JunkFileNames.Contains(fileName)) return true;
        if(fileName.StartsWith("~$",StringComparison.Ordinal)) return true;
        var ext=Path.GetExtension(fileName);
        return TempExtensions.Any(e=>string.Equals(e,ext,StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsProtectedFolder(string path)
    {
        var name=Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar));
        if(string.IsNullOrEmpty(name)) return false;
        return name.Equals("$Recycle.Bin",StringComparison.OrdinalIgnoreCase)
            || name.Equals("System Volume Information",StringComparison.OrdinalIgnoreCase)
            || name.Equals("Windows",StringComparison.OrdinalIgnoreCase)
            || name.Equals("Program Files",StringComparison.OrdinalIgnoreCase)
            || name.Equals("Program Files (x86)",StringComparison.OrdinalIgnoreCase)
            || name.Equals("ProgramData",StringComparison.OrdinalIgnoreCase)
            || name.Equals(".git",StringComparison.OrdinalIgnoreCase);
    }
}
