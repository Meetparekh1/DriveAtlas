using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SmartDiskHub.Domain;

namespace SmartDiskHub.Infrastructure;

public sealed record UsnCheckpoint(long JournalId,long NextUsn);
public sealed record UsnChanges(UsnCheckpoint Checkpoint,IReadOnlyList<CatalogueEntry> Upserts,IReadOnlyList<string> Deletes);

public sealed class WindowsUsnJournal
{
    private const uint Query=0x900F4, Read=0x900BB;
    private const uint Close=0x80000000, HardLinkChange=0x10000;
    private const FileAttributes Cloud=(FileAttributes)(0x40000|0x400000)|FileAttributes.Offline;

    public Task<UsnCheckpoint?> CaptureAsync(VolumeSnapshot volume,CancellationToken token) => Task.Run(() =>
    {
        using var handle=Open(volume);
        return handle is null?null:QueryJournal(handle)?.Checkpoint;
    },token);

    public Task<UsnChanges?> ReadAsync(IndexedVolume volume,VolumeSnapshot live,UsnCheckpoint checkpoint,
        CancellationToken token,IReadOnlySet<string>? exclusions=null) =>
        Task.Run(() => ReadChanges(volume,live,checkpoint,token,exclusions),token);

    private static UsnChanges? ReadChanges(IndexedVolume volume,VolumeSnapshot live,UsnCheckpoint previous,CancellationToken token,IReadOnlySet<string>? exclusions)
    {
        try
        {
            using var handle=Open(live);
            if(handle is null || QueryJournal(handle) is not { } journal || journal.Checkpoint.JournalId!=previous.JournalId ||
                previous.NextUsn<journal.FirstUsn || previous.NextUsn>journal.Checkpoint.NextUsn) return null;
            var root=Path.GetFullPath(live.MountPoint);
            var targets=new Dictionary<string,(string Path,bool Directory)>(StringComparer.Ordinal);
            var parents=new Dictionary<ulong,string>();
            var input=new byte[40];
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(8),uint.MaxValue);
            BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(32),previous.JournalId);
            var output=new byte[256*1024];
            var cursor=previous.NextUsn;
            while(cursor<journal.Checkpoint.NextUsn)
            {
                token.ThrowIfCancellationRequested();
                BinaryPrimitives.WriteInt64LittleEndian(input,cursor);
                if(!DeviceIoControl(handle,Read,input,input.Length,output,output.Length,out var bytes,IntPtr.Zero) || bytes<8) return null;
                var next=BinaryPrimitives.ReadInt64LittleEndian(output);
                if(next<=cursor) return null;
                for(var offset=8;offset<bytes;)
                {
                    token.ThrowIfCancellationRequested();
                    var data=output.AsSpan(offset,bytes-offset);
                    if(data.Length<60) return null;
                    var length=BinaryPrimitives.ReadInt32LittleEndian(data);
                    if(length<60 || length>data.Length || BinaryPrimitives.ReadUInt16LittleEndian(data[4..])!=2) return null;
                    offset+=length;
                    if(BinaryPrimitives.ReadInt64LittleEndian(data[24..])>=journal.Checkpoint.NextUsn) break;
                    var reason=BinaryPrimitives.ReadUInt32LittleEndian(data[40..]) & ~Close;
                    if(reason==0) continue;
                    var attributes=(FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(data[52..]);
                    var directory=(attributes&FileAttributes.Directory)!=0;
                    // Structural directory changes and hard links can affect paths that this record does not name.
                    if((reason&HardLinkChange)!=0 || (directory && (reason&~0x8000u)!=0)) return null;
                    var nameLength=BinaryPrimitives.ReadUInt16LittleEndian(data[56..]);
                    var nameOffset=BinaryPrimitives.ReadUInt16LittleEndian(data[58..]);
                    if(nameOffset<60 || nameLength%2!=0 || nameOffset+nameLength>length) return null;
                    var name=Encoding.Unicode.GetString(data.Slice(nameOffset,nameLength));
                    if(name.Length==0 || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars())>=0) return null;
                    var parentId=BinaryPrimitives.ReadUInt64LittleEndian(data[16..]);
                    if(!parents.TryGetValue(parentId,out var parent))
                    {
                        parent=ResolveParent(handle,parentId,root);
                        if(parent is null) return null;
                        parents.Add(parentId,parent);
                    }
                    var path=Path.Combine(parent,name);
                    var relative=Path.GetRelativePath(root,path).Replace('\\','/');
                    if(relative.StartsWith("../",StringComparison.Ordinal) || Path.IsPathRooted(relative)) return null;
                    targets[relative]=(path,directory);
                    if(targets.Count>25000) return null;
                }
                cursor=next;
            }
            var upserts=new List<CatalogueEntry>();
            var deletes=new List<string>();
            foreach(var (relative,target) in targets)
            {
                token.ThrowIfCancellationRequested();
                var parent=Path.GetDirectoryName(relative)?.Replace('\\','/')??string.Empty;
                if(IsExcluded(root,parent,exclusions)) continue;
                var name=Path.GetFileName(target.Path);
                // Single metadata-only open reads attributes, link count, size, and last-write time in one syscall.
                // FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT allows opening directories and avoids following links.
                using var file=CreateFileW(target.Path,0,7,IntPtr.Zero,3,0x02000000|0x00200000,IntPtr.Zero);
                if(file.IsInvalid)
                {
                    var win32Error=Marshal.GetLastWin32Error();
                    if(!target.Directory && win32Error is 2 or 3) { deletes.Add(relative); continue; }
                    return null;
                }
                if(!GetFileInformationByHandle(file,out var info)) return null;
                var attributes=(FileAttributes)info.FileAttributes;
                var directory=(attributes&FileAttributes.Directory)!=0;
                if(directory!=target.Directory || (directory && (attributes&(Cloud|FileAttributes.ReparsePoint))!=0)) return null;
                var kind=directory?CatalogueItemKind.Folder:CatalogueItemKind.File;
                var detail=(attributes&Cloud)!=0?SystemFileFilter.CloudPlaceholderDisplayText:null;
                if(detail is not null) kind=CatalogueItemKind.Issue;
                if(directory && (SystemFileFilter.IsWindowsSystemExcludedFolderName(name) || exclusions?.Contains(name)==true)) continue;
                if(kind==CatalogueItemKind.File && info.NumberOfLinks>1) return null;
                var size=!directory?(((long)info.FileSizeHigh<<32)|info.FileSizeLow):0L;
                var lastWriteTicks=((long)info.LastWriteTimeHigh<<32)|info.LastWriteTimeLow;
                var lastWriteUtc=lastWriteTicks>0?DateTimeOffset.FromFileTime(lastWriteTicks).ToUniversalTime():DateTimeOffset.UnixEpoch;
                upserts.Add(new(volume.DriveId,volume.VolumeKey,relative,parent,name,Path.GetExtension(name),kind,
                    size,lastWriteUtc,detail));
            }
            var latest=QueryJournal(handle);
            return latest is not null && latest.Value.Checkpoint.JournalId==previous.JournalId &&
                latest.Value.FirstUsn<=journal.Checkpoint.NextUsn ? new(journal.Checkpoint,upserts,deletes):null;
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or ArgumentException)
        { return null; }
    }

    private static bool IsExcluded(string root,string relative,IReadOnlySet<string>? exclusions)
    {
        var current=root;
        foreach(var part in relative.Split('/',StringSplitOptions.RemoveEmptyEntries))
        {
            if(SystemFileFilter.IsWindowsSystemExcludedFolderName(part) || exclusions?.Contains(part)==true) return true;
            current=Path.Combine(current,part);
            if((File.GetAttributes(current)&(FileAttributes.ReparsePoint|Cloud))!=0) return true;
        }
        return false;
    }

    private static string? ResolveParent(SafeFileHandle volume,ulong id,string root)
    {
        var descriptor=new FileIdDescriptor { Size=24,Id=id };
        using var directory=OpenFileById(volume,ref descriptor,0,7,IntPtr.Zero,0x02000000|0x00200000);
        if(directory.IsInvalid) return null;
        var buffer=new StringBuilder(32768);
        var length=GetFinalPathNameByHandleW(directory,buffer,(uint)buffer.Capacity,0);
        if(length==0 || length>=buffer.Capacity) return null;
        var path=buffer.ToString();
        const string prefix=@"\\?\";
        if(!path.StartsWith(prefix,StringComparison.Ordinal)) return null;
        path=path[prefix.Length..];
        if(path.TrimEnd('\\').Equals(root.TrimEnd('\\'),StringComparison.OrdinalIgnoreCase)) return root;
        var rootWithSeparator=root.EndsWith('\\')?root:root+"\\";
        return path.StartsWith(rootWithSeparator,StringComparison.OrdinalIgnoreCase)?path:null;
    }

    // Only reuse large-file digests on a local NTFS volume with a live journal.
    // Caller holds a file handle denying writes and deletion during the check.
    internal static string? FileVersion(string mount,string path)
    {
        if(!mount.StartsWith(@"\\?\Volume{",StringComparison.OrdinalIgnoreCase))return null;
        try
        {
            using var volume=CreateFileW(mount.TrimEnd('\\'),0x80000000,7,IntPtr.Zero,3,0,IntPtr.Zero);
            if(volume.IsInvalid || QueryJournal(volume) is not { } journal)return null;
            using var file=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            var data=new byte[4096];
            if(!DeviceIoControl(file,0x900EB,null,0,data,data.Length,out var count,IntPtr.Zero)
                || count<60 || BitConverter.ToUInt16(data,4)!=2)return null;
            var usn=BitConverter.ToInt64(data,24);
            if(usn<=0 || usn<journal.FirstUsn || usn>=journal.Checkpoint.NextUsn)return null;
            return $"{journal.Checkpoint.JournalId:X16}:{BitConverter.ToUInt64(data,8):X16}:{usn:X16}:";
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException){return null;}
    }

    private static SafeFileHandle? Open(VolumeSnapshot volume)
    {
        if(!volume.FileSystem.Equals("NTFS",StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(volume.VolumeGuid) || string.IsNullOrWhiteSpace(volume.FileSystemSerial)) return null;
        var handle=CreateFileW(volume.VolumeGuid.TrimEnd('\\'),0x80000000,7,IntPtr.Zero,3,0,IntPtr.Zero);
        if(!handle.IsInvalid) return handle;
        handle.Dispose();
        return null;
    }

    private static (UsnCheckpoint Checkpoint,long FirstUsn)? QueryJournal(SafeFileHandle handle)
    {
        var data=new byte[80];
        if(!DeviceIoControl(handle,Query,null,0,data,data.Length,out var bytes,IntPtr.Zero) || bytes<56) return null;
        if(bytes>=60 && (BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(56))>2 ||
            BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(58))>3)) return null;
        return (new(BinaryPrimitives.ReadInt64LittleEndian(data),BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(16))),
            Math.Max(BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(8)),BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(24))));
    }

    [StructLayout(LayoutKind.Explicit,Size=24)]
    private struct FileIdDescriptor
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(8)] public ulong Id;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll")]
    private static extern SafeFileHandle OpenFileById(SafeFileHandle volume,ref FileIdDescriptor id,uint access,uint share,IntPtr security,uint flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file,StringBuilder path,uint size,uint flags);
    [DllImport("kernel32.dll")]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle file,uint code,byte[]? input,int inputSize,[Out] byte[] output,int outputSize,out int returned,IntPtr overlapped);
    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file,out ByHandleFileInformation info);
}
