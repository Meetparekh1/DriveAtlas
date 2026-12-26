using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using SmartDiskHub.Application;
using SmartDiskHub.Domain;

namespace SmartDiskHub.Infrastructure;

/// <summary>Reads metadata only. Reparse-point folders are recorded but never followed.</summary>
public sealed class FileCatalogueScanner : IFileCatalogueScanner
{
    public static IReadOnlyList<string> DefaultExcludedFolders => SystemFileFilter.DefaultExcludedFolders;
    public IReadOnlySet<string> FolderExclusions { get; private set; }=new HashSet<string>(DefaultExcludedFolders,StringComparer.OrdinalIgnoreCase);
    public void SetExcludedFolders(IEnumerable<string> folders) =>
        FolderExclusions=new HashSet<string>(folders,StringComparer.OrdinalIgnoreCase);
    private static readonly EnumerationOptions Options=new()
    {
        AttributesToSkip=0,IgnoreInaccessible=false,RecurseSubdirectories=false,BufferSize=64*1024
    };
    private const FileAttributes Cloud=FileAttributes.Offline|(FileAttributes)0x00440000;
    private sealed record EntryMetadata(string Name,FileAttributes Attributes,long Size,DateTimeOffset Modified);

    public Task<CatalogueScanCount> CountAsync(string rootPath,IProgress<CatalogueScanCount>? progress,
        CancellationToken cancellationToken) => Task.Run(async () =>
    {
        long files=0,folders=0,issues=0,seen=0;
        await foreach(var entry in ScanAsync(Guid.Empty,"count",rootPath,cancellationToken).ConfigureAwait(false))
        {
            if(entry.Kind==CatalogueItemKind.File) files++;
            else if(entry.Kind==CatalogueItemKind.Folder) folders++;
            else issues++;
            if(++seen%256==0) progress?.Report(new(files,folders,issues));
        }
        var result=new CatalogueScanCount(files,folders,issues);
        progress?.Report(result);
        return result;
    },cancellationToken);

    public IAsyncEnumerable<CatalogueEntry> ScanAsync(Guid driveId,string volumeKey,string rootPath,CancellationToken cancellationToken) =>
        ScanOnWorkerAsync(driveId,volumeKey,rootPath,int.MaxValue,int.MaxValue,cancellationToken);

    public IAsyncEnumerable<CatalogueEntry> ScanPreviewAsync(Guid driveId,string volumeKey,string rootPath,CancellationToken cancellationToken) =>
        ScanOnWorkerAsync(driveId,volumeKey,rootPath,2,5000,cancellationToken);

