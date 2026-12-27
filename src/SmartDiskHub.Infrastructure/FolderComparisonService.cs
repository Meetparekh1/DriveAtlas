using System.Security.Cryptography;
using SmartDiskHub.Application;
using SmartDiskHub.Domain;
using SmartDiskHub.Domain.Safety;

namespace SmartDiskHub.Infrastructure;

public enum FolderCompareMode
{
    ExactContent,
    NameAndSize
}

public enum FolderCompareMatchKind
{
    Duplicate,
    DifferentContent,
    OnlyInA,
    OnlyInB
}

public sealed record FolderCompareOptions(
    FolderCompareMode Mode=FolderCompareMode.ExactContent,
    bool IncludeSubfolders=true,
    bool MatchRenamedByContent=true);

public sealed record FolderCompareItem(
    FolderCompareMatchKind Kind,
    string DisplayName,
    string? RelativePathA,
    string? FullPathA,
    long? SizeA,
    string? RelativePathB,
    string? FullPathB,
    long? SizeB,
    bool VerifiedContent,
    bool RenamedOrMoved=false,
    string? Hash=null);

public sealed record FolderCompareProgress(
    string Phase,
    int Completed,
    int Total,
    string CurrentFile);

public sealed record FolderCompareSummary(
    string FolderA,
    string FolderB,
    IReadOnlyList<FolderCompareItem> Items,
    int DuplicateCount,
    int DifferentCount,
    int OnlyInACount,
    int OnlyInBCount,
    long DuplicateBytes,
    int SkippedCount,
    string? Warning=null);

public sealed record FolderCompareDeleteResult(
    int Deleted,
    int Failed,
    long ReclaimedBytes,
    string? Error,
    IReadOnlyList<string>? SucceededPaths = null,
    IReadOnlyList<DeleteFailedItem>? FailedItems = null,
    IReadOnlyList<DeleteBlockedItem>? BlockedItems = null,
    bool RequiresPermanentConfirmation = false);

public sealed class FolderComparisonService
{
    private const int SampleSize=4096;
    private readonly ISafeDeleteService? _safeDelete;
    private readonly FeatureFlags _featureFlags;

    public FolderComparisonService(ISafeDeleteService? safeDelete = null, FeatureFlags? featureFlags = null)
    {
        _safeDelete = safeDelete;
        _featureFlags = featureFlags ?? FeatureFlags.Default;
    }

    private sealed record ScannedFile(string FullPath,string RelativePath,string Name,long Size);

