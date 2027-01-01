using Microsoft.Data.Sqlite;
using SmartDiskHub.Application;
using SmartDiskHub.Domain;
using SmartDiskHub.Infrastructure;
using Xunit;

namespace SmartDiskHub.Tests;
public sealed class IdentityTests
{
    internal static DiskSnapshot Disk(string serial="SERIAL-A",string signature="123",string path="disk0",
        string model="Example SSD",long capacity=1_000_000) => new(path,model,serial,signature,capacity,ConnectionKind.Internal,
            [new("C:\\","volume-guid","AABB","Windows","NTFS",capacity,400_000)]);
    private static SavedDisk Saved(DiskSnapshot d)=>new(Guid.NewGuid(),"My disk",d,DateTimeOffset.UtcNow);
    [Fact] public void RenamedVolumeAndChangedLetterKeepDiskIdentity()
    {
        var old=Saved(Disk());
        var current=old.Evidence with { DevicePath="disk3",Volumes=[old.Evidence.Volumes[0] with {MountPoint="F:\\",Label="New name"}] };
        var match=DriveIdentityResolver.Resolve(current,[old],[current]);
        Assert.Equal(MatchKind.Matched,match.Kind); Assert.Equal(old.Id,match.DiskId);
    }
    [Fact] public void SameLabelDifferentSerialDoesNotAutoAssociate()
    {
        var old=Saved(Disk());
        var current=Disk(serial:"SERIAL-B",signature:"456");
        Assert.Equal(MatchKind.NeedsConfirmation,DriveIdentityResolver.Resolve(current,[old],[current]).Kind);
    }
    [Fact] public void ContradictorySignatureRequiresConfirmation()
    {
        var old=Saved(Disk()); var current=Disk(signature:"different");
        Assert.Equal(MatchKind.NeedsConfirmation,DriveIdentityResolver.Resolve(current,[old],[current]).Kind);
    }
    [Fact] public void HiddenSerialNeedsConfirmation()
    {
        var current=Disk(serial:"");
        Assert.Equal(MatchKind.NeedsConfirmation,DriveIdentityResolver.Resolve(current,[],[current]).Kind);
    }
    [Theory]
    [InlineData("unknown")]
    [InlineData("None")]
    [InlineData("000000000000000")]
    [InlineData("N/A")]
    [InlineData("Default string")]
    [InlineData("To be filled by O.E.M.")]
    public void PlaceholderSerialIsNotStrongIdentity(string serial)
    {
        var current=Disk(serial:serial);
        Assert.Equal(MatchKind.NeedsConfirmation,DriveIdentityResolver.Resolve(current,[],[current]).Kind);
    }
    [Fact] public void DuplicateLiveIdentifiersNeverAutoMerge()
    {
        var a=Disk(); var b=Disk(path:"disk1");
        Assert.Equal(MatchKind.NeedsConfirmation,DriveIdentityResolver.Resolve(a,[Saved(a)],[a,b]).Kind);
    }
    [Fact] public void MultipleSavedCandidatesRequireConfirmation()
    {
        var d=Disk();
        Assert.Equal(MatchKind.NeedsConfirmation,DriveIdentityResolver.Resolve(d,[Saved(d),Saved(d)],[d]).Kind);
    }
    [Fact] public void FirstStrongUnrelatedDiskIsNew()
    {
        var d=Disk();
        Assert.Equal(MatchKind.New,DriveIdentityResolver.Resolve(d,[],[d]).Kind);
    }
    [Fact] public void CapacityMismatchNeverAutoAssociates()
    {
        var old=Saved(Disk()); var current=Disk(capacity:2_000_000);
        Assert.Equal(MatchKind.NeedsConfirmation,DriveIdentityResolver.Resolve(current,[old],[current]).Kind);
    }
}

