using System.Buffers;
using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SmartDiskHub.Application;
using SmartDiskHub.Domain;

namespace SmartDiskHub.Infrastructure;

/// <summary>Copies one connected file to an adjacent temporary path, then atomically publishes it.</summary>
public sealed class WindowsCopyService : ICopyService
{
    private const uint FailIfExists=0x00000001;
    private const int ProgressContinue=0;
    private const int ProgressCancel=1;
    private delegate int CopyProgressRoutine(long total,long transferred,long streamSize,long streamTransferred,
        uint streamNumber,uint callbackReason,IntPtr source,IntPtr destination,IntPtr data);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,EntryPoint="CopyFileExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CopyFileEx(string existing,string destination,CopyProgressRoutine callback,
        IntPtr data,ref bool cancel,uint flags);

    public async Task<CopyOutcome> CopyFileAsync(string sourcePath,string destinationPath,bool replace,bool verify,
        IProgress<CopyProgress>? progress,CancellationToken cancellationToken) =>
        await CopyFileAsync(sourcePath,destinationPath,replace,verify,progress,null,cancellationToken).ConfigureAwait(false);

    public async Task<CopyOutcome> CopyFileAsync(string sourcePath,string destinationPath,bool replace,bool verify,
        IProgress<CopyProgress>? progress,ManualResetEventSlim? running,CancellationToken cancellationToken)
    {
        sourcePath=Path.GetFullPath(sourcePath); destinationPath=Path.GetFullPath(destinationPath);
        if(!File.Exists(sourcePath)) throw new FileNotFoundException("The source file is not available on a connected drive.",sourcePath);
        if(string.Equals(sourcePath,destinationPath,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Source and destination are the same file.");
        var destinationFolder=Path.GetDirectoryName(destinationPath)??throw new IOException("The destination folder is invalid.");
        if(!Directory.Exists(destinationFolder)) throw new DirectoryNotFoundException("The destination folder is not available.");
        if(File.Exists(destinationPath) && !replace) throw new IOException("The destination already exists.");
        var sourceBefore=new FileInfo(sourcePath); var length=sourceBefore.Length; var modified=sourceBefore.LastWriteTimeUtc;
        var temp=Path.Combine(destinationFolder,".~sdh_tmp-"+Guid.NewGuid().ToString("N"));
        var timer=Stopwatch.StartNew();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool cancel=false;
            CopyProgressRoutine callback=(total,transferred,_,__,___,____,_____,______,_______)=>
            {
                try { running?.Wait(cancellationToken); }
                catch(OperationCanceledException) { cancel=true; return ProgressCancel; }
                if(cancellationToken.IsCancellationRequested) { cancel=true; return ProgressCancel; }
                progress?.Report(new(Math.Max(0,transferred),Math.Max(0,total)));
                return ProgressContinue;
            };
            await Task.Run(() =>
            {
                running?.Wait(cancellationToken);
                if(!CopyFileEx(sourcePath,temp,callback,IntPtr.Zero,ref cancel,FailIfExists))
                {
                    var error=Marshal.GetLastWin32Error();
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new Win32Exception(error,"Windows could not copy the source file.");
                }
                GC.KeepAlive(callback);
            },cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var sourceAfter=new FileInfo(sourcePath);
            if(sourceAfter.Length!=length || sourceAfter.LastWriteTimeUtc!=modified)
                throw new IOException("The source changed during copying. The destination was not replaced.");
            if(verify)
            {
                var sourceHash=await HashAsync(sourcePath,running,cancellationToken).ConfigureAwait(false);
                var copyHash=await HashAsync(temp,running,cancellationToken).ConfigureAwait(false);
                if(!CryptographicOperations.FixedTimeEquals(sourceHash,copyHash))
                    throw new IOException("SHA-256 verification failed. The destination was not replaced.");
            }
            running?.Wait(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if(replace)
            {
                if(File.Exists(destinationPath)) File.Replace(temp,destinationPath,null,ignoreMetadataErrors:true);
                else File.Move(temp,destinationPath,overwrite:true);
            }
            else File.Move(temp,destinationPath);
            timer.Stop(); progress?.Report(new(length,length));
            return new(sourcePath,destinationPath,length,timer.Elapsed,verify);
        }
        finally
        {
            try { File.Delete(temp); }
            catch(IOException) { }
            catch(UnauthorizedAccessException) { }
        }
    }
    private static async Task<byte[]> HashAsync(string path,ManualResetEventSlim? running,CancellationToken token)
    {
        const int BufferSize=256*1024;
        await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,BufferSize,
            FileOptions.Asynchronous|FileOptions.SequentialScan);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer=ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while(true)
            {
                running?.Wait(token);
                var read=await stream.ReadAsync(buffer.AsMemory(0,BufferSize),token).ConfigureAwait(false);
                if(read==0) return hash.GetHashAndReset();
                hash.AppendData(buffer,0,read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
