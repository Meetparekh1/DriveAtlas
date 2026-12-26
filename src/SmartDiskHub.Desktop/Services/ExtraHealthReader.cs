using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SmartDiskHub.Desktop.Services;

public sealed record ExtraNvmeMetrics(long? UnsafeShutdowns, long? DataWrittenBytes);

/// <summary>
/// Safe query-only NVMe SMART log reader for additional v2 metrics not yet exposed on Domain NvmeHealthMetrics
/// (UnsafeShutdowns at offset 144 and DataUnitsWritten at offset 48).
/// </summary>
public static class ExtraHealthReader
{
    private const uint QueryStorageProperty = 0x002D1400;
    private const uint StorageAdapterProtocolSpecificProperty = 49;
    private const uint ProtocolTypeNvme = 3;
    private const uint NvmeDataTypeLogPage = 2;
    private const uint NvmeSmartHealthLog = 2;
    private const int QueryHeaderLength = 8;
    private const int ProtocolHeaderLength = 40;
    private const int DescriptorLength = QueryHeaderLength + ProtocolHeaderLength;
    private const int LogLength = 512;

    public static ExtraNvmeMetrics Read(string devicePath)
    {
        if (!devicePath.StartsWith(@"\\.\PHYSICALDRIVE", StringComparison.OrdinalIgnoreCase))
            return new(null, null);

        try
        {
            using var handle = CreateFileW(devicePath, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (handle.IsInvalid) return new(null, null);

            var request = new byte[DescriptorLength + LogLength];
            var response = new byte[request.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(request, StorageAdapterProtocolSpecificProperty);
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(8), ProtocolTypeNvme);
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(12), NvmeDataTypeLogPage);
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(16), NvmeSmartHealthLog);
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(24), ProtocolHeaderLength);
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(28), LogLength);

            if (!DeviceIoControl(handle, QueryStorageProperty, request, request.Length, response, response.Length, out var returned, IntPtr.Zero))
                return new(null, null);
            if (returned < DescriptorLength) return new(null, null);

            var offset = BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(24));
            var length = BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(28));
            var start = QueryHeaderLength + (long)offset;
            if (offset < ProtocolHeaderLength || length < LogLength || start + length > returned)
                return new(null, null);

            var log = response.AsSpan((int)start, LogLength);
            var dataUnitsWritten = BinaryPrimitives.ReadUInt128LittleEndian(log[48..]);
            var unsafeShutdowns = BinaryPrimitives.ReadUInt128LittleEndian(log[144..]);
            // Each NVMe data unit = 1000 * 512 bytes = 512,000 bytes
            var bytesWritten = dataUnitsWritten <= (UInt128)(long.MaxValue / 512_000)
                ? (long)dataUnitsWritten * 512_000L
                : long.MaxValue;
            var shutdowns = unsafeShutdowns <= (UInt128)long.MaxValue ? (long)unsafeShutdowns : long.MaxValue;
            return new(shutdowns, bytesWritten);
        }
        catch
        {
            return new(null, null);
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[]? input, int inputSize, byte[]? output, int outputSize, out int returned, IntPtr overlapped);
}
