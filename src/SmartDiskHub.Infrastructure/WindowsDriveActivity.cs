using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SmartDiskHub.Infrastructure;

public static class WindowsDriveActivity
{
    public readonly record struct DiskIo(long Read,long Written,long Idle,long Time);
    public readonly record struct Sensor(int? Temperature,int? Warning);
    [StructLayout(LayoutKind.Sequential)]
    private struct Counters { public ulong Reads,Writes,Others,BytesRead,BytesWritten,OtherBytes; }

    public static (long Read,long Written)? ProcessBytes() =>
        GetProcessIoCounters(GetCurrentProcess(),out var counters)
            ? ((long)counters.BytesRead,(long)counters.BytesWritten):null;

    private static SafeFileHandle Open(string device)=>CreateFileW(device,0,7,IntPtr.Zero,3,0,IntPtr.Zero);
    public static bool Sleeping(string device)
    {
        using var handle=Open(device);
        return !handle.IsInvalid && GetDevicePowerState(handle,out var awake) && !awake;
    }

    // Windows counters cover all applications using the device.
    public static DiskIo? Activity(string device)
    {
        using var handle=Open(device);
        var data=new byte[128];
        if(handle.IsInvalid || !DeviceIoControl(handle,0x70020,null,0,data,data.Length,out int used,IntPtr.Zero) || used<64)return null;
        return new(BitConverter.ToInt64(data,0),BitConverter.ToInt64(data,8),BitConverter.ToInt64(data,32),BitConverter.ToInt64(data,56));
    }

    public static Sensor Temperature(string device)
    {
        using var handle=Open(device);
        var query=new byte[12];
        query[0]=52; // StorageDeviceTemperatureProperty
        var data=new byte[4096];
        if(handle.IsInvalid || !DeviceIoControl(handle,0x2D1400,query,query.Length,data,data.Length,out var used,IntPtr.Zero)
            || used<40 || BitConverter.ToUInt16(data,12)==0)return default;
        var value=BitConverter.ToInt16(data,26);
        var warning=BitConverter.ToInt16(data,10);
        return new(value is >=-40 and <=150?value:null,warning is >=30 and <=120?warning:null);
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool GetProcessIoCounters(IntPtr process,out Counters counters);
    [DllImport("kernel32.dll")] private static extern bool GetDevicePowerState(SafeFileHandle handle,out bool awake);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll")]
    private static extern bool DeviceIoControl(SafeFileHandle handle,uint code,byte[]? query,int length,[Out] byte[] output,int max,out int count,IntPtr overlapped);
}
