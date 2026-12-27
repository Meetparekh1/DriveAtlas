using SmartDiskHub.Domain;

namespace SmartDiskHub.Application;

public interface IDriveDiscovery
{
    Task<DiscoveryResult> DiscoverAsync(CancellationToken cancellationToken);
}
public interface IDriveHealthService
{
    Task<DriveHealthReading> ReadAsync(DiskSnapshot disk, CancellationToken cancellationToken);
}
public interface ICatalogueRepository : IAsyncDisposable
{
    Task InitializeAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<SavedDisk>> LoadDisksAsync(CancellationToken cancellationToken);
    Task SaveDiskAsync(SavedDisk disk, CancellationToken cancellationToken);
    Task ReplaceVolumeEntriesAsync(IndexedVolume volume, IAsyncEnumerable<CatalogueEntry> entries,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<IndexedVolume>> LoadIndexedVolumesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<CatalogueResult>> SearchAsync(CatalogueQuery query, CancellationToken cancellationToken);
    Task<CataloguePage> SearchPageAsync(CatalogueQuery query,string? cursor,CancellationToken cancellationToken);
    Task<IReadOnlyList<CatalogueResult>> BrowseAsync(Guid driveId, string volumeKey, string parentPath,
        CancellationToken cancellationToken);
    Task OptimizeStorageAsync(CancellationToken cancellationToken);
    void SetBudgetProfile(SqliteBudgetProfile profile);
    Task<string?> LoadDuplicateHashAsync(string driveId,string volumeKey,string relativePath,int level,long size,long modifiedTicks,CancellationToken cancellationToken);
    Task SaveDuplicateHashAsync(string driveId,string volumeKey,string relativePath,int level,long size,long modifiedTicks,string hash,CancellationToken cancellationToken);
    Task<StorageAnalysisResult> AnalyzeStorageAsync(Guid? driveId,string? volumeKey,bool excludeSystemFiles,CancellationToken cancellationToken);
}
public sealed record CataloguePage(IReadOnlyList<CatalogueResult> Items,string? NextCursor);
public sealed record StorageCategoryBreakdown(string Category,long FileCount,long TotalBytes);
public sealed record StorageFolderStat(string Name,string RelativePath,long TotalBytes,long FileCount);
public sealed record StorageAnalysisResult(long TotalBytes,long TotalFiles,long TotalFolders,
    IReadOnlyList<StorageCategoryBreakdown> Categories,
    IReadOnlyList<StorageFolderStat> TopFolders,
    IReadOnlyList<CatalogueResult> LargestFiles);
public interface IFileCatalogueScanner
{
    Task<CatalogueScanCount> CountAsync(string rootPath, IProgress<CatalogueScanCount>? progress,
        CancellationToken cancellationToken);
    IAsyncEnumerable<CatalogueEntry> ScanAsync(Guid driveId, string volumeKey, string rootPath,
        CancellationToken cancellationToken);
}
public interface ICopyService
{
    Task<CopyOutcome> CopyFileAsync(string sourcePath,string destinationPath,bool replace,bool verify,
        IProgress<CopyProgress>? progress,CancellationToken cancellationToken);
}
public interface ITempFileJournal
{
    Task RecordAsync(string tempPath,CancellationToken cancellationToken=default);
    Task RemoveAsync(string tempPath,CancellationToken cancellationToken=default);
}
public sealed record DriveRow(DiskSnapshot Disk, SavedDisk? Saved, IdentityMatch Match, bool Online);

public sealed class RefreshCatalogue(IDriveDiscovery discovery, ICatalogueRepository repository)
{
    public async Task<IReadOnlyList<DriveRow>> ExecuteAsync(CancellationToken cancellationToken)
    {
        // Failed discovery never mutates saved records or pretends every disk disconnected.
        var result = await discovery.DiscoverAsync(cancellationToken);
        var saved = await repository.LoadDisksAsync(cancellationToken);
        var rows = new List<DriveRow>();
        foreach (var disk in result.Disks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var match = DriveIdentityResolver.Resolve(disk,saved,result.Disks);
            var existing = saved.FirstOrDefault(x => x.Id == match.DiskId);
            if (match.Kind is MatchKind.New or MatchKind.Matched)
            {
                var entry = new SavedDisk(existing?.Id ?? Guid.NewGuid(),existing?.Name ?? disk.Model,disk,result.ObservedAt);
                await repository.SaveDiskAsync(entry,cancellationToken);
                rows.Add(new(disk,entry,match,true));
            }
            else rows.Add(new(disk,null,match,true));
        }
        var onlineIds = rows.Where(x => x.Saved is not null).Select(x => x.Saved!.Id).ToHashSet();
        foreach (var old in saved.Where(x => !onlineIds.Contains(x.Id) && !IsPhoneOrVirtualSavedDisk(x.Evidence)))
            rows.Add(new(old.Evidence,old,new(MatchKind.Matched,old.Id,"Last observed information; currently offline or not yet associated.",[]),false));
        return rows;
    }

    private static bool IsPhoneOrVirtualSavedDisk(DiskSnapshot disk) =>
        disk.Model.Contains("Phone Link",StringComparison.OrdinalIgnoreCase)
        || disk.Model.Contains("CrossDevice",StringComparison.OrdinalIgnoreCase)
        || disk.DevicePath.StartsWith("SWD\\",StringComparison.OrdinalIgnoreCase)
        || disk.DevicePath.StartsWith("WPD\\",StringComparison.OrdinalIgnoreCase);
}