public sealed class DatabaseTests : IAsyncLifetime
{
    private readonly string _folder=Path.Combine(Path.GetTempPath(),"SmartDiskHub-tests",Guid.NewGuid().ToString("N"));
    private string DbPath=>Path.Combine(_folder,"catalogue.db");
    private CatalogueRepository? _repository;
    public async Task InitializeAsync() { _repository=new(DbPath); await _repository.InitializeAsync(default); }
    public async Task DisposeAsync()
    {
        if(_repository is not null) await _repository.DisposeAsync();
        if(Directory.Exists(_folder)) Directory.Delete(_folder,true);
    }
    private static SavedDisk Saved()=>new(Guid.NewGuid(),"Hi",IdentityTests.Disk(),DateTimeOffset.UtcNow);
    [Fact] public async Task ProtectionPolicyLimitsReadersAndResumesAfterCooling()
    {
        var budget=new ScanBudget();
        Assert.Equal(0,budget.RateMiB);
        budget.Observe(true,40,60);
        Assert.Equal(48,budget.RateMiB);
        budget.Observe(false,56,60);
        Assert.Equal(16,budget.RateMiB);
        budget.Observe(false,60,60);
        using var cancellation=new CancellationTokenSource();
        var wait=budget.WaitAsync(1,cancellation.Token).AsTask();
        Assert.False(wait.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>wait);
        budget.Observe(false,null,60);
        Assert.True(budget.Paused);
        budget.Observe(false,57,60);
        Assert.True(budget.Paused);
        budget.Observe(false,54,60);
        await budget.WaitAsync(1,default).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0,budget.RateMiB);
        var performance=new ScanBudget(DriveProfile.Performance);
        performance.Observe(true,40,60);
        Assert.Equal(0,performance.RateMiB);
        Assert.Equal(6,performance.Readers(4));
        Assert.Equal(1,performance.Readers(1));
        Assert.Equal(2,new ScanBudget(DriveProfile.Eco).Readers(4));
        Assert.Equal(1,new ScanBudget(DriveProfile.Preservation).Readers(4));
        var limited=new ScanBudget(DriveProfile.Balanced,5);
        await limited.WaitAsync(1048576,default);
        var delay=limited.WaitAsync(1048576,default).AsTask();
        Assert.False(delay.IsCompleted);
        await delay.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact] public async Task CleanupAndJournalOnlyInvalidateAffectedSamples()
    {
        var disk=Saved();
        await _repository!.SaveDiskAsync(disk,default);
        var id=disk.Id.ToString();
        var volume=new IndexedVolume(disk.Id,"v","test",_folder,DateTimeOffset.UtcNow,0);
        var stamp=DateTimeOffset.UtcNow;
        CatalogueEntry FileEntry(string name)=>new(disk.Id,"v","dir/"+name,"dir",name,"",CatalogueItemKind.File,10,stamp);
        async IAsyncEnumerable<CatalogueEntry> Entries()
        {
            await Task.Yield();
            yield return new(disk.Id,"v","dir","","dir","",CatalogueItemKind.Folder,0,stamp);
            yield return FileEntry("keep");
            yield return FileEntry("changed");
            yield return FileEntry("gone");
        }
        var initial=new UsnCheckpoint(23,1);
        await _repository.ReplaceVolumeEntriesAsync(volume,Entries(),initial,default);
        foreach(var name in new[]{"keep","changed","gone","missing"})
            await _repository.SaveDuplicateHashAsync(id,"v","dir/"+name,3,10,stamp.UtcTicks,"sample",default);
        await _repository.SaveDuplicateHashAsync(id,"v","dir/keep",0,10,stamp.UtcTicks,"old",default);
        Task<string?> Read(string name,int level=3)=>_repository.LoadDuplicateHashAsync(id,"v","dir/"+name,level,10,stamp.UtcTicks,default);
        await _repository.TrimSamplesAsync(default);
        Assert.Null(await Read("missing"));
        Assert.Null(await Read("keep",0));
        Assert.Equal("sample",await Read("changed"));
        Assert.Equal("sample",await Read("gone"));
        Assert.True(await _repository.ApplyUsnChangesAsync(volume,initial,new(new(23,2),[FileEntry("changed")],["dir/gone"]),default));
        Assert.Null(await Read("gone"));
        Assert.Null(await Read("changed"));
        Assert.Equal("sample",await Read("keep"));
        var usage=await _repository.StorageUsageAsync(default);
        Assert.True(usage.Total>0 && usage.Free<=usage.Total);
    }

    [Fact] public async Task CataloguePersistsAcrossRestart()
    {
        var record=Saved(); await _repository!.SaveDiskAsync(record,default);
        await _repository.DisposeAsync(); _repository=new(DbPath);
        await _repository.InitializeAsync(default);
        var restored=Assert.Single(await _repository.LoadDisksAsync(default));
        Assert.Equal(record.Id,restored.Id); Assert.Equal("Hi",restored.Name);
        Assert.Equal(record.Evidence.Serial,restored.Evidence.Serial);
        Assert.Equal(record.Evidence.Volumes[0],restored.Evidence.Volumes[0]);
    }
    [Fact] public async Task ReformatRetainsPriorVolumeIncarnation()
    {
        var record=Saved(); await _repository!.SaveDiskAsync(record,default);
        var newer=record with {Evidence=record.Evidence with {Volumes=[record.Evidence.Volumes[0] with {FileSystemSerial="NEW-SERIAL"}]}};
        await _repository.SaveDiskAsync(newer,default);
        using var connection=new SqliteConnection($"Data Source={DbPath};Pooling=False"); connection.Open();
        using var command=connection.CreateCommand(); command.CommandText="SELECT COUNT(*) FROM volumes;";
        Assert.Equal(2L,command.ExecuteScalar());
    }
    [Fact] public async Task RefreshUpdatesMountWithoutDuplicatingVolume()
    {
        var record=Saved(); await _repository!.SaveDiskAsync(record,default);
        await _repository.SaveDiskAsync(record with {Evidence=record.Evidence with {
            Volumes=[record.Evidence.Volumes[0] with {MountPoint="Z:\\"}]}},default);
        using var connection=new SqliteConnection($"Data Source={DbPath};Pooling=False"); connection.Open();
        using var command=connection.CreateCommand(); command.CommandText="SELECT COUNT(*) FROM volumes;";
        Assert.Equal(1L,command.ExecuteScalar());
    }
    [Fact] public async Task NewerSchemaRefusedWithoutDowngrade()
    {
        await _repository!.DisposeAsync(); _repository=null;
        using(var connection=new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        { connection.Open(); using var command=connection.CreateCommand(); command.CommandText="PRAGMA user_version=99;"; command.ExecuteNonQuery(); }
        _repository=new(DbPath);
        await Assert.ThrowsAsync<DatabaseVersionTooNewException>(()=>_repository.InitializeAsync(default));
        using var check=new SqliteConnection($"Data Source={DbPath};Pooling=False"); check.Open();
        using var query=check.CreateCommand(); query.CommandText="PRAGMA user_version;";
        Assert.Equal(99L,query.ExecuteScalar());
    }
    [Fact] public async Task SchemaUpgradeCreatesCompactBackupFirst()
    {
        var record=Saved(); await _repository!.SaveDiskAsync(record,default);
        await _repository.DisposeAsync(); _repository=null;
        using(var connection=new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            connection.Open();
            using var command=connection.CreateCommand();
            command.CommandText="DROP TABLE IF EXISTS schema_version; PRAGMA user_version=3;";
            command.ExecuteNonQuery();
        }
        _repository=new(DbPath); await _repository.InitializeAsync(default);
        var backup=Assert.Single(Directory.GetFiles(Path.Combine(_folder,"backups"),"pre-migration-3-*.db"));
        using var restored=new SqliteConnection($"Data Source={backup};Mode=ReadOnly;Pooling=False"); restored.Open();
        using var query=restored.CreateCommand(); query.CommandText="SELECT COUNT(*) FROM drives;";
        Assert.Equal(1L,query.ExecuteScalar());
    }
    [Fact] public async Task CancelledSaveDoesNotPersist()
    {
        using var cancelled=new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>_repository!.SaveDiskAsync(Saved(),cancelled.Token));
        Assert.Empty(await _repository!.LoadDisksAsync(default));
    }
    [Fact] public async Task BoundedWriterPreservesConcurrentSaves()
    {
        var records=Enumerable.Range(0,20).Select(_=>Saved()).ToArray();
        await Task.WhenAll(records.Select(r=>_repository!.SaveDiskAsync(r,default)));
        Assert.Equal(20,(await _repository!.LoadDisksAsync(default)).Count);
    }
    [Fact] public async Task FailedDiscoveryLeavesCatalogueIntact()
    {
        var record=Saved(); await _repository!.SaveDiskAsync(record,default);
        var refresh=new RefreshCatalogue(new FailedDiscovery(),_repository);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>refresh.ExecuteAsync(default));
        Assert.Equal(record.Id,Assert.Single(await _repository.LoadDisksAsync(default)).Id);
    }
    [Fact] public async Task EmptySuccessfulDiscoveryShowsSavedDriveOffline()
    {
        await _repository!.SaveDiskAsync(Saved(),default);
        var rows=await new RefreshCatalogue(new StaticDiscovery([]),_repository).ExecuteAsync(default);
        Assert.False(Assert.Single(rows).Online);
    }
    [Fact] public async Task AmbiguousDriveDoesNotAlterSavedEvidence()
    {
        var record=Saved(); await _repository!.SaveDiskAsync(record,default);
        var changed=record.Evidence with {Signature="conflict"};
        var rows=await new RefreshCatalogue(new StaticDiscovery([changed]),_repository).ExecuteAsync(default);
        Assert.Contains(rows,r=>r.Online && r.Match.Kind==MatchKind.NeedsConfirmation);
        Assert.Equal(record.Evidence.Signature,Assert.Single(await _repository.LoadDisksAsync(default)).Evidence.Signature);
    }
    [Fact] public async Task DriveIsReusedAcrossSuccessfulRefreshes()
    {
        var refresh=new RefreshCatalogue(new StaticDiscovery([IdentityTests.Disk()]),_repository!);
        var first=Assert.Single(await refresh.ExecuteAsync(default));
        var second=Assert.Single(await refresh.ExecuteAsync(default));
        Assert.Equal(first.Saved!.Id,second.Saved!.Id);
        Assert.Single(await _repository!.LoadDisksAsync(default));
    }
    [Fact] public async Task OfflineFolderAndFileCatalogueSurvivesRestartAndIsSearchable()
    {
        var disk=Saved(); await _repository!.SaveDiskAsync(disk,default);
        var volume=disk.Evidence.Volumes[0]; var key=CatalogueVolumeIdentity.From(volume);
        var indexed=new IndexedVolume(disk.Id,key,volume.Label,volume.MountPoint,DateTimeOffset.UtcNow,0);
        await _repository.ReplaceVolumeEntriesAsync(indexed,Entries(disk.Id,key),default);
        await _repository.DisposeAsync(); _repository=new(DbPath); await _repository.InitializeAsync(default);

        var result=Assert.Single(await _repository.SearchAsync(new("report"),default));
        Assert.Equal("Hi",result.DriveName); Assert.Equal("Documents/report.txt",result.Entry.RelativePath);
        var root=await _repository.BrowseAsync(disk.Id,key,string.Empty,default);
        Assert.Equal("Documents",Assert.Single(root).Entry.Name);
        var saved=Assert.Single(await _repository.LoadIndexedVolumesAsync(default));
        Assert.Equal(2,saved.EntryCount);
        using var connection=new SqliteConnection($"Data Source={DbPath};Pooling=False"); connection.Open();
        using var compact=connection.CreateCommand();
        compact.CommandText="SELECT (SELECT COUNT(*) FROM catalogue_nodes),(SELECT COUNT(*) FROM catalogue_entries),user_version FROM pragma_user_version;";
        using var reader=compact.ExecuteReader(); Assert.True(reader.Read());
        Assert.Equal(2,reader.GetInt64(0)); Assert.Equal(0,reader.GetInt64(1)); Assert.Equal(11,reader.GetInt64(2));
    }
    [Fact] public async Task FailedReplacementKeepsPreviousOfflineCatalogue()
    {
        var disk=Saved(); await _repository!.SaveDiskAsync(disk,default);
        var volume=disk.Evidence.Volumes[0]; var key=CatalogueVolumeIdentity.From(volume);
        var indexed=new IndexedVolume(disk.Id,key,volume.Label,volume.MountPoint,DateTimeOffset.UtcNow,0);
        await _repository.ReplaceVolumeEntriesAsync(indexed,Entries(disk.Id,key),default);
        await Assert.ThrowsAsync<IOException>(()=>_repository.ReplaceVolumeEntriesAsync(indexed,FailedEntries(disk.Id,key),default));
        Assert.Single(await _repository.SearchAsync(new("report"),default));
        Assert.Equal(2,Assert.Single(await _repository.LoadIndexedVolumesAsync(default)).EntryCount);
        using var connection=new SqliteConnection($"Data Source={DbPath};Pooling=False"); connection.Open();
        using var query=connection.CreateCommand();
        query.CommandText="SELECT COUNT(*) FROM catalogue_nodes WHERE generation<>(SELECT active_generation FROM catalogue_roots LIMIT 1);";
        Assert.True(Convert.ToInt64(query.ExecuteScalar())>=1000);
    }
    [Fact] public async Task ScannerCountsFilesAndFoldersBeforeIndexing()
    {
        var root=Path.Combine(_folder,"scan-fixture");
        Directory.CreateDirectory(Path.Combine(root,"Photos"));
        await File.WriteAllTextAsync(Path.Combine(root,"notes.txt"),"notes");
        await File.WriteAllTextAsync(Path.Combine(root,"Photos","image.jpg"),"fixture");
        var scanner=new FileCatalogueScanner();
        var count=await scanner.CountAsync(root,null,default);
        Assert.Equal(2,count.Files); Assert.Equal(1,count.Folders);
        var entries=new List<CatalogueEntry>();
        await foreach(var entry in scanner.ScanAsync(Guid.NewGuid(),"fixture",root,default)) entries.Add(entry);
        Assert.Equal(count.Items,entries.Count);
    }
    [Fact] public async Task PausedScanResumeDropsDeletedFilesAndUpdatesExistingFiles()
    {
        var disk=Saved(); await _repository!.SaveDiskAsync(disk,default);
        var volume=disk.Evidence.Volumes[0]; var key=CatalogueVolumeIdentity.From(volume);
        var indexed=new IndexedVolume(disk.Id,key,volume.Label,volume.MountPoint,DateTimeOffset.UtcNow,0);
        await _repository.ReplaceVolumeEntriesAsync(indexed,Entries(disk.Id,key),default);
        using var pause=new CancellationTokenSource();
        async IAsyncEnumerable<CatalogueEntry> Interrupted()
        {
            await Task.Yield();
            yield return new(disk.Id,key,"Partial","","Partial","",CatalogueItemKind.Folder,0,DateTimeOffset.UtcNow);
            for(var i=0;i<10_005;i++)
                yield return new(disk.Id,key,$"Partial/file-{i}.txt","Partial",$"file-{i}.txt",".txt",
                    CatalogueItemKind.File,i,DateTimeOffset.UtcNow);
            pause.Cancel();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>_repository.ReplaceVolumeEntriesAsync(indexed,Interrupted(),pause.Token));
        Assert.Single(await _repository.SearchAsync(new("report"),default));
        Assert.Equal(10_000,Assert.Single(await _repository.LoadIndexedVolumesAsync(default)).PendingCount);

        async IAsyncEnumerable<CatalogueEntry> Resumed()
        {
            await Task.Yield();
            yield return new(disk.Id,key,"Partial","","Partial","",CatalogueItemKind.Folder,0,DateTimeOffset.UtcNow);
            yield return new(disk.Id,key,"Partial/file-1.txt","Partial","file-1.txt",".txt",CatalogueItemKind.File,42,DateTimeOffset.UtcNow);
        }
        await _repository.ReplaceVolumeEntriesAsync(indexed,Resumed(),default);
        var file=Assert.Single(await _repository.BrowseAsync(disk.Id,key,"Partial",default));
        Assert.Equal("file-1.txt",file.Entry.Name);
        Assert.Equal(42,file.Entry.Size);
        var coverage=Assert.Single(await _repository.LoadIndexedVolumesAsync(default));
        Assert.Equal(2,coverage.EntryCount); Assert.Equal(0,coverage.PendingCount);
        Assert.Empty(await _repository.SearchAsync(new("report"),default));
    }
    private sealed class ScanObserver(Action<DuplicateScanProgress> receive):IProgress<DuplicateScanProgress>
    {
        public void Report(DuplicateScanProgress update)=>receive(update);
    }

    [Fact] public async Task ProgressiveModesAndFreshSelectedVerification()
    {
        var drive=Saved();
        await _repository!.SaveDiskAsync(drive,default);
        var mount=Directory.CreateDirectory(Path.Combine(_folder,"samples")).FullName;
        var id=drive.Id.ToString();
        var mounts=new Dictionary<(string,string),string> { [(id,"samples")]=mount };
        var data=new byte[4*1024*1024];
        foreach(var name in new[]{"a","b","c","d","e"})
        {
            Array.Clear(data);
            if(name=="c")data[100_000]=1; // outside every sample
            if(name=="d")data[^1]=1;
            if(name=="e")data[0]=1;
            await File.WriteAllBytesAsync(Path.Combine(mount,name),data);
        }
        await _repository.ReplaceVolumeEntriesAsync(new(drive.Id,"samples","samples",mount,DateTimeOffset.UtcNow,0),
            new FileCatalogueScanner().ScanAsync(drive.Id,"samples",mount,default),default);
        var service=new DuplicateDetectionService(_repository,DbPath);
        async Task<DuplicateGroup> Scan(DuplicateMode mode)=>Assert.Single(await service.ScanAsync(mounts,null,default,
            new(Mode:mode,Workers:new Dictionary<string,int>{{id,4}})));
        // Instant mode never emits unverified same-size files lacking cached fingerprints.
        Assert.Empty(await service.ScanAsync(mounts,null,default,new(Mode:DuplicateMode.Instant,Workers:new Dictionary<string,int>{{id,4}})));
        using var pause=new CancellationTokenSource();
        var observer=new ScanObserver(p=>
        {
            if(p.Completed>0&&p.Completed==p.Total)pause.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>service.ScanAsync(mounts,observer,pause.Token,new()));
        // A paused Quick/Balanced pass (first 4 KB + last 4 KB) eliminates both d (last byte) and e (first byte), leaving 3.
        Assert.Equal(3,(await Scan(DuplicateMode.Instant)).Files.Count);
        await service.ScanAsync(mounts,null,default,new(WarmIndex:true));
        Directory.Move(mount,mount+"-offline");
        Assert.Equal(3,(await Scan(DuplicateMode.Instant)).Files.Count);
        var unavailable=new ScanBudget();
        var offline=new DuplicateDetectionService(_repository,DbPath,unavailable);
        long skipped=0;
        Assert.Empty(await offline.ScanAsync(mounts,new ScanObserver(p=>skipped=p.Skipped),default,new()));
        Assert.Equal(5,skipped);
        Assert.Equal(0,unavailable.ReadBytes);
        Directory.Move(mount+"-offline",mount);
        var streamed=new List<DuplicateGroup>();
        var quick=await service.ScanAsync(mounts,new ScanObserver(p=>
        {
            if(p.Results!=null)streamed.AddRange(p.Results);
        }),default,new());
        Assert.Equal(Assert.Single(quick),Assert.Single(streamed));
        Assert.Equal(3,quick[0].Files.Count);
        var counters=new ScanBudget();
        var repeat=new DuplicateDetectionService(_repository,DbPath,counters);
        Assert.Single(await repeat.ScanAsync(mounts,null,default,new()));
        Assert.True(counters.Hits>0);
        Assert.Equal(0,counters.ReadBytes);
        var fast=await Scan(DuplicateMode.Fast);
        Assert.False(fast.Verified);
        Assert.Equal(3,fast.Files.Count);
        var full=await Scan(DuplicateMode.Full);
        Assert.True(full.Verified);
        Assert.Equal(2,full.Files.Count);
        var path=Path.Combine(mount,"b");
        var stamp=File.GetLastWriteTimeUtc(path);
        await File.WriteAllBytesAsync(path,data);
        File.SetLastWriteTimeUtc(path,stamp);
        Assert.Empty(await service.VerifyGroupsAsync([full],null,default));
    }

    [Fact] public async Task DuplicateComparisonRequiresDifferentSelectedDrivesAndSkipsEmptyFiles()
    {
        var service=new DuplicateDetectionService(_repository!,DbPath);
        var mounts=new Dictionary<(string,string),string>();
        foreach(var key in new[] { "a","b" })
        {
            var drive=Saved() with { Id=Guid.NewGuid() };
            await _repository!.SaveDiskAsync(drive,default);
            var mount=Directory.CreateDirectory(Path.Combine(_folder,key)).FullName;
            foreach(var name in new[] { "match-1","match-2" }) await File.WriteAllTextAsync(Path.Combine(mount,name),"shared content");
            await File.WriteAllBytesAsync(Path.Combine(mount,"empty"),[]);
            mounts.Add((drive.Id.ToString(),key),mount);
            var volume=new IndexedVolume(drive.Id,key,key,mount,DateTimeOffset.UtcNow,0);
            await _repository.ReplaceVolumeEntriesAsync(volume,new FileCatalogueScanner().ScanAsync(drive.Id,key,mount,default),default);
        }
        var crossDrive=new DuplicateScanOptions(CrossDriveOnly:true);
        var group=Assert.Single(await service.VerifyCandidatesAsync(mounts,null,default,crossDrive));
        Assert.Equal(4,group.Files.Count);
        Assert.Equal(2,group.Files.Select(file=>file.DriveId).Distinct().Count());
        Assert.All(group.Files,file=>Assert.NotNull(file.Sha256));
        Assert.Empty(await service.VerifyCandidatesAsync(mounts.Take(1).ToDictionary(),null,default,crossDrive));
    }
    [Fact] public async Task SearchMatchesAccentedNamesAndDoesNotExpandShortFolderTerms()
    {
        var disk=Saved(); await _repository!.SaveDiskAsync(disk,default);
        var volume=disk.Evidence.Volumes[0]; var key=CatalogueVolumeIdentity.From(volume);
        var indexed=new IndexedVolume(disk.Id,key,volume.Label,volume.MountPoint,DateTimeOffset.UtcNow,0);
        async IAsyncEnumerable<CatalogueEntry> EntriesWithAccents()
        {
            await Task.Yield();
            yield return new(disk.Id,key,"Ärger","","Ärger","",CatalogueItemKind.Folder,0,DateTimeOffset.UtcNow);
            yield return new(disk.Id,key,"Ärger/note.txt","Ärger","note.txt",".txt",CatalogueItemKind.File,1,DateTimeOffset.UtcNow);
        }
        await _repository.ReplaceVolumeEntriesAsync(indexed,EntriesWithAccents(),default);
        Assert.Equal("Ärger",Assert.Single(await _repository.SearchAsync(new("är"),default)).Entry.Name);
        Assert.Equal("Ärger",Assert.Single(await _repository.SearchAsync(new("ärg"),default)).Entry.Name);
        Assert.Equal(2,(await _repository.SearchAsync(new("ärg",MatchInFolderNames:true),default)).Count);
        Assert.Equal("note.txt",Assert.Single(await _repository.SearchAsync(new(@"ÄRGER\note"),default)).Entry.Name);
        Assert.Equal("note.txt",Assert.Single(await _repository.SearchAsync(new("ärger/note"),default)).Entry.Name);
    }

    [Fact] public async Task RestorePreservesTheLiveCatalogueWhenTheBackupHasAnUnsupportedSchemaObject()
    {
        var disk=Saved();
        await _repository!.SaveDiskAsync(disk,default);
        var backup=Path.Combine(_folder,"fixture-backup.db");
        await _repository.BackupAsync(backup,default);
        using(var connection=new SqliteConnection(new SqliteConnectionStringBuilder
              {DataSource=backup,Pooling=false}.ToString()))
        {
            connection.Open();
            using var command=connection.CreateCommand();
            command.CommandText="CREATE VIEW report_names AS SELECT name FROM drives;";
            command.ExecuteNonQuery();
        }
        await Assert.ThrowsAsync<InvalidDataException>(()=>_repository.RestoreAsync(backup,default));
        Assert.Equal(disk.Id,Assert.Single(await _repository.LoadDisksAsync(default)).Id);
        Assert.False(Directory.Exists(Path.Combine(_folder,"backups")));
    }
    private static async IAsyncEnumerable<CatalogueEntry> Entries(Guid driveId,string key)
    {
        await Task.Yield();
        yield return new(driveId,key,"Documents","","Documents","",CatalogueItemKind.Folder,0,DateTimeOffset.UtcNow);
        yield return new(driveId,key,"Documents/report.txt","Documents","report.txt",".txt",CatalogueItemKind.File,42,DateTimeOffset.UtcNow);
    }
    private static async IAsyncEnumerable<CatalogueEntry> FailedEntries(Guid driveId,string key)
    {
        await Task.Yield();
        yield return new(driveId,key,"Partial","","Partial","",CatalogueItemKind.Folder,0,DateTimeOffset.UtcNow);
        for(var index=0;index<10_100;index++)
            yield return new(driveId,key,$"Partial/file-{index}.txt","Partial",$"file-{index}.txt",".txt",
                CatalogueItemKind.File,index,DateTimeOffset.UtcNow);
        throw new IOException("Fixture scan failed.");
    }
    private sealed class FailedDiscovery:IDriveDiscovery
    { public Task<DiscoveryResult> DiscoverAsync(CancellationToken token)=>throw new UnauthorizedAccessException("Fixture"); }
    private sealed class StaticDiscovery(IReadOnlyList<DiskSnapshot> disks):IDriveDiscovery
    { public Task<DiscoveryResult> DiscoverAsync(CancellationToken token)=>Task.FromResult(new DiscoveryResult(disks,DateTimeOffset.UtcNow)); }
}
