using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SmartDiskHub.Application;
using SmartDiskHub.Domain;

namespace SmartDiskHub.Infrastructure;

public sealed class WindowsDriveHealthService : IDriveHealthService
{
    private const uint QueryStorageProperty = 0x002D1400;
    private const uint PredictStorageFailure = 0x002D1100;
    private const uint StorageAdapterProtocolSpecificProperty = 49;
    private const uint ProtocolTypeNvme = 3;
    private const uint NvmeDataTypeLogPage = 2;
    private const uint NvmeSmartHealthLog = 2;
    private const int QueryHeaderLength = 8;
    private const int ProtocolHeaderLength = 40;
    private const int DescriptorLength = QueryHeaderLength + ProtocolHeaderLength;
    private const int LogLength = 512;
    private const string PhysicalDrivePrefix = @"\\.\PHYSICALDRIVE";

    public Task<DriveHealthReading> ReadAsync(DiskSnapshot disk, CancellationToken token) =>
        Task.Run(() => Read(disk.DevicePath, token), token);

    private static DriveHealthReading Read(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!path.StartsWith(PhysicalDrivePrefix, StringComparison.OrdinalIgnoreCase) ||
            !uint.TryParse(path.AsSpan(PhysicalDrivePrefix.Length), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out _))
            return Unavailable("Windows did not report a physical disk path.");

        // Query-only handle. The app requests neither write access nor elevation.
        using var handle = CreateFileW(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid)
            return Unavailable(Marshal.GetLastWin32Error() == 5
                ? "Windows denied access to the device."
                : "Windows could not open the device. It may have been disconnected.");

        var nvme = ReadNvme(handle, out var nvmeError);
        token.ThrowIfCancellationRequested();
        if (nvme is not null) return nvme;

        var prediction = new byte[sizeof(uint) + LogLength];
        if (DeviceIoControl(handle, PredictStorageFailure, null, 0, prediction, prediction.Length,
                out var returned, IntPtr.Zero))
        {
            token.ThrowIfCancellationRequested();
            if (returned < prediction.Length)
                return Unavailable("Windows returned incomplete SMART data.");
            var warning = BinaryPrimitives.ReadUInt32LittleEndian(prediction) != 0;
            return new(warning ? DriveHealthState.Warning : DriveHealthState.NoWarning,
                "Windows SMART failure prediction",
                warning ? "The device reported a predicted failure."
                    : "The device reported no predicted failure. Detailed SMART attributes are vendor specific.");
        }

        var smartError = Marshal.GetLastWin32Error();
        token.ThrowIfCancellationRequested();
        return Unavailable(nvmeError == 5 || smartError == 5
            ? "Windows denied access to health telemetry."
            : "The device, driver, or enclosure did not return usable SMART or NVMe data.");
    }

    private static DriveHealthReading? ReadNvme(SafeFileHandle handle, out int error)
    {
        var request = new byte[DescriptorLength + LogLength];
        var response = new byte[request.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(request, StorageAdapterProtocolSpecificProperty);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(8), ProtocolTypeNvme);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(12), NvmeDataTypeLogPage);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(16), NvmeSmartHealthLog);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(24), ProtocolHeaderLength);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(28), LogLength);

        error = 0;
        if (!DeviceIoControl(handle, QueryStorageProperty, request, request.Length, response, response.Length,
                out var returned, IntPtr.Zero))
        {
            error = Marshal.GetLastWin32Error();
            return null;
        }

        if (returned < DescriptorLength || returned > response.Length ||
            BinaryPrimitives.ReadUInt32LittleEndian(response) != DescriptorLength ||
            BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(4)) != DescriptorLength ||
            BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(8)) != ProtocolTypeNvme ||
            BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(12)) != NvmeDataTypeLogPage)
            return null;

        var offset = BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(24));
        var length = BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(28));
        var start = QueryHeaderLength + (long)offset;
        if (offset < ProtocolHeaderLength || length < LogLength || start + length > returned)
            return null;

        var log = response.AsSpan((int)start, LogLength);
        var kelvin = BinaryPrimitives.ReadUInt16LittleEndian(log[1..]);
        var metrics = new NvmeHealthMetrics(log[0], kelvin is 0 or ushort.MaxValue ? null : kelvin - 273,
            log[3], log[4], log[5], BinaryPrimitives.ReadUInt128LittleEndian(log[128..]),
            BinaryPrimitives.ReadUInt128LittleEndian(log[160..]));
        var warnings=new List<string>();
        if(metrics.CriticalWarning!=0) warnings.Add($"Controller warning flags 0x{metrics.CriticalWarning:X2}.");
        if(metrics.MediaErrors>0) warnings.Add("The drive has logged media or data integrity errors.");
        if(metrics.PercentageUsed>=90) warnings.Add("Estimated endurance used has reached the app's 90% warning level.");
        if(metrics.TemperatureCelsius>=70) warnings.Add("Temperature has reached the app's 70 °C warning level.");
        return new(warnings.Count==0?DriveHealthState.NoWarning:DriveHealthState.Warning,
            "NVMe SMART / Health log",warnings.Count==0?"No warning reported.":string.Join(" ",warnings),metrics);
    }

    private static DriveHealthReading Unavailable(string reason) =>
        new(DriveHealthState.Unavailable, string.Empty, reason);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint controlCode, [In] byte[]? input,
        int inputLength, [Out] byte[] output, int outputLength, out int bytesReturned, IntPtr overlapped);
}
