using System.Management;
using EnumerationOptions = System.Management.EnumerationOptions;
using System.Runtime.InteropServices;
using System.Text;
using SmartDiskHub.Application;
using SmartDiskHub.Domain;

namespace SmartDiskHub.Infrastructure;

public sealed class WindowsDriveDiscovery : IDriveDiscovery
{
    public bool SkipSleeping { get; set; }=true;
    public Task<DiscoveryResult> DiscoverAsync(CancellationToken token) => Task.Run(() =>
    {
        var result=new List<DiskSnapshot>();
        var busTypes=ReadBusTypes();
        var solidState=ReadSolidStateDevices();
        var options=new EnumerationOptions { ReturnImmediately=false,Timeout=TimeSpan.FromSeconds(15) };
        using var searcher=new ManagementObjectSearcher(new ManagementScope("root\\cimv2"),
            new ObjectQuery("SELECT DeviceID,Model,SerialNumber,Signature,Size,InterfaceType,PNPDeviceID FROM Win32_DiskDrive"),options);
        using var disks=searcher.Get();
        foreach(ManagementObject disk in disks)
        {
            using(disk)
            {
                token.ThrowIfCancellationRequested();
                var model=Text(disk,"Model");
                var pnp=Text(disk,"PNPDeviceID");
                var devicePath=Text(disk,"DeviceID");
                if(IsVirtualOrMobileDevice(model,pnp,devicePath)) continue;
                if(SkipSleeping && WindowsDriveActivity.Sleeping(devicePath))continue;
                var volumes=new List<VolumeSnapshot>();
                using var partitions=disk.GetRelated("Win32_DiskPartition");
                foreach(ManagementObject partition in partitions)
                {
                    using(partition)
                    using(var logicals=partition.GetRelated("Win32_LogicalDisk"))
                    foreach(ManagementObject logical in logicals)
                    using(logical)
                    {
                        token.ThrowIfCancellationRequested();
                        var driveType=Number(logical,"DriveType");
                        if(driveType is 4 or 5 or 6) continue;
                        var mount=Text(logical,"DeviceID")+"\\";
                        var guid=new StringBuilder(128);
                        var volumeGuid=GetVolumeNameForVolumeMountPoint(mount,guid,guid.Capacity) ? guid.ToString() : "";
                        var fs=new StringBuilder(64);
                        var label=new StringBuilder(261);
                        var ok=GetVolumeInformation(mount,label,label.Capacity,out var serial,out _,out _,fs,fs.Capacity);
                        volumes.Add(new(mount,volumeGuid,ok?serial.ToString("X8"):"",
                            Text(logical,"VolumeName"),Text(logical,"FileSystem"),Number(logical,"Size"),Number(logical,"FreeSpace")));
                    }
                }
                var size=Number(disk,"Size");
                // Skip empty USB card-reader slots / media-less readers that report 0 B and have no volumes.
                if(size<=0 && volumes.Count==0) continue;
                var iface=Text(disk,"InterfaceType");
                var numberText=new string(devicePath.Reverse().TakeWhile(char.IsDigit).Reverse().ToArray());
                var kind=ConnectionKind.Unknown;
                if(int.TryParse(numberText,out var number) && busTypes.TryGetValue(number,out var bus))
                    kind=bus==7 ? ConnectionKind.External :
                        bus is 3 or 10 or 11 or 17 ? ConnectionKind.Internal : ConnectionKind.Unknown;
                if(iface.Equals("USB",StringComparison.OrdinalIgnoreCase) ||
                    pnp.StartsWith("USB",StringComparison.OrdinalIgnoreCase)) kind=ConnectionKind.External;
                // SCSI alone does not distinguish internal storage from USB/UASP or virtual disks.
                result.Add(new(Text(disk,"DeviceID"),Text(disk,"Model"),Text(disk,"SerialNumber"),
                    Text(disk,"Signature"),size,kind,volumes.DistinctBy(v=>v.MountPoint).ToArray())
                    { SolidState=int.TryParse(numberText,out var id) && (solidState.Contains(id)||busTypes.GetValueOrDefault(id)==17) });
            }
        }
        return new DiscoveryResult(result,DateTimeOffset.UtcNow);
    },token);

    private static HashSet<int> ReadSolidStateDevices()
    {
        var ids=new HashSet<int>();
        try
        {
            using var searcher=new ManagementObjectSearcher(new ManagementScope(@"root\Microsoft\Windows\Storage"),
                new ObjectQuery("SELECT DeviceId,MediaType FROM MSFT_PhysicalDisk"),
                new EnumerationOptions { ReturnImmediately=false,Timeout=TimeSpan.FromSeconds(5) });
            using var disks=searcher.Get();
            foreach(ManagementObject disk in disks)
                using(disk)
                    if(Text(disk,"MediaType")=="4" && int.TryParse(Text(disk,"DeviceId"),out var id))ids.Add(id);
        }
        catch(Exception error) when(error is ManagementException or UnauthorizedAccessException or COMException)
        { System.Diagnostics.Trace.TraceWarning("Could not read SSD media types: {0}",error.Message); }
        return ids;
    }

    private static Dictionary<int,int> ReadBusTypes()
    {
        var result=new Dictionary<int,int>();
        try
        {
            using var searcher=new ManagementObjectSearcher(new ManagementScope("root\\Microsoft\\Windows\\Storage"),
                new ObjectQuery("SELECT Number,BusType FROM MSFT_Disk"),new EnumerationOptions {
                    ReturnImmediately=false,Timeout=TimeSpan.FromSeconds(10) });
            using var disks=searcher.Get();
            foreach(ManagementObject disk in disks)
                using(disk)
                    if(disk["Number"] is not null && disk["BusType"] is not null &&
                        int.TryParse(Text(disk,"Number"),out var num) && int.TryParse(Text(disk,"BusType"),out var bus))
                        result[num]=bus;
        }
        catch(Exception error) when(error is ManagementException or UnauthorizedAccessException or COMException)
        { System.Diagnostics.Trace.TraceWarning("Could not read disk bus types: {0}",error.Message); }
        return result;
    }

    private static bool IsVirtualOrMobileDevice(string model,string pnpDeviceId,string devicePath)
    {
        if(pnpDeviceId.StartsWith("SWD\\",StringComparison.OrdinalIgnoreCase)
            || pnpDeviceId.StartsWith("WPD\\",StringComparison.OrdinalIgnoreCase)
            || pnpDeviceId.StartsWith("BTH\\",StringComparison.OrdinalIgnoreCase))
            return true;
        if(model.Contains("Phone Link",StringComparison.OrdinalIgnoreCase)
            || model.Contains("CrossDevice",StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static string Text(ManagementBaseObject obj,string key) => Convert.ToString(obj[key],
        System.Globalization.CultureInfo.InvariantCulture)?.Trim() ?? "";
    private static long Number(ManagementBaseObject obj,string key) => long.TryParse(Text(obj,key),out var n)?n:0;
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string path,StringBuilder name,int length);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformation(string path,StringBuilder label,int labelSize,out uint serial,
        out uint maxComponent,out uint flags,StringBuilder fileSystem,int fileSystemSize);
}
