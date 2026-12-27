using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace SmartDiskHub.Infrastructure.SafeDelete;

/// <summary>
/// Determines whether a target path's volume reliably supports the Windows Recycle Bin.
/// Does NOT rely on SHQueryRecycleBin alone (which only reports size/count, not support).
/// </summary>
public interface IRecycleBinProbe
{
    bool IsAvailable(string path, out string reason);
}

/// <summary>
/// Production Windows Recycle Bin availability probe inspecting path kind,
/// DriveInfo.DriveType, filesystem format, and per-volume/policy NukeOnDelete settings.
/// </summary>
public sealed class WindowsRecycleBinProbe : IRecycleBinProbe
{
    public bool IsAvailable(string path, out string reason)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            reason = "Path is empty.";
            return false;
        }

        var normalized = StripExtendedLengthPrefix(path.Trim());

        if (IsUncPath(normalized))
        {
            reason = "Network UNC paths do not support the Recycle Bin.";
            return false;
        }

        var root = Path.GetPathRoot(normalized);
        if (string.IsNullOrWhiteSpace(root))
        {
            reason = "Could not determine the volume root for this path.";
            return false;
        }

        DriveInfo drive;
        try
        {
            drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                reason = $"Drive '{root}' is not ready.";
                return false;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            reason = $"Could not inspect drive '{root}': {ex.Message}";
            return false;
        }

        switch (drive.DriveType)
        {
            case DriveType.Network:
                reason = $"Drive '{root}' is a network drive and does not support the Recycle Bin.";
                return false;
            case DriveType.Removable:
                reason = $"Drive '{root}' is removable media ({drive.DriveFormat}) and does not reliably support the Recycle Bin.";
                return false;
            case DriveType.CDRom:
            case DriveType.Ram:
            case DriveType.Unknown:
            case DriveType.NoRootDirectory:
                reason = $"Drive '{root}' (type: {drive.DriveType}) does not support the Recycle Bin.";
                return false;
        }

        var format = drive.DriveFormat;
        if (!string.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(format, "ReFS", StringComparison.OrdinalIgnoreCase))
        {
            reason = $"Filesystem '{format}' on '{root}' does not support the Windows Recycle Bin.";
            return false;
        }

        if (IsDisabledByPolicy())
        {
            reason = "Recycle Bin is disabled by Windows policy (NoRecycleFiles).";
            return false;
        }

        if (IsNukeOnDeleteEnabledForVolume(root))
        {
            reason = $"Recycle Bin is disabled for volume '{root}' (NukeOnDelete is enabled).";
            return false;
        }

        reason = "Recycle Bin is available.";
        return true;
    }

    internal static string StripExtendedLengthPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[@"\\?\UNC\".Length..];
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path[@"\\?\".Length..];
        return path;
    }

    internal static string ToExtendedLengthPath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            return @"\\?\UNC\" + path[2..];
        return @"\\?\" + path;
    }

    internal static string ToExtendedLengthPathIfLong(string path) =>
        path.Length >= 248 ? ToExtendedLengthPath(path) : path;

    private static bool IsUncPath(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) &&
        !path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
        !path.StartsWith(@"\\.\", StringComparison.Ordinal);

    private static bool IsDisabledByPolicy()
    {
        try
        {
            using var hkcu = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer");
            if (hkcu?.GetValue("NoRecycleFiles") is int userVal && userVal == 1)
                return true;

            using var hklm = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer");
            if (hklm?.GetValue("NoRecycleFiles") is int machineVal && machineVal == 1)
                return true;
        }
        catch
        {
            // Ignore registry access failures; IFileOperation progress sink provides a runtime backstop.
        }
        return false;
    }

    private static bool IsNukeOnDeleteEnabledForVolume(string rootPath)
    {
        try
        {
            var normalizedRoot = rootPath.EndsWith('\\') ? rootPath : rootPath + "\\";
            var volumeName = new StringBuilder(64);
            if (!GetVolumeNameForVolumeMountPointW(normalizedRoot, volumeName, volumeName.Capacity))
                return false;

            var text = volumeName.ToString();
            var start = text.IndexOf('{');
            var end = text.IndexOf('}');
            if (start < 0 || end <= start)
                return false;

            var volumeGuid = text[start..(end + 1)];
            using var key = Registry.CurrentUser.OpenSubKey(
                $@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\{volumeGuid}");
            if (key?.GetValue("NukeOnDelete") is int nuke && nuke == 1)
                return true;
        }
        catch
        {
            // Ignore registry access failures; IFileOperation progress sink provides a runtime backstop.
        }
        return false;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(
        string lpszVolumeMountPoint,
        [Out] StringBuilder lpszVolumeName,
        int cchBufferLength);
}
