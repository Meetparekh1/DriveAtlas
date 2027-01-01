using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SmartDiskHub.Infrastructure;

/// <summary>
/// Queries Windows storage APIs (IOCTL_STORAGE_QUERY_PROPERTY and GetFileInformationByHandle)
/// for safe parallel-reader selection and filesystem-aware hash-cache keying.
/// </summary>
public static class WindowsStorageTopology
{
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const int StorageDeviceProperty = 0;
    private const int StorageDeviceSeekPenaltyProperty = 7;
    private const int PropertyStandardQuery = 0;
    private const int BusTypeUsb = 7;

    // Keyed strictly by Volume GUID (\\?\Volume{...}\) — never by reusable drive letters (E:\, G:\).
    private static readonly ConcurrentDictionary<string, (string FsName, uint Serial)> VolumeInfoCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Clears the cached volume filesystem/serial metadata (call on hot-plug or drive refresh).
    /// </summary>
    public static void ClearVolumeInfoCache() => VolumeInfoCache.Clear();

    /// <summary>
    /// Allows >1 concurrent reader ONLY when the underlying device reports no seek penalty
    /// (StorageDeviceSeekPenaltyProperty = false) AND its bus type is not USB (STORAGE_BUS_TYPE != BusTypeUsb).
    /// Unknown or ambiguous devices return false (1 reader).
    /// </summary>
    public static bool CanParallelRead(string volumeOrDrivePath)
    {
        if (string.IsNullOrWhiteSpace(volumeOrDrivePath)) return false;

        var devicePath = NormalizeDevicePath(volumeOrDrivePath);
        if (devicePath is null) return false;

        using var handle = CreateFileW(
            devicePath,
            0,
            FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero,
            FileMode.Open,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid) return false;

        if (!TryQuerySeekPenalty(handle, out var incursSeekPenalty) || incursSeekPenalty)
            return false;

        if (!TryQueryBusType(handle, out var busType) || busType == BusTypeUsb || busType <= 0)
            return false;

        return true;
    }

    public static int GetRecommendedReaderCount(string volumeOrDrivePath, string performanceMode)
    {
        if (string.Equals(performanceMode, "Low", StringComparison.OrdinalIgnoreCase))
            return 1;

        if (!CanParallelRead(volumeOrDrivePath))
            return 1;

        var cores = Math.Max(1, Environment.ProcessorCount);
        return string.Equals(performanceMode, "High", StringComparison.OrdinalIgnoreCase)
            ? Math.Clamp(cores, 1, 8)
            : Math.Clamp(cores / 2, 1, 4);
    }

    public static (string FsName, uint Serial) GetVolumeInfo(string? mountPointOrPath)
    {
        if (string.IsNullOrWhiteSpace(mountPointOrPath)) return ("", 0);
        var root = Path.GetPathRoot(mountPointOrPath);
        if (string.IsNullOrWhiteSpace(root)) return ("", 0);
        if (!root.EndsWith('\\')) root += '\\';

        // If already a Volume GUID path, it is safe to cache by GUID.
        if (root.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
        {
            return VolumeInfoCache.GetOrAdd(root, static r => QueryVolumeInfo(r));
        }

        // For drive letters (which Windows reuses across swapped external drives), resolve the
        // current Volume GUID so Drive X's metadata is never returned for Drive Z on the same letter.
        var guidBuf = new StringBuilder(128);
        if (GetVolumeNameForVolumeMountPointW(root, guidBuf, guidBuf.Capacity))
        {
            var volumeGuid = guidBuf.ToString();
            if (!string.IsNullOrWhiteSpace(volumeGuid))
                return VolumeInfoCache.GetOrAdd(volumeGuid, static g => QueryVolumeInfo(g));
        }

        // Fallback: query directly without caching by drive letter.
        return QueryVolumeInfo(root);
    }

    private static (string FsName, uint Serial) QueryVolumeInfo(string root)
    {
        var fs = new StringBuilder(64);
        var vol = new StringBuilder(261);
        if (GetVolumeInformationW(root, vol, vol.Capacity, out var serial, out _, out _, fs, fs.Capacity))
            return (fs.ToString(), serial);
        return ("", 0u);
    }

    public static bool TryGetHashCacheIdentity(
        SafeFileHandle fileHandle,
        string? mountPointOrPath,
        string relativePath,
        out uint volumeSerial,
        out string cacheKey,
        out bool usesStableFileId)
    {
        var (fsName, cachedSerial) = GetVolumeInfo(mountPointOrPath);
        usesStableFileId = fsName.Equals("NTFS", StringComparison.OrdinalIgnoreCase)
                        || fsName.Equals("ReFS", StringComparison.OrdinalIgnoreCase);

        if (GetFileInformationByHandle(fileHandle, out var info))
        {
            volumeSerial = info.VolumeSerialNumber != 0 ? info.VolumeSerialNumber : cachedSerial;
            if (usesStableFileId)
            {
                var fileId = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
                if (fileId != 0)
                {
                    cacheKey = $"fid:{fileId:X16}";
                    return volumeSerial != 0;
                }
                usesStableFileId = false;
            }
        }
        else
        {
            volumeSerial = cachedSerial;
            usesStableFileId = false;
        }

        cacheKey = $"path:{relativePath.Replace('\\', '/').ToLowerInvariant()}";
        return volumeSerial != 0;
    }

    private static string? NormalizeDevicePath(string path)
    {
        var trimmed = path.Trim().TrimEnd('\\', '/');
        if (trimmed.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        if (trimmed.Length >= 2 && trimmed[1] == ':')
            return $@"\\.\{trimmed[..2]}";
        return null;
    }

    private static bool TryQuerySeekPenalty(SafeFileHandle handle, out bool incursSeekPenalty)
    {
        incursSeekPenalty = true;
        var query = new StoragePropertyQuery
        {
            PropertyId = StorageDeviceSeekPenaltyProperty,
            QueryType = PropertyStandardQuery
        };
        var outBuf = new byte[16];
        if (!DeviceIoControl(handle, IoctlStorageQueryProperty, ref query, Marshal.SizeOf<StoragePropertyQuery>(),
                outBuf, outBuf.Length, out var bytesReturned, IntPtr.Zero) || bytesReturned < 12)
            return false;

        incursSeekPenalty = outBuf[8] != 0;
        return true;
    }

    private static bool TryQueryBusType(SafeFileHandle handle, out int busType)
    {
        busType = 0;
        var query = new StoragePropertyQuery
        {
            PropertyId = StorageDeviceProperty,
            QueryType = PropertyStandardQuery
        };
        var outBuf = new byte[1024];
        if (!DeviceIoControl(handle, IoctlStorageQueryProperty, ref query, Marshal.SizeOf<StoragePropertyQuery>(),
                outBuf, outBuf.Length, out var bytesReturned, IntPtr.Zero) || bytesReturned < 32)
            return false;

        // STORAGE_DEVICE_DESCRIPTOR.BusType is at byte offset 28 (4-byte enum)
        busType = BitConverter.ToInt32(outBuf, 28);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public int PropertyId;
        public int QueryType;
        public byte AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        FileShare dwShareMode,
        IntPtr lpSecurityAttributes,
        FileMode dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref StoragePropertyQuery lpInBuffer,
        int nInBufferSize,
        [Out] byte[] lpOutBuffer,
        int nOutBufferSize,
        out int lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(
        string lpszVolumeMountPoint,
        StringBuilder lpszVolumeName,
        int cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(
        string lpRootPathName,
        StringBuilder lpVolumeNameBuffer,
        int nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        StringBuilder lpFileSystemNameBuffer,
        int nFileSystemNameSize);
}
