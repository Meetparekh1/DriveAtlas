using System.Text.Json;
using SmartDiskHub.Application;
using SmartDiskHub.Domain;
using SmartDiskHub.Domain.Safety;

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
    string? Error,
    IReadOnlyList<string>? SucceededDeletedPaths = null,
    IReadOnlyList<DeleteFailedItem>? FailedDeleteItems = null,
    IReadOnlyList<DeleteBlockedItem>? BlockedDeleteItems = null,
    bool RequiresPermanentConfirmation = false);

public sealed record SyncPairConfig(
    string Id,
    string Name,
    string SourceFolder,
    string DestinationFolder,
    bool DeleteExtra,
    bool VerifyCopy,
    string ScheduleInterval,
    DateTimeOffset? LastSyncAt=null);

public sealed class FolderSyncService(
    ICopyService copyService,
    ISafeDeleteService? safeDelete = null,
    FeatureFlags? featureFlags = null)
{
    private readonly FeatureFlags _featureFlags = featureFlags ?? FeatureFlags.Default;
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
        if(srcRoot.StartsWith(dstRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Source folder cannot be inside the destination folder.");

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

            long srcLen;
            DateTime srcWriteUtc;
            try
            {
                var srcInfo=new FileInfo(srcFile);
                if((srcInfo.Attributes & FileAttributes.ReparsePoint)!=0) continue;
                srcLen=srcInfo.Length;
                srcWriteUtc=srcInfo.LastWriteTimeUtc;
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if(!File.Exists(dstFile))
            {
                items.Add(new(rel,srcFile,dstFile,SyncActionKind.CopyNew,srcLen));
                totalCopyBytes+=srcLen;
            }
            else
            {
                long dstLen;
                DateTime dstWriteUtc;
                try
                {
                    var dstInfo=new FileInfo(dstFile);
                    if((dstInfo.Attributes & FileAttributes.ReparsePoint)!=0) continue;
                    dstLen=dstInfo.Length;
                    dstWriteUtc=dstInfo.LastWriteTimeUtc;
                }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                // Consider modified if size differs or source timestamp is >2s newer (handles FAT/exFAT rounding).
                if(srcLen!=dstLen || srcWriteUtc > dstWriteUtc.AddSeconds(2))
                {
                    items.Add(new(rel,srcFile,dstFile,SyncActionKind.UpdateModified,srcLen));
                    totalCopyBytes+=srcLen;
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
                    try
                    {
                        var info=new FileInfo(dstFile);
                        if((info.Attributes & FileAttributes.ReparsePoint)!=0) continue;
                        items.Add(new(rel,string.Empty,dstFile,SyncActionKind.DeleteExtra,info.Length));
                    }
                    catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }
                }
            }
        }

        return new SyncPlan(items,unchanged,totalCopyBytes);
    },token);

    public async Task<SyncExecutionResult> ExecutePlanAsync(
        SyncPlan plan,
        bool verify,
        IProgress<(int Done,int Total,string Current)>? progress,
        CancellationToken token,
        bool confirmPermanentDelete = false,
        bool confirmDeleteExtra = false)
    {
        var copied=0;
        var updated=0;
        var deleted=0;
        var failed=0;
        long bytes=0;
        string? firstError=null;
        var total=plan.Items.Count;
        var pendingDeletes=new List<SyncPlanItem>();
        var succeededDeletes=new List<string>();
        var failedDeletes=new List<DeleteFailedItem>();
        var blockedDeletes=new List<DeleteBlockedItem>();
        var requiresPermanentConfirmation=false;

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
                    pendingDeletes.Add(item);
                }
            }
            catch(OperationCanceledException) { throw; }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                failed++;
                firstError??=$"{item.RelativePath}: {ex.Message}";
            }
        }

        if(pendingDeletes.Count>0 && !confirmDeleteExtra)
        {
            foreach(var item in pendingDeletes)
            {
                blockedDeletes.Add(new DeleteBlockedItem(
                    item.DestinationPath,
                    SafetyReasonCode.UserConfirmationRequired,
                    "Extra file deletion skipped because explicit confirmation was not provided for this run."));
            }
            firstError??="Extra file deletion skipped because explicit confirmation was not provided for this run.";
            pendingDeletes.Clear();
        }

        if(pendingDeletes.Count>0)
        {
            if(_featureFlags.SafeDeleteService)
            {
                if(safeDelete is null)
                    throw new InvalidOperationException("FeatureFlags.SafeDeleteService is enabled, but no ISafeDeleteService was provided.");

                var safeRes=await safeDelete.DeleteAsync(
                    pendingDeletes.Select(x=>x.DestinationPath),
                    DeletionScope.UserConfirmedSync,
                    new SafeDeleteOptions
                    {
                        ConfirmPermanentDelete=confirmPermanentDelete,
                        PreferPermanentDelete=false,
                        SafetyContext=new SafetyCheckContext { UserConfirmedItem=true }
                    },
                    token);

                succeededDeletes.AddRange(safeRes.SucceededPaths);
                failedDeletes.AddRange(safeRes.FailedItems);
                blockedDeletes.AddRange(safeRes.BlockedItems);
                requiresPermanentConfirmation=safeRes.RequiresPermanentConfirmation;
                deleted=safeRes.SucceededPaths.Count;
                failed+=safeRes.FailedItems.Count;
                firstError??=safeRes.FailedItems.FirstOrDefault()?.Error ?? safeRes.BlockedItems.FirstOrDefault()?.Message;
            }
            else
            {
                foreach(var item in pendingDeletes)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
#pragma warning disable CS0618
                        if(DeleteExtraLegacy(item.DestinationPath))
                        {
                            succeededDeletes.Add(item.DestinationPath);
                            deleted++;
                        }
#pragma warning restore CS0618
                    }
                    catch(OperationCanceledException) { throw; }
                    catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or NotSupportedException)
                    {
                        failed++;
                        var err=$"{item.RelativePath}: {ex.Message}";
                        failedDeletes.Add(new DeleteFailedItem(item.DestinationPath, err, ex.HResult));
                        firstError??=err;
                    }
                }
            }
        }

        progress?.Report((total,total,"Done"));
        return new SyncExecutionResult(
            copied,
            updated,
            deleted,
            failed,
            bytes,
            firstError,
            succeededDeletes,
            failedDeletes,
            blockedDeletes,
            requiresPermanentConfirmation);
    }

    [Obsolete("Remove after Phase 9 sign-off")]
    private static bool DeleteExtraLegacy(string destinationPath)
    {
        if(!File.Exists(destinationPath)) return false;
        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
            destinationPath,
            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        return true;
    }

    public static IReadOnlyList<SyncPairConfig> LoadPairs(string filePath)
    {
        if(!File.Exists(filePath)) return [];
        try
        {
            var json=File.ReadAllText(filePath);
            return JsonSerializer.Deserialize<List<SyncPairConfig>>(json)??[];
        }
        catch(Exception ex) when(ex is IOException or JsonException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Failed to load sync pairs from '{0}': {1}", filePath, ex.Message);
            return [];
        }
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
            foreach(var f in files)
            {
                bool isReparse;
                try { isReparse=(File.GetAttributes(f) & FileAttributes.ReparsePoint)!=0; }
                catch { continue; }
                if(!isReparse) yield return f;
            }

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
