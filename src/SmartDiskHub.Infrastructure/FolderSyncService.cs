using System.Text.Json;
using SmartDiskHub.Application;

namespace SmartDiskHub.Infrastructure;

public enum SyncActionKind
{
    CopyNew,
    UpdateModified,
    DeleteExtra
}

public sealed record SyncPlanItem(
    string RelativePath,
    string SourcePath,
    string DestinationPath,
    SyncActionKind Action,
    long Size);

public sealed record SyncPlan(
    IReadOnlyList<SyncPlanItem> Items,
    int UnchangedCount,
    long TotalCopyBytes);

public sealed record SyncExecutionResult(
    int Copied,
    int Updated,
    int Deleted,
    int Failed,
    long BytesCopied,
    string? Error);

public sealed record SyncPairConfig(
    string Id,
    string Name,
    string SourceFolder,
    string DestinationFolder,
    bool DeleteExtra,
    bool VerifyCopy,
    string ScheduleInterval,
    DateTimeOffset? LastSyncAt=null);

public sealed class FolderSyncService(ICopyService copyService)
{
    public Task<SyncPlan> BuildPlanAsync(
        string sourceFolder,
        string destinationFolder,
        bool deleteExtra,
        CancellationToken token)=>Task.Run(() =>
    {
        if(string.IsNullOrWhiteSpace(sourceFolder) || !Directory.Exists(sourceFolder))
            throw new DirectoryNotFoundException($"Source folder not found: {sourceFolder}");
        if(string.IsNullOrWhiteSpace(destinationFolder))
            throw new ArgumentException("Destination folder is required.");

        var srcRoot=Path.GetFullPath(sourceFolder).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
        var dstRoot=Path.GetFullPath(destinationFolder).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);

        if(string.Equals(srcRoot,dstRoot,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Source and destination folders must be different.");
        if(dstRoot.StartsWith(srcRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Destination folder cannot be inside the source folder.");

        var items=new List<SyncPlanItem>();
        var unchanged=0;
        long totalCopyBytes=0;
        var seenRelative=new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach(var srcFile in EnumerateFilesSafe(srcRoot,token))
        {
            token.ThrowIfCancellationRequested();
            var rel=Path.GetRelativePath(srcRoot,srcFile);
            seenRelative.Add(rel);
            var dstFile=Path.Combine(dstRoot,rel);
            var srcInfo=new FileInfo(srcFile);

            if(!File.Exists(dstFile))
            {
                items.Add(new(rel,srcFile,dstFile,SyncActionKind.CopyNew,srcInfo.Length));
                totalCopyBytes+=srcInfo.Length;
            }
            else
            {
                var dstInfo=new FileInfo(dstFile);
                // Consider modified if size differs or source timestamp is >2s newer (handles FAT/exFAT rounding).
                if(srcInfo.Length!=dstInfo.Length || srcInfo.LastWriteTimeUtc > dstInfo.LastWriteTimeUtc.AddSeconds(2))
                {
                    items.Add(new(rel,srcFile,dstFile,SyncActionKind.UpdateModified,srcInfo.Length));
                    totalCopyBytes+=srcInfo.Length;
                }
                else
                {
                    unchanged++;
                }
            }
        }

        if(deleteExtra && Directory.Exists(dstRoot))
        {
            foreach(var dstFile in EnumerateFilesSafe(dstRoot,token))
            {
                token.ThrowIfCancellationRequested();
                var rel=Path.GetRelativePath(dstRoot,dstFile);
                if(!seenRelative.Contains(rel))
                {
                    var len=new FileInfo(dstFile).Length;
                    items.Add(new(rel,string.Empty,dstFile,SyncActionKind.DeleteExtra,len));
                }
            }
        }

        return new SyncPlan(items,unchanged,totalCopyBytes);
    },token);

    public async Task<SyncExecutionResult> ExecutePlanAsync(
        SyncPlan plan,
        bool verify,
        IProgress<(int Done,int Total,string Current)>? progress,
        CancellationToken token)
    {
        var copied=0;
        var updated=0;
        var deleted=0;
        var failed=0;
        long bytes=0;
        string? firstError=null;
        var total=plan.Items.Count;

        for(var i=0;i<total;i++)
        {
            token.ThrowIfCancellationRequested();
            var item=plan.Items[i];
            progress?.Report((i,total,item.RelativePath));

            try
            {
                if(item.Action is SyncActionKind.CopyNew or SyncActionKind.UpdateModified)
                {
                    var dstDir=Path.GetDirectoryName(item.DestinationPath);
                    if(!string.IsNullOrEmpty(dstDir)) Directory.CreateDirectory(dstDir);
                    await copyService.CopyFileAsync(
                        item.SourcePath,
                        item.DestinationPath,
                        replace:item.Action==SyncActionKind.UpdateModified,
                        verify:verify,
                        progress:null,
                        token);

                    if(item.Action==SyncActionKind.CopyNew) copied++;
                    else updated++;
                    bytes+=item.Size;
                }
                else if(item.Action==SyncActionKind.DeleteExtra)
                {
                    if(File.Exists(item.DestinationPath))
                    {
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                            item.DestinationPath,
                            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                        deleted++;
                    }
                }
            }
            catch(OperationCanceledException) { throw; }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                failed++;
                firstError??=$"{item.RelativePath}: {ex.Message}";
            }
        }

        progress?.Report((total,total,"Done"));
        return new SyncExecutionResult(copied,updated,deleted,failed,bytes,firstError);
    }

    public static IReadOnlyList<SyncPairConfig> LoadPairs(string filePath)
    {
        if(!File.Exists(filePath)) return [];
        try
        {
            var json=File.ReadAllText(filePath);
            return JsonSerializer.Deserialize<List<SyncPairConfig>>(json)??[];
        }
        catch { return []; }
    }

    public static void SavePairs(string filePath,IEnumerable<SyncPairConfig> pairs)
    {
        var dir=Path.GetDirectoryName(filePath);
        if(!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var json=JsonSerializer.Serialize(pairs,new JsonSerializerOptions { WriteIndented=true });
        File.WriteAllText(filePath,json);
    }

    private static IEnumerable<string> EnumerateFilesSafe(string root,CancellationToken token)
    {
        var stack=new Stack<string>();
        stack.Push(root);
        while(stack.Count>0)
        {
            token.ThrowIfCancellationRequested();
            var dir=stack.Pop();
            IEnumerable<string> files;
            try { files=Directory.EnumerateFiles(dir); }
            catch(Exception ex) when(ex is UnauthorizedAccessException or IOException) { continue; }
            foreach(var f in files) yield return f;

            IEnumerable<string> subdirs;
            try { subdirs=Directory.EnumerateDirectories(dir); }
            catch(Exception ex) when(ex is UnauthorizedAccessException or IOException) { continue; }
            foreach(var sub in subdirs)
            {
                try
                {
                    if((File.GetAttributes(sub) & FileAttributes.ReparsePoint)==0)
                        stack.Push(sub);
                }
                catch { }
            }
        }
    }
}
