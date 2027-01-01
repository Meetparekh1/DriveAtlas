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
    private const uint IoctlAtaPassThrough = 0x0004D02C;
    private const uint IoctlScsiPassThroughDirect = 0x0004D014;
    private const uint StorageAdapterProtocolSpecificProperty = 49;
    private const uint StorageDeviceTemperatureProperty = 52;
    private const uint ProtocolTypeNvme = 3;
    private const uint NvmeDataTypeLogPage = 2;
    private const uint NvmeSmartHealthLog = 2;
    private const uint GenericReadWrite = 0xC0000000;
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

        // 1. Try query-only handle first (no write access or elevation required).
        using var handle = CreateFileW(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid)
            return Unavailable(Marshal.GetLastWin32Error() == 5
                ? "Windows denied access to the device."
                : "Windows could not open the device. It may have been disconnected.");

        var nvme = ReadNvme(handle, out var nvmeError);
        token.ThrowIfCancellationRequested();
        if (nvme is not null) return nvme;

        // 2. For SATA/HDD/SSD (internal and USB-to-SATA bridges): try elevated SMART attribute pass-through.
        var ata = ReadAtaSmart(path);
        token.ThrowIfCancellationRequested();
        if (ata is not null) return ata;

        // 3. Best-effort temperature via StorageDeviceTemperatureProperty (works on some non-admin drivers).
        var temp = ReadStorageTemperature(handle);
        token.ThrowIfCancellationRequested();

        // 4. Fallback: Windows boolean failure prediction.
        var prediction = new byte[sizeof(uint) + LogLength];
        if (DeviceIoControl(handle, PredictStorageFailure, null, 0, prediction, prediction.Length,
                out var returned, IntPtr.Zero))
        {
            token.ThrowIfCancellationRequested();
            if (returned < prediction.Length)
                return Unavailable("Windows returned incomplete SMART data.");
            var warning = BinaryPrimitives.ReadUInt32LittleEndian(prediction) != 0;
            var tempPart = temp is int t ? $"Temperature {t} °C. " : "";
            var detail = warning
                ? $"{tempPart}The device reported a predicted failure."
                : $"{tempPart}No predicted failure reported. Run as Administrator for full SATA SMART attributes (reallocated/pending sectors & temperature).";
            return new(warning ? DriveHealthState.Warning : DriveHealthState.NoWarning,
                "Windows SMART failure prediction", detail, TemperatureCelsius: temp);
        }

        var smartError = Marshal.GetLastWin32Error();
        token.ThrowIfCancellationRequested();
        if (temp is int fallbackTemp)
            return new(DriveHealthState.NoWarning, "Windows storage temperature",
                $"Temperature {fallbackTemp} °C. Full SATA SMART attributes require Administrator privileges.",
                TemperatureCelsius: fallbackTemp);
        return Unavailable(nvmeError == 5 || smartError == 5
            ? "Windows denied access to health telemetry. Run as Administrator for full SMART data."
            : "The device, driver, or enclosure did not return usable SMART or NVMe data.");
    }

    private static int? ReadStorageTemperature(SafeFileHandle handle)
    {
        try
        {
            var query = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(query, StorageDeviceTemperatureProperty);
            var response = new byte[4096];
            if (!DeviceIoControl(handle, QueryStorageProperty, query, query.Length, response, response.Length,
                    out var returned, IntPtr.Zero) || returned < 28)
                return null;
            // STORAGE_TEMPERATURE_DATA_DESCRIPTOR: Version(4), Size(4), Crit(2), Warn(2), InfoCount(2) at offset 12,
            // Reserved0(2), Reserved1(8), TemperatureInfo[0] at offset 24 (Index(2), Temperature(2) at offset 26).
            var infoCount = BinaryPrimitives.ReadUInt16LittleEndian(response.AsSpan(12));
            if (infoCount == 0) return null;
            var tempShort = BinaryPrimitives.ReadInt16LittleEndian(response.AsSpan(26));
            return tempShort is > -40 and < 120 ? tempShort : null;
        }
        catch { return null; }
    }

    private static DriveHealthReading? ReadAtaSmart(string path)
    {
        try
        {
            using var rwHandle = CreateFileW(path, GenericReadWrite, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (rwHandle.IsInvalid) return null;

            var smartData = TryReadAtaPassThrough(rwHandle) ?? TryReadSatSmartPassThrough(rwHandle);
            if (smartData is null) return null;

            return ParseAtaSmartAttributes(smartData.Value.Data, smartData.Value.Source);
        }
        catch { return null; }
    }

    private static (byte[] Data, string Source)? TryReadAtaPassThrough(SafeFileHandle rwHandle)
    {
        // ATA_PASS_THROUGH_EX layout: 48 bytes on x64 (8-byte DataBufferOffset at 24, CurrentTaskFile at 40),
        // 40 bytes on x86 (4-byte DataBufferOffset at 20, CurrentTaskFile at 32).
        bool is64 = IntPtr.Size == 8;
        int headerSize = is64 ? 48 : 40;
        int dataBufferOffsetPos = is64 ? 24 : 20;
        int currentTaskFilePos = is64 ? 40 : 32;

        var buffer = new byte[headerSize + LogLength];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer, (ushort)headerSize);  // Length
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(2), 0x02);      // ATA_FLAGS_DATA_IN
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8), LogLength); // DataTransferLength
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(12), 5);        // TimeOutValue (s)
        if (is64)
            BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(dataBufferOffsetPos), (ulong)headerSize);
        else
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(dataBufferOffsetPos), (uint)headerSize);

        // CurrentTaskFile (8 bytes): SMART READ DATA
        buffer[currentTaskFilePos + 0] = 0xD0; // Features: SMART_READ_DATA
        buffer[currentTaskFilePos + 1] = 1;    // SectorCount
        buffer[currentTaskFilePos + 3] = 0x4F; // CylLow
        buffer[currentTaskFilePos + 4] = 0xC2; // CylHigh
        buffer[currentTaskFilePos + 5] = 0xA0; // Device/Head
        buffer[currentTaskFilePos + 6] = 0xB0; // Command: SMART

        if (!DeviceIoControl(rwHandle, IoctlAtaPassThrough, buffer, buffer.Length, buffer, buffer.Length,
                out var returned, IntPtr.Zero) || returned < headerSize + 362)
            return null;

        var data = new byte[LogLength];
        Buffer.BlockCopy(buffer, headerSize, data, 0, Math.Min(LogLength, returned - headerSize));
        return (data, "ATA SMART Attributes");
    }

    private static (byte[] Data, string Source)? TryReadSatSmartPassThrough(SafeFileHandle rwHandle)
    {
        // SCSI-to-ATA Translation (SAT) 16-byte CDB (0x85) for USB-to-SATA bridges/enclosures.
        var data = new byte[LogLength];
        var dataPin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var sptd = new ScsiPassThroughDirectWithSense
            {
                Spt = new ScsiPassThroughDirect
                {
                    Length = (ushort)Marshal.SizeOf<ScsiPassThroughDirect>(),
                    PathId = 0,
                    TargetId = 0,
                    Lun = 0,
                    CdbLength = 16,
                    SenseInfoLength = 32,
                    DataIn = 1, // SCSI_IOCTL_DATA_IN
                    DataTransferLength = LogLength,
                    TimeOutValue = 5,
                    DataBuffer = dataPin.AddrOfPinnedObject(),
                    SenseInfoOffset = (uint)Marshal.OffsetOf<ScsiPassThroughDirectWithSense>(nameof(ScsiPassThroughDirectWithSense.Sense)),
                    Cdb = new byte[16]
                },
                Sense = new byte[32]
            };

            // SAT ATA PASS-THROUGH (16): PIO Data-In (protocol 4 << 1 = 0x08), T_DIR=1, T_LENGTH=2 (sector count)
            sptd.Spt.Cdb[0] = 0x85; // ATA PASS-THROUGH (16)
            sptd.Spt.Cdb[1] = 0x08; // Protocol: PIO Data-In
            sptd.Spt.Cdb[2] = 0x0E; // OffLine=0, CkCond=0, T_Dir=1 (from device), ByteBlock=1, T_Length=2
            sptd.Spt.Cdb[4] = 0xD0; // Features low: SMART_READ_DATA
            sptd.Spt.Cdb[6] = 0x01; // Sector count low: 1
            sptd.Spt.Cdb[10] = 0x4F; // LBA Mid low (CylLow)
            sptd.Spt.Cdb[12] = 0xC2; // LBA High low (CylHigh)
            sptd.Spt.Cdb[13] = 0xA0; // Device
            sptd.Spt.Cdb[14] = 0xB0; // Command: SMART

            var size = Marshal.SizeOf<ScsiPassThroughDirectWithSense>();
            var nativePtr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(sptd, nativePtr, false);
                if (!DeviceIoControlPtr(rwHandle, IoctlScsiPassThroughDirect, nativePtr, size, nativePtr, size,
                        out _, IntPtr.Zero))
                    return null;
                var result = Marshal.PtrToStructure<ScsiPassThroughDirectWithSense>(nativePtr);
                if (result.Spt.ScsiStatus != 0)
                    return null;
                // Sanity check: at least one valid SMART attribute ID should exist.
                bool hasAttr = false;
                for (int i = 2; i + 12 <= 362; i += 12)
                    if (data[i] != 0) { hasAttr = true; break; }
                return hasAttr ? (data, "USB/SAT SMART Attributes") : null;
            }
            finally
            {
                Marshal.FreeHGlobal(nativePtr);
            }
        }
        finally
        {
            dataPin.Free();
        }
    }

    private static DriveHealthReading ParseAtaSmartAttributes(byte[] smart, string source)
    {
        int? tempC = null;
        ulong reallocated = 0, pending = 0, uncorrectable = 0, powerOnHours = 0;
        for (int i = 2; i + 12 <= 362; i += 12)
        {
            var id = smart[i];
            if (id == 0) continue;
            var raw = BinaryPrimitives.ReadUInt32LittleEndian(smart.AsSpan(i + 5, 4));
            switch (id)
            {
                case 0x05: reallocated = raw; break;
                case 0x09: powerOnHours = raw; break;
                case 0xBE:
                case 0xC2:
                    var t = (int)smart[i + 5];
                    if (t is > 0 and < 100) tempC = t;
                    break;
                case 0xC5: pending = raw; break;
                case 0xC6: uncorrectable = raw; break;
            }
        }

        var warnings = new List<string>();
        if (reallocated > 0) warnings.Add($"Reallocated sectors: {reallocated:N0}.");
        if (pending > 0) warnings.Add($"Current pending sectors: {pending:N0}.");
        if (uncorrectable > 0) warnings.Add($"Uncorrectable sectors: {uncorrectable:N0}.");
        if (tempC >= 55) warnings.Add($"Temperature {tempC} °C is elevated.");

        var summary = new List<string>();
        if (tempC is int tc) summary.Add($"Temp {tc} °C");
        summary.Add($"Power-on {powerOnHours:N0} h");
        summary.Add($"Reallocated {reallocated:N0}");
        summary.Add($"Pending {pending:N0}");
        summary.Add($"Uncorrectable {uncorrectable:N0}");

        var state = warnings.Count > 0 ? DriveHealthState.Warning : DriveHealthState.NoWarning;
        var detail = warnings.Count > 0
            ? string.Join(" ", warnings) + " (" + string.Join(" · ", summary) + ")"
            : "No SMART warning. " + string.Join(" · ", summary);
        var ata = new AtaSmartMetrics(tempC, powerOnHours, reallocated, pending, uncorrectable);
        return new(state, source, detail, Ata: ata, TemperatureCelsius: tempC);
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
            "NVMe SMART / Health log",warnings.Count==0?"No warning reported.":string.Join(" ",warnings),metrics,
            TemperatureCelsius: metrics.TemperatureCelsius);
    }

    private static DriveHealthReading Unavailable(string reason) =>
        new(DriveHealthState.Unavailable, string.Empty, reason);

    [StructLayout(LayoutKind.Sequential)]
    private struct ScsiPassThroughDirect
    {
        public ushort Length;
        public byte ScsiStatus;
        public byte PathId;
        public byte TargetId;
        public byte Lun;
        public byte CdbLength;
        public byte SenseInfoLength;
        public byte DataIn;
        public uint DataTransferLength;
        public uint TimeOutValue;
        public IntPtr DataBuffer;
        public uint SenseInfoOffset;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] Cdb;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScsiPassThroughDirectWithSense
    {
        public ScsiPassThroughDirect Spt;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] Sense;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint controlCode, [In] byte[]? input,
        int inputLength, [Out] byte[] output, int outputLength, out int bytesReturned, IntPtr overlapped);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlPtr(SafeFileHandle handle, uint controlCode, IntPtr input,
        int inputLength, IntPtr output, int outputLength, out int bytesReturned, IntPtr overlapped);
}
