namespace SmartDiskHub.Domain;

public enum ConnectionKind { Internal, External, Unknown }
public enum MatchKind { New, Matched, NeedsConfirmation }

public sealed record VolumeSnapshot(string MountPoint, string VolumeGuid, string FileSystemSerial,
    string Label, string FileSystem, long Capacity, long FreeSpace);
public sealed record DiskSnapshot(string DevicePath, string Model, string Serial, string Signature,
    long Capacity, ConnectionKind Connection, IReadOnlyList<VolumeSnapshot> Volumes)
{
    public bool SolidState { get; init; }
    public string EvidenceKey => string.Join("|", Serial.Trim(), Signature.Trim(), Model.Trim(), Capacity);
}
public sealed record SavedDisk(Guid Id, string Name, DiskSnapshot Evidence, DateTimeOffset LastSeen);
public sealed record IdentityMatch(MatchKind Kind, Guid? DiskId, string Reason, IReadOnlyList<Guid> Candidates);
public sealed record DiscoveryResult(IReadOnlyList<DiskSnapshot> Disks, DateTimeOffset ObservedAt);

public enum CatalogueItemKind { File, Folder, Issue }
public sealed record CatalogueEntry(Guid DriveId, string VolumeKey, string RelativePath, string ParentPath,
    string Name, string Extension, CatalogueItemKind Kind, long Size, DateTimeOffset ModifiedAt,
    string? IssueDetail=null);
public sealed record IndexedVolume(Guid DriveId, string VolumeKey, string Label, string LastMountPoint,
    DateTimeOffset IndexedAt, long EntryCount,long FileCount=0,long FolderCount=0,long ExcludedCount=0,
    long FailedCount=0,long PendingCount=0,bool IsPreview=false);
public sealed record CatalogueResult(CatalogueEntry Entry, string DriveName, string VolumeLabel,
    string LastMountPoint, DateTimeOffset IndexedAt,long SortId=0,int SourceRank=0);
public enum CatalogueSortOrder { Relevance, SizeDesc, ModifiedDesc, NameAsc }
public sealed record CatalogueQuery(string Text, CatalogueItemKind? Kind=null, Guid? DriveId=null, int Limit=500,
    long? MinimumSize=null,long? MaximumSize=null,bool? OnlineOnly=null,IReadOnlySet<Guid>? OnlineDriveIds=null,
    IReadOnlyList<string>? Extensions=null,long? ModifiedAfterUnix=null,CatalogueSortOrder SortOrder=CatalogueSortOrder.Relevance,
    bool ExcludeSystemFiles=true, bool Interactive=false, bool MatchInFolderNames=false);
public sealed record CatalogueScanCount(long Files, long Folders, long Issues=0)
{
    public long Items => Files+Folders+Issues;
}
public sealed record CopyProgress(long BytesCopied,long TotalBytes);
public sealed record CopyOutcome(string SourcePath,string DestinationPath,long BytesCopied,TimeSpan Elapsed,bool Verified);

public static class CatalogueVolumeIdentity
{
    public static string From(VolumeSnapshot volume)
    {
        var guid=volume.VolumeGuid.Trim().ToUpperInvariant();
        var serial=volume.FileSystemSerial.Trim().ToUpperInvariant();
        return guid.Length>0 || serial.Length>0 ? $"id:{guid}|{serial}" :
            "mount:"+volume.MountPoint.Trim().ToUpperInvariant();
    }
}

public static class DriveIdentityResolver
{
    private static bool Eq(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
    private static bool Useful(string value)
    {
        var normalized=value.Trim().ToUpperInvariant();
        return normalized.Length>0 && normalized.Any(c=>c!='0') &&
            normalized is not ("UNKNOWN" or "NONE" or "N/A" or "DEFAULT STRING" or "TO BE FILLED BY O.E.M.");
    }
    private static bool Strong(DiskSnapshot d) => Useful(d.Serial) && Useful(d.Model) && d.Capacity > 0;
    private static bool SerialMatch(DiskSnapshot a, DiskSnapshot b) => Useful(a.Serial) && Eq(a.Serial, b.Serial);
    private static bool SignatureMatch(DiskSnapshot a, DiskSnapshot b) => Useful(a.Signature) && Eq(a.Signature, b.Signature);
    private static bool Consistent(DiskSnapshot a, DiskSnapshot b) =>
        Eq(a.Model,b.Model) && a.Capacity == b.Capacity &&
        (!Useful(a.Serial) || !Useful(b.Serial) || Eq(a.Serial,b.Serial)) &&
        (!Useful(a.Signature) || !Useful(b.Signature) || Eq(a.Signature,b.Signature));

    public static IdentityMatch Resolve(DiskSnapshot current, IReadOnlyList<SavedDisk> saved,
        IReadOnlyList<DiskSnapshot> connected)
    {
        var peers = connected.Where(x => !Eq(x.DevicePath,current.DevicePath)).ToArray();
        var candidates = saved.Where(x => SerialMatch(current,x.Evidence) ||
            SignatureMatch(current,x.Evidence)).ToArray();
        var conflictingPeer = peers.Any(x => SerialMatch(current,x) || SignatureMatch(current,x));
        if (conflictingPeer || candidates.Length > 1)
            return new(MatchKind.NeedsConfirmation,null,"Identifiers are shared or conflicting. Choose a catalogue explicitly.",
                candidates.Select(x => x.Id).ToArray());
        if (candidates.Length == 1)
        {
            var candidate = candidates[0];
            if (Strong(current) && Strong(candidate.Evidence) && SerialMatch(current,candidate.Evidence) &&
                Consistent(current,candidate.Evidence))
                return new(MatchKind.Matched,candidate.Id,"Serial, model and capacity agree; no conflicting identity evidence.",[candidate.Id]);
            return new(MatchKind.NeedsConfirmation,null,"Weak or changed evidence requires confirmation.",[candidate.Id]);
        }
        // A changed enclosure/serial could be a known disk: do not silently create a duplicate.
        var similar = saved.Where(x => Eq(x.Evidence.Model,current.Model) &&
            x.Evidence.Capacity == current.Capacity).Select(x => x.Id).ToArray();
        if (!Strong(current) || similar.Length > 0)
            return new(MatchKind.NeedsConfirmation,null,"Identity cannot be established confidently. Register or associate manually.",similar);
        return new(MatchKind.New,null,"New drive with independent model, serial and capacity evidence.",[]);
    }
}
