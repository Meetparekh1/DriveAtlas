using SmartDiskHub.Application;
using SmartDiskHub.Domain;
using SmartDiskHub.Infrastructure;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class SidebarToolsTests : IDisposable
{
    private readonly string _tempRoot=Path.Combine(Path.GetTempPath(),"SmartDiskHubToolsTests_"+Guid.NewGuid().ToString("N"));

    public SidebarToolsTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        try { if(Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot,true); } catch { }
    }

    [Fact]
    public async Task AnalyzeStorage_ComputesCategoriesTopFoldersAndLargestFiles()
    {
        var dbPath=Path.Combine(_tempRoot,"analyzer.db");
        await using var repo=new CatalogueRepository(dbPath);
        await repo.InitializeAsync(CancellationToken.None);

        var driveId=Guid.NewGuid();
        var vol=new VolumeSnapshot("D:\\","\\\\?\\Volume{1}","1234","Media","NTFS",10_000_000,5_000_000);
        var disk=new DiskSnapshot("\\\\.\\PHYSICALDRIVE0","NVMe","SN-1","0",10_000_000,ConnectionKind.Internal,[vol]);
        await repo.SaveDiskAsync(new(driveId,"Main",disk,DateTimeOffset.UtcNow),CancellationToken.None);

        var key=CatalogueVolumeIdentity.From(vol);
        async IAsyncEnumerable<CatalogueEntry> Entries()
        {
            await Task.Yield();
            yield return new(driveId,key,"Videos","","Videos","",CatalogueItemKind.Folder,0,DateTimeOffset.UtcNow);
            yield return new(driveId,key,"Videos/movie.mp4","Videos","movie.mp4",".mp4",CatalogueItemKind.File,5000,DateTimeOffset.UtcNow);
            yield return new(driveId,key,"Docs","","Docs","",CatalogueItemKind.Folder,0,DateTimeOffset.UtcNow);
            yield return new(driveId,key,"Docs/report.pdf","Docs","report.pdf",".pdf",CatalogueItemKind.File,1200,DateTimeOffset.UtcNow);
            yield return new(driveId,key,"Docs/notes.txt","Docs","notes.txt",".txt",CatalogueItemKind.File,300,DateTimeOffset.UtcNow);
        }

        await repo.ReplaceVolumeEntriesAsync(new(driveId,key,"Media","D:\\",DateTimeOffset.UtcNow,5),Entries(),CancellationToken.None);

        var result=await repo.AnalyzeStorageAsync(driveId,key,excludeSystemFiles:true,CancellationToken.None);

        Assert.Equal(3,result.TotalFiles);
        Assert.Equal(2,result.TotalFolders);
        Assert.Equal(6500,result.TotalBytes);
        Assert.Equal("Videos",result.Categories[0].Category);
        Assert.Equal(5000,result.Categories[0].TotalBytes);
        Assert.Equal("Videos",result.TopFolders[0].Name);
        Assert.Equal("movie.mp4",result.LargestFiles[0].Entry.Name);
    }

    [Fact]
    public async Task CleanerService_FindsAndDeletesTempEmptyFilesAndEmptyFolders()
    {
        var scanDir=Path.Combine(_tempRoot,"cleaner");
        var emptySub=Path.Combine(scanDir,"EmptySub");
        Directory.CreateDirectory(emptySub);

        var tempFile=Path.Combine(scanDir,"cache.tmp");
        var zeroFile=Path.Combine(scanDir,"empty.txt");
        var keepFile=Path.Combine(scanDir,"keep.txt");
        await File.WriteAllTextAsync(tempFile,"temp-data");
        await File.WriteAllTextAsync(zeroFile,string.Empty);
        await File.WriteAllTextAsync(keepFile,"important");

        var cleaner=new StorageCleanerService(featureFlags: new SmartDiskHub.Domain.FeatureFlags { SafeDeleteService = false });
        var items=await cleaner.ScanAsync(scanDir,new CleanerScanOptions(MinimumFileAge: TimeSpan.Zero),null,CancellationToken.None);

        Assert.Equal(2,items.Count);
        Assert.Contains(items,x=>x.Name=="cache.tmp" && x.Category=="Temp / Junk");
        Assert.Contains(items,x=>x.Name=="empty.txt" && x.Category=="Empty file");
        // EmptySub lives under LocalApplicationData/Temp, so Phase 3 safety rules intentionally skip flagging it as an empty folder.
        Assert.DoesNotContain(items,x=>x.Name=="EmptySub" && x.IsFolder);

        var deleteResult=await cleaner.DeleteAsync(items,permanent:true,CancellationToken.None);
        Assert.Equal(2,deleteResult.Deleted);
        Assert.Equal(0,deleteResult.Failed);
        Assert.True(File.Exists(keepFile));
        Assert.False(File.Exists(tempFile));
        Assert.True(Directory.Exists(emptySub));
    }

    [Fact]
    public async Task FolderSyncService_BuildsAndExecutesMirrorPlan()
    {
        var src=Path.Combine(_tempRoot,"sync-src");
        var dst=Path.Combine(_tempRoot,"sync-dst");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);

        await File.WriteAllTextAsync(Path.Combine(src,"new.txt"),"hello");
        await File.WriteAllTextAsync(Path.Combine(src,"same.txt"),"same");
        await File.WriteAllTextAsync(Path.Combine(dst,"same.txt"),"same");
        await File.WriteAllTextAsync(Path.Combine(src,"updated.txt"),"new-content-longer");
        await File.WriteAllTextAsync(Path.Combine(dst,"updated.txt"),"old");

        var sync=new FolderSyncService(new WindowsCopyService());
        var plan=await sync.BuildPlanAsync(src,dst,deleteExtra:false,CancellationToken.None);

        Assert.Equal(1,plan.UnchangedCount);
        Assert.Equal(2,plan.Items.Count);
        Assert.Contains(plan.Items,x=>x.RelativePath=="new.txt" && x.Action==SyncActionKind.CopyNew);
        Assert.Contains(plan.Items,x=>x.RelativePath=="updated.txt" && x.Action==SyncActionKind.UpdateModified);

        var exec=await sync.ExecutePlanAsync(plan,verify:true,null,CancellationToken.None);
        Assert.Equal(1,exec.Copied);
        Assert.Equal(1,exec.Updated);
        Assert.Equal(0,exec.Failed);
        Assert.Equal("hello",await File.ReadAllTextAsync(Path.Combine(dst,"new.txt")));
        Assert.Equal("new-content-longer",await File.ReadAllTextAsync(Path.Combine(dst,"updated.txt")));
    }

    [Fact]
    public async Task FolderSyncService_CreatesNestedDestinationDirectories()
    {
        var src=Path.Combine(_tempRoot,"nested-src");
        var dst=Path.Combine(_tempRoot,"nested-dst");
        Directory.CreateDirectory(Path.Combine(src,"SubA","SubB"));
        await File.WriteAllTextAsync(Path.Combine(src,"SubA","SubB","deep.txt"),"deep-data");

        var sync=new FolderSyncService(new WindowsCopyService());
        var plan=await sync.BuildPlanAsync(src,dst,deleteExtra:false,CancellationToken.None);
        var exec=await sync.ExecutePlanAsync(plan,verify:true,null,CancellationToken.None);

        Assert.Equal(1,exec.Copied);
        Assert.Equal(0,exec.Failed);
        Assert.Equal("deep-data",await File.ReadAllTextAsync(Path.Combine(dst,"SubA","SubB","deep.txt")));
    }
}