    private async IAsyncEnumerable<CatalogueEntry> ScanOnWorkerAsync(Guid driveId,string volumeKey,string rootPath,
        int depth,int limit,[EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token=stop.Token;
        var channel=Channel.CreateBounded<CatalogueEntry[]>(new BoundedChannelOptions(8) { SingleReader=true,SingleWriter=true });
        var finished=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker=new Thread(() =>
        {
            var background=OperatingSystem.IsWindows() && SetThreadPriority(GetCurrentThread(),0x10000);
            try
            {
                foreach(var batch in Walk(driveId,volumeKey,rootPath,depth,token).Take(limit).Chunk(128))
                {
                    var write=channel.Writer.WriteAsync(batch,token);
                    if(!write.IsCompletedSuccessfully) write.AsTask().GetAwaiter().GetResult();
                }
                channel.Writer.TryComplete();
            }
            catch(Exception error) { channel.Writer.TryComplete(error); }
            finally
            {
                if(background) SetThreadPriority(GetCurrentThread(),0x20000);
                finished.TrySetResult();
            }
        }) { IsBackground=true,Name="Catalogue metadata scan" };
        worker.Start();
        try
        {
            await foreach(var batch in channel.Reader.ReadAllAsync(token).ConfigureAwait(false))
            foreach(var entry in batch)
            {
                token.ThrowIfCancellationRequested();
                yield return entry;
            }
        }
        finally { stop.Cancel(); await finished.Task.ConfigureAwait(false); }
    }

    private IEnumerable<CatalogueEntry> Walk(Guid driveId,string volumeKey,string rootPath,int depth,CancellationToken cancellationToken)
    {
        var root=Path.GetFullPath(rootPath);
        var exclusions=FolderExclusions;
        var pending=new Stack<(string Path,string Relative,EntryMetadata? Metadata,int Depth)>();
        pending.Push((root,string.Empty,null,0));
        while(pending.Count>0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder=pending.Pop();
            IEnumerator<EntryMetadata>? children=null;
            var hasEntry=false;
            Exception? folderError=null;
            try
            {
                children=new FileSystemEnumerable<EntryMetadata>(folder.Path,
                    (ref FileSystemEntry entry)=>new(entry.FileName.ToString(),entry.Attributes,
                        entry.IsDirectory?0:entry.Length,entry.LastWriteTimeUtc),Options).GetEnumerator();
                hasEntry=children.MoveNext();
            }
            catch(Exception error) when(error is UnauthorizedAccessException or IOException) { folderError=error; }
            if(folderError is not null)
            {
                children?.Dispose();
                yield return Issue(driveId,volumeKey,root,folder.Path,"Could not read this folder",folderError);
                continue;
            }

            using(children!)
            {
                if(folder.Metadata is { } metadata)
                {
                    var separator=folder.Relative.LastIndexOf('/');
                    yield return new(driveId,volumeKey,folder.Relative,separator<0?string.Empty:folder.Relative[..separator],
                        metadata.Name,string.Empty,CatalogueItemKind.Folder,0,metadata.Modified);
                }
                while(hasEntry)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var child=children!.Current;
                    var isFolder=(child.Attributes&FileAttributes.Directory)!=0;
                    var relative=folder.Relative.Length==0?child.Name:folder.Relative+"/"+child.Name;
                    var extension=isFolder?string.Empty:Path.GetExtension(child.Name);
                    if(isFolder && IsWindowsExcluded(child.Name))
                        yield return new(driveId,volumeKey,relative,folder.Relative,child.Name,extension,
                            CatalogueItemKind.Issue,0,child.Modified,"Excluded: default Windows system-folder policy.");
                    else if(isFolder && exclusions.Contains(child.Name))
                        yield return new(driveId,volumeKey,relative,folder.Relative,child.Name,extension,
                            CatalogueItemKind.Issue,0,child.Modified,"Excluded: folder is on the scan exclusion list.");
                    else if((child.Attributes&Cloud)!=0)
                        yield return new(driveId,volumeKey,relative,folder.Relative,child.Name,extension,
                            CatalogueItemKind.Issue,child.Size,child.Modified,"Cloud only: saved metadata without downloading content.");
                    else if(isFolder && folder.Depth+1<depth && (child.Attributes&FileAttributes.ReparsePoint)==0)
                        pending.Push((Path.Combine(folder.Path,child.Name),relative,child,folder.Depth+1));
                    else
                        yield return new(driveId,volumeKey,relative,folder.Relative,child.Name,extension,
                            isFolder?CatalogueItemKind.Folder:CatalogueItemKind.File,child.Size,child.Modified);
                    hasEntry=children.MoveNext();
                }
            }
        }
    }
    private static bool IsWindowsExcluded(string name)=>name.Equals("$Recycle.Bin",StringComparison.OrdinalIgnoreCase) ||
        name.Equals("System Volume Information",StringComparison.OrdinalIgnoreCase);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadPriority(IntPtr thread,int priority);
    private static CatalogueEntry Issue(Guid driveId,string volumeKey,string root,string path,string description,Exception error)
    {
        var relative=Path.GetRelativePath(root,path).Replace('\\','/');
        var parent=Path.GetDirectoryName(relative)?.Replace('\\','/')??string.Empty;
        var name=relative=="."?(Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar)) is { Length: > 0 } rootName?rootName:root):Path.GetFileName(path);
        var reason=error is UnauthorizedAccessException?"Failed: access denied":$"Failed: {description}";
        return new(driveId,volumeKey,relative,parent,string.IsNullOrWhiteSpace(name)?relative:name,string.Empty,
            CatalogueItemKind.Issue,0,DateTimeOffset.UtcNow,$"{reason}: {error.Message}");
    }
}
