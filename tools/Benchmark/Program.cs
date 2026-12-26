using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using SmartDiskHub.Domain;
using SmartDiskHub.Application;
using SmartDiskHub.Infrastructure;

if(args.Length!=1) throw new ArgumentException("Pass a new output directory for the generated benchmark data.");
var root=Path.GetFullPath(args[0]);
if(Directory.Exists(root) || File.Exists(root)) throw new IOException("Choose a new benchmark output directory.");
Directory.CreateDirectory(root);
var fixture=Path.Combine(root,"files");
Directory.CreateDirectory(fixture);
const int folders=100, filesPerFolder=100, fileSize=1024, copySize=64*1024*1024;
var timings=new Dictionary<string,double>();
var token=CancellationToken.None;
var random=new Random(5802);
var template=new byte[fileSize];
for(var folder=0;folder<folders;folder++)
{
    var path=Directory.CreateDirectory(Path.Combine(fixture,$"folder-{folder:D3}")).FullName;
    for(var index=0;index<filesPerFolder;index++)
    {
        random.NextBytes(template);
        if(index<2) Array.Clear(template);
        await File.WriteAllBytesAsync(Path.Combine(path,$"item-{index:D3}.bin"),template);
    }
}
var db=Path.Combine(root,"catalogue.db");
await using var repository=new CatalogueRepository(db);
await repository.InitializeAsync(token);
var driveId=Guid.NewGuid();
const string volumeKey="generated-fixture";
var volume=new IndexedVolume(driveId,volumeKey,"Benchmark",fixture,DateTimeOffset.UtcNow,0);
await repository.SaveDiskAsync(new(driveId,"Benchmark",new("fixture","Generated catalogue","fixture","",0,
    ConnectionKind.Unknown,[]),DateTimeOffset.UtcNow),token);
var scanner=new FileCatalogueScanner();
var count=await MeasureAsync("metadataCount",()=>scanner.CountAsync(fixture,null,token));
await MeasureAsync("fullIndex",async () =>
{
    await repository.ReplaceVolumeEntriesAsync(volume,scanner.ScanAsync(driveId,volumeKey,fixture,token),token);
    return true;
});
var query=new CatalogueQuery("item-",Limit:500);
var page=await MeasureAsync("searchFirstPage",()=>repository.SearchPageAsync(query,null,token));
var next=await MeasureAsync("searchSecondPage",()=>repository.SearchPageAsync(query,page.NextCursor,token));
var budget=new ScanBudget();
var duplicates=new DuplicateDetectionService(repository,db,budget);
var beforeIo=WindowsDriveActivity.ProcessBytes();
var readers=new Dictionary<string,int> { [driveId.ToString()]=4 };
var verified=await MeasureAsync("sampleAndVerifyCandidates",()=>duplicates.VerifyCandidatesAsync(
    new Dictionary<(string DriveId,string VolumeKey),string> { [(driveId.ToString(),volumeKey)]=fixture },null,token,new(Workers:readers)));
var initialReads=budget.ReadBytes;
var afterIo=WindowsDriveActivity.ProcessBytes();
var mounts=new Dictionary<(string,string),string> { [(driveId.ToString(),volumeKey)]=fixture };
foreach(var mode in new[]{DuplicateMode.Instant,DuplicateMode.Quick,DuplicateMode.Fast,DuplicateMode.Full})
{
    var matches=await MeasureAsync("cached"+mode,()=>duplicates.ScanAsync(mounts,null,token,new(Mode:mode,Workers:readers)));
    if(matches.Count!=1||matches[0].Files.Count!=200) throw new InvalidDataException($"Unexpected {mode} matches.");
}
var reuseReads=budget.ReadBytes-initialReads;
var profileRates=new Dictionary<string,long>();
foreach(var profile in Enum.GetValues<DriveProfile>())
{
    var control=new ScanBudget(profile);
    var service=new DuplicateDetectionService(repository,db,control);
    var workers=new Dictionary<string,int> { [driveId.ToString()]=control.Readers(4) };
    var matches=await MeasureAsync("repeatQuick"+profile,()=>service.ScanAsync(mounts,null,token,new(Workers:workers)));
    if(matches.Count!=1 || matches[0].Files.Count!=200)throw new InvalidDataException("Profile changed matches.");
    profileRates[profile.ToString()]=control.ReadBytes;
}
var source=Path.Combine(root,"copy-source.bin");
await using(var stream=File.Create(source))
{
    var block=new byte[1024*1024];
    for(var index=0;index<copySize/block.Length;index++)
    {
        random.NextBytes(block);
        await stream.WriteAsync(block);
    }
}
var copy=new WindowsCopyService();
await MeasureAsync("copyWithSha256",()=>copy.CopyFileAsync(source,Path.Combine(root,"copy-destination.bin"),false,true,null,token));
var backup=Path.Combine(root,"backup.db");
await MeasureAsync("catalogueBackup",async () => { await repository.BackupAsync(backup,token); return true; });
await MeasureAsync("catalogueRestore",async () => { await repository.RestoreAsync(backup,token); return true; });
var report=new
{
    observedAt=DateTimeOffset.Now, os=RuntimeInformation.OSDescription, runtime=RuntimeInformation.FrameworkDescription,
    architecture=RuntimeInformation.ProcessArchitecture.ToString(), processors=Environment.ProcessorCount,
    fileSystem=new DriveInfo(Path.GetPathRoot(root)!).DriveFormat,
    workload=new { count.Files,count.Folders,fileSize,copySize,page1=page.Items.Count,page2=next.Items.Count,
        verifiedGroups=verified.Count,verifiedFiles=verified.Sum(x=>x.Files.Count),backupBytes=new FileInfo(backup).Length },
    initialReads,reuseReads,budget.Hits,budget.Misses,profileReadBytes=profileRates,
    firstFullProcessRead=afterIo?.Read-beforeIo?.Read,firstFullProcessWrite=afterIo?.Written-beforeIo?.Written,
    elapsedMilliseconds=timings
};
var json=JsonSerializer.Serialize(report,new JsonSerializerOptions { WriteIndented=true });
await File.WriteAllTextAsync(Path.Combine(root,"results.json"),json);
Console.WriteLine(json);

async Task<T> MeasureAsync<T>(string name,Func<Task<T>> run)
{
    var timer=Stopwatch.StartNew();
    var result=await run();
    timings.Add(name,Math.Round(timer.Elapsed.TotalMilliseconds,2));
    return result;
}
