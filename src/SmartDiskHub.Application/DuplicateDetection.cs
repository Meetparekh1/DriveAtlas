namespace SmartDiskHub.Application;

public sealed record DuplicateFile(string DriveId,string VolumeKey,string RelativePath,string Name,long Size,
    string MountPoint,string? Sha256,bool Online,long? IndexedSeconds=null,bool FromCache=false,long LastWriteUtcTicks=0);
public sealed record DuplicateGroup(long Size,IReadOnlyList<DuplicateFile> Files,bool Verified,DuplicateMode Mode=DuplicateMode.Balanced,bool Cached=false)
{
    public string VerificationLabel => Mode == DuplicateMode.Instant
        ? "May be outdated"
        : Verified ? "Duplicates" : "Possible duplicates";
}
public enum DuplicateScanStage { Grouping, Sampling, Verifying }
public sealed record DuplicateScanProgress(DuplicateScanStage Stage,long Completed,long Total,string CurrentPath,long Skipped=0,int Pass=0,IReadOnlyList<DuplicateGroup>? Results=null);
public enum DuplicateMode
{
    Instant = 0,
    Quick = 1,
    Balanced = 2,
    Fast = Balanced,
    Exact = 3,
    Full = Exact
}
public sealed record DuplicateScanOptions(
    long MinimumSize=1,
    bool CrossDriveOnly=false,
    DuplicateMode Mode=DuplicateMode.Balanced,
    IReadOnlyDictionary<string,int>? Workers=null,
    bool WarmIndex=false,
    int ReadBufferBytes=256*1024,
    IReadOnlyList<string>? IncludeFolders=null,
    IReadOnlyList<string>? ExcludeFolders=null,
    bool IncludeSystemAndHidden=false,
    bool LimitHashingReadSpeed=false,
    int MaxHashingBytesPerSecond=0,
    IReadOnlyDictionary<string,int>? MaxHashingBytesPerSecondByDrive=null);

public interface IDuplicateDetectionService
{
    Task<IReadOnlyList<DuplicateGroup>> FindCandidatesAsync(IReadOnlyDictionary<(string DriveId,string VolumeKey),string> onlineVolumes,IProgress<DuplicateScanProgress>? progress,CancellationToken token,DuplicateScanOptions? options=null);
    Task<IReadOnlyList<DuplicateGroup>> VerifyCandidatesAsync(IReadOnlyDictionary<(string DriveId,string VolumeKey),string> onlineVolumes,IProgress<DuplicateScanProgress>? progress,CancellationToken token,DuplicateScanOptions? options=null);
    Task<IReadOnlyList<DuplicateGroup>> ScanAsync(IReadOnlyDictionary<(string DriveId,string VolumeKey),string> onlineVolumes,IProgress<DuplicateScanProgress>? progress,CancellationToken token,DuplicateScanOptions options);
    Task<IReadOnlyList<DuplicateGroup>> VerifyGroupsAsync(IReadOnlyList<DuplicateGroup> groups,IProgress<DuplicateScanProgress>? progress,CancellationToken token);
}