    public Task<FolderCompareSummary> CompareAsync(
        string folderA,
        string folderB,
        FolderCompareOptions options,
        IProgress<FolderCompareProgress>? progress,
        CancellationToken cancellationToken)=>Task.Run(()=>
    {
        var pathA=NormalizeAndValidate(folderA,"Folder A");
        var pathB=NormalizeAndValidate(folderB,"Folder B");

        if(string.Equals(pathA,pathB,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Folder A and Folder B are the same folder. Choose two different folders to compare.");

        var prefixA=pathA+Path.DirectorySeparatorChar;
        var prefixB=pathB+Path.DirectorySeparatorChar;
        if(prefixB.StartsWith(prefixA,StringComparison.OrdinalIgnoreCase) || prefixA.StartsWith(prefixB,StringComparison.OrdinalIgnoreCase))
            throw new IOException("One selected folder is inside the other. Choose two separate folders to avoid overlapping duplicates.");

        var skipped=0;
        string? firstWarning=null;

        progress?.Report(new("Scanning Folder A…",0,0,Path.GetFileName(pathA)));
        var filesA=ScanFolder(pathA,options.IncludeSubfolders,ref skipped,ref firstWarning,cancellationToken);

        progress?.Report(new("Scanning Folder B…",0,0,Path.GetFileName(pathB)));
        var filesB=ScanFolder(pathB,options.IncludeSubfolders,ref skipped,ref firstWarning,cancellationToken);

        var items=new List<FolderCompareItem>();
        var matchedA=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedB=new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var mapB=filesB.ToDictionary(f=>f.RelativePath,StringComparer.OrdinalIgnoreCase);
        var hashCache=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        var sampleCache=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);

        string GetSample(ScannedFile f)
        {
            if(sampleCache.TryGetValue(f.FullPath,out var cached)) return cached;
            var s=ComputeSampleSignature(f.FullPath,f.Size,cancellationToken);
            sampleCache[f.FullPath]=s;
            return s;
        }

        string GetHash(ScannedFile f)
        {
            if(hashCache.TryGetValue(f.FullPath,out var cached)) return cached;
            var h=ComputeSha256(f.FullPath,cancellationToken);
            hashCache[f.FullPath]=h;
            return h;
        }

        var pathMatches=filesA.Where(a=>mapB.ContainsKey(a.RelativePath)).ToList();
        var totalChecks=pathMatches.Count;
        var checkedCount=0;

        foreach(var fileA in pathMatches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fileB=mapB[fileA.RelativePath];
            checkedCount++;
            progress?.Report(new("Comparing matching paths…",checkedCount,Math.Max(1,totalChecks),fileA.RelativePath));

            if(fileA.Size!=fileB.Size)
            {
                items.Add(new(FolderCompareMatchKind.DifferentContent,fileA.Name,fileA.RelativePath,fileA.FullPath,fileA.Size,fileB.RelativePath,fileB.FullPath,fileB.Size,options.Mode==FolderCompareMode.ExactContent));
                matchedA.Add(fileA.RelativePath);
                matchedB.Add(fileB.RelativePath);
                continue;
            }

            if(options.Mode==FolderCompareMode.NameAndSize)
            {
                items.Add(new(FolderCompareMatchKind.Duplicate,fileA.Name,fileA.RelativePath,fileA.FullPath,fileA.Size,fileB.RelativePath,fileB.FullPath,fileB.Size,VerifiedContent:false));
                matchedA.Add(fileA.RelativePath);
                matchedB.Add(fileB.RelativePath);
                continue;
            }

            try
            {
                if(fileA.Size==0)
                {
                    items.Add(new(FolderCompareMatchKind.Duplicate,fileA.Name,fileA.RelativePath,fileA.FullPath,0,fileB.RelativePath,fileB.FullPath,0,VerifiedContent:true,Hash:"EMPTY"));
                }
                else if(GetSample(fileA)!=GetSample(fileB))
                {
                    items.Add(new(FolderCompareMatchKind.DifferentContent,fileA.Name,fileA.RelativePath,fileA.FullPath,fileA.Size,fileB.RelativePath,fileB.FullPath,fileB.Size,VerifiedContent:true));
                }
                else
                {
                    var hashA=GetHash(fileA);
                    var hashB=GetHash(fileB);
                    if(hashA==hashB)
                        items.Add(new(FolderCompareMatchKind.Duplicate,fileA.Name,fileA.RelativePath,fileA.FullPath,fileA.Size,fileB.RelativePath,fileB.FullPath,fileB.Size,VerifiedContent:true,Hash:hashA));
                    else
                        items.Add(new(FolderCompareMatchKind.DifferentContent,fileA.Name,fileA.RelativePath,fileA.FullPath,fileA.Size,fileB.RelativePath,fileB.FullPath,fileB.Size,VerifiedContent:true));
                }
                matchedA.Add(fileA.RelativePath);
                matchedB.Add(fileB.RelativePath);
            }
            catch(OperationCanceledException) { throw; }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException)
            {
                skipped++;
                firstWarning??=$"Skipped {fileA.RelativePath}: {error.Message}";
                matchedA.Add(fileA.RelativePath);
                matchedB.Add(fileB.RelativePath);
            }
        }

        // Check unmatched files for renamed/moved exact-content duplicates.
        if(options.Mode==FolderCompareMode.ExactContent && options.MatchRenamedByContent)
        {
            var unmatchedA=filesA.Where(a=>!matchedA.Contains(a.RelativePath)).ToList();
            var unmatchedB=filesB.Where(b=>!matchedB.Contains(b.RelativePath)).ToList();
            var bBySize=unmatchedB.GroupBy(b=>b.Size).ToDictionary(g=>g.Key,g=>g.ToList());
            var candidateGroups=unmatchedA.GroupBy(a=>a.Size).Where(g=>bBySize.ContainsKey(g.Key)).ToList();
            var totalCandidates=candidateGroups.Sum(g=>g.Count());
            var candidateDone=0;

            foreach(var group in candidateGroups)
            {
                var size=group.Key;
                var bList=bBySize[size];
                var bHashes=new Dictionary<string,Queue<ScannedFile>>(StringComparer.Ordinal);
                var bSamples=new Dictionary<string,List<ScannedFile>>(StringComparer.Ordinal);

                foreach(var b in bList)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var sample=size==0?"EMPTY":GetSample(b);
                        if(!bSamples.TryGetValue(sample,out var list)) bSamples[sample]=list=[];
                        list.Add(b);
                    }
                    catch(OperationCanceledException) { throw; }
                    catch(Exception error) when(error is IOException or UnauthorizedAccessException)
                    {
                        skipped++;
                        firstWarning??=$"Skipped {b.RelativePath}: {error.Message}";
                    }
                }

                foreach(var a in group)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    candidateDone++;
                    progress?.Report(new("Checking renamed or moved duplicates…",candidateDone,Math.Max(1,totalCandidates),a.RelativePath));

                    try
                    {
                        var sampleA=size==0?"EMPTY":GetSample(a);
                        if(!bSamples.TryGetValue(sampleA,out var sampleMatches) || sampleMatches.Count==0)
                            continue;

                        var hashA=size==0?"EMPTY":GetHash(a);
                        if(!bHashes.TryGetValue(hashA,out var ready))
                        {
                            ready=new Queue<ScannedFile>();
                            // Lazily hash only matching-sample B candidates not yet consumed.
                            foreach(var candidateB in sampleMatches.ToArray())
                            {
                                if(matchedB.Contains(candidateB.RelativePath)) continue;
                                try
                                {
                                    var hashB=size==0?"EMPTY":GetHash(candidateB);
                                    if(!bHashes.TryGetValue(hashB,out var q)) bHashes[hashB]=q=new Queue<ScannedFile>();
                                    if(!q.Contains(candidateB)) q.Enqueue(candidateB);
                                }
                                catch(OperationCanceledException) { throw; }
                                catch(Exception error) when(error is IOException or UnauthorizedAccessException)
                                {
                                    skipped++;
                                    firstWarning??=$"Skipped {candidateB.RelativePath}: {error.Message}";
                                }
                            }
                            bHashes.TryGetValue(hashA,out ready);
                        }

                        ScannedFile? pairedB=null;
                        while(ready is not null && ready.Count>0)
                        {
                            var next=ready.Dequeue();
                            if(!matchedB.Contains(next.RelativePath)) { pairedB=next; break; }
                        }

                        if(pairedB is not null)
                        {
                            items.Add(new(
                                FolderCompareMatchKind.Duplicate,
                                a.Name,
                                a.RelativePath,
                                a.FullPath,
                                a.Size,
                                pairedB.RelativePath,
                                pairedB.FullPath,
                                pairedB.Size,
                                VerifiedContent:true,
                                RenamedOrMoved:true,
                                Hash:hashA));
                            matchedA.Add(a.RelativePath);
                            matchedB.Add(pairedB.RelativePath);
                        }
                    }
                    catch(OperationCanceledException) { throw; }
                    catch(Exception error) when(error is IOException or UnauthorizedAccessException)
                    {
                        skipped++;
                        firstWarning??=$"Skipped {a.RelativePath}: {error.Message}";
                    }
                }
            }
        }

        foreach(var a in filesA.Where(x=>!matchedA.Contains(x.RelativePath)))
            items.Add(new(FolderCompareMatchKind.OnlyInA,a.Name,a.RelativePath,a.FullPath,a.Size,null,null,null,VerifiedContent:false));

        foreach(var b in filesB.Where(x=>!matchedB.Contains(x.RelativePath)))
            items.Add(new(FolderCompareMatchKind.OnlyInB,b.Name,null,null,null,b.RelativePath,b.FullPath,b.Size,VerifiedContent:false));

        var ordered=items
            .OrderBy(x=>x.Kind switch
            {
                FolderCompareMatchKind.Duplicate=>0,
                FolderCompareMatchKind.DifferentContent=>1,
                FolderCompareMatchKind.OnlyInA=>2,
                _=>3
            })
            .ThenByDescending(x=>x.SizeA??x.SizeB??0)
            .ThenBy(x=>x.DisplayName,StringComparer.OrdinalIgnoreCase)
            .ToList();

        var duplicates=ordered.Where(x=>x.Kind==FolderCompareMatchKind.Duplicate).ToList();
        return new FolderCompareSummary(
            pathA,
            pathB,
            ordered,
            duplicates.Count,
            ordered.Count(x=>x.Kind==FolderCompareMatchKind.DifferentContent),
            ordered.Count(x=>x.Kind==FolderCompareMatchKind.OnlyInA),
            ordered.Count(x=>x.Kind==FolderCompareMatchKind.OnlyInB),
            duplicates.Sum(x=>x.SizeB??x.SizeA??0),
            skipped,
            firstWarning);
    },cancellationToken);

    public async Task<FolderCompareDeleteResult> DeleteFilesAsync(
        IEnumerable<string> paths,
        bool permanent,
        CancellationToken cancellationToken)
    {
        if (_featureFlags.SafeDeleteService)
        {
            if (_safeDelete is null)
                throw new InvalidOperationException("FeatureFlags.SafeDeleteService is enabled, but no ISafeDeleteService was provided.");

            var distinct = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var safe = await _safeDelete.DeleteAsync(
                distinct,
                DeletionScope.UserConfirmedCompare,
                new SafeDeleteOptions
                {
                    ConfirmPermanentDelete = permanent,
                    PreferPermanentDelete = permanent,
                    SafetyContext = new SafetyCheckContext { UserConfirmedItem = true }
                },
                cancellationToken);

            var firstError = safe.FailedItems.FirstOrDefault()?.Error ?? safe.BlockedItems.FirstOrDefault()?.Message;
            return new FolderCompareDeleteResult(
                safe.SucceededPaths.Count,
                safe.FailedItems.Count,
                safe.ReclaimedBytes,
                firstError,
                safe.SucceededPaths,
                safe.FailedItems,
                safe.BlockedItems,
                safe.RequiresPermanentConfirmation);
        }

#pragma warning disable CS0618
        return await DeleteFilesLegacyAsync(paths, permanent, cancellationToken);
#pragma warning restore CS0618
    }

    [Obsolete("Remove after Phase 9 sign-off")]
    private Task<FolderCompareDeleteResult> DeleteFilesLegacyAsync(
        IEnumerable<string> paths,
        bool permanent,
        CancellationToken cancellationToken)=>Task.Run(()=>
    {
        var succeeded = new List<string>();
        var failedItems = new List<DeleteFailedItem>();
        long reclaimed=0;
        string? firstError=null;

        foreach(var raw in paths.Where(p=>!string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var full=Path.GetFullPath(raw);
                if(!File.Exists(full))
                {
                    var notFound=$"File not found: {full}";
                    failedItems.Add(new DeleteFailedItem(full, notFound));
                    firstError??=notFound;
                    continue;
                }
                var size=new FileInfo(full).Length;
                if(permanent)
                    File.Delete(full);
                else
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                        full,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                succeeded.Add(full);
                reclaimed+=size;
            }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                failedItems.Add(new DeleteFailedItem(raw, error.Message, error.HResult));
                firstError??=error.Message;
            }
        }
        return new FolderCompareDeleteResult(succeeded.Count,failedItems.Count,reclaimed,firstError,succeeded,failedItems,[]);
    },cancellationToken);

    private static string NormalizeAndValidate(string raw,string label)
    {
        if(string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException($"Choose {label}.");
        var full=Path.GetFullPath(raw.Trim().Trim('"')).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
        if(!Directory.Exists(full))
            throw new DirectoryNotFoundException($"{label} does not exist: {full}");
        return full;
    }

    private static List<ScannedFile> ScanFolder(
        string root,
        bool recursive,
        ref int skipped,
        ref string? firstWarning,
        CancellationToken cancellationToken)
    {
        var result=new List<ScannedFile>();
        var stack=new Stack<string>();
        stack.Push(root);

        while(stack.Count>0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current=stack.Pop();
            IEnumerable<string> entries;
            try { entries=Directory.EnumerateFileSystemEntries(current); }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException)
            {
                skipped++;
                firstWarning??=$"Skipped folder {current}: {error.Message}";
                continue;
            }

            foreach(var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var attrs=File.GetAttributes(entry);
                    if((attrs & FileAttributes.ReparsePoint)!=0) continue;
                    if((attrs & FileAttributes.Directory)!=0)
                    {
                        if(recursive) stack.Push(entry);
                    }
                    else
                    {
                        var info=new FileInfo(entry);
                        var rel=Path.GetRelativePath(root,entry).Replace('\\','/');
                        result.Add(new(entry,rel,info.Name,info.Length));
                    }
                }
                catch(Exception error) when(error is IOException or UnauthorizedAccessException)
                {
                    skipped++;
                    firstWarning??=$"Skipped {entry}: {error.Message}";
                }
            }
        }
        return result;
    }

    private static string ComputeSampleSignature(string filePath,long size,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream=new FileStream(filePath,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer=new byte[SampleSize];
        var read=stream.Read(buffer,0,buffer.Length);
        if(read>0) hash.AppendData(buffer,0,read);
        if(size>SampleSize)
        {
            token.ThrowIfCancellationRequested();
            stream.Seek(Math.Max(0,size-SampleSize),SeekOrigin.Begin);
            read=stream.Read(buffer,0,buffer.Length);
            if(read>0) hash.AppendData(buffer,0,read);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string ComputeSha256(string filePath,CancellationToken token)
    {
        using var stream=new FileStream(filePath,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        using var sha=SHA256.Create();
        var buffer=new byte[81920];
        int read;
        while((read=stream.Read(buffer,0,buffer.Length))>0)
        {
            token.ThrowIfCancellationRequested();
            sha.TransformBlock(buffer,0,read,null,0);
        }
        sha.TransformFinalBlock([],0,0);
        return Convert.ToHexString(sha.Hash!);
    }
}
