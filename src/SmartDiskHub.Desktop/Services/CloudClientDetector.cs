using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace SmartDiskHub.Desktop.Services;

public sealed record DetectedCloudClient(
    string Provider,
    string DisplayName,
    string? LocalFolder,
    bool IsConnected,
    string StatusLabel,
    bool IsManual = false,
    string? DownloadUrl = null);

/// <summary>
/// Phase 2 design stub: pluggable cloud backup target (Microsoft Graph, Google Drive API, rclone bridge).
/// Not yet implemented; tokens will be stored with DPAPI, with chunked uploads, resume, and versioning.
/// </summary>
public interface IBackupTarget
{
    string ProviderId { get; }
    string DisplayName { get; }
    Task<bool> IsAuthenticatedAsync(CancellationToken cancellationToken);
    Task AuthenticateAsync(CancellationToken cancellationToken);
    Task UploadFileAsync(string localPath, string remoteRelativePath, IProgress<double>? progress, CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> ListRemoteVersionsAsync(string remoteRelativePath, CancellationToken cancellationToken);
}

/// <summary>
/// Phase 1: Detects installed local sync clients (OneDrive, Google Drive for Desktop, Dropbox, rclone)
/// and merges user-linked local sync folders persisted in LocalStateStore.
/// </summary>
public static class CloudClientDetector
{
    public static IReadOnlyList<DetectedCloudClient> DetectAll(IReadOnlyDictionary<string, string>? manualLinks = null)
    {
        var list = new List<DetectedCloudClient>();
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // 1. OneDrive
        string? oneDrive = TryManual(manualLinks, "OneDrive", out var odManual);
        if (oneDrive is null)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive");
                oneDrive = key?.GetValue("UserFolder") as string;
            }
            catch { }
            if (string.IsNullOrWhiteSpace(oneDrive))
                oneDrive = Environment.GetEnvironmentVariable("OneDrive");
            if (string.IsNullOrWhiteSpace(oneDrive))
                oneDrive = Path.Combine(userProfile, "OneDrive");
        }
        var odOk = !string.IsNullOrWhiteSpace(oneDrive) && Directory.Exists(oneDrive);
        list.Add(new("OneDrive", "OneDrive", odOk ? oneDrive : null, odOk, odOk ? "connected" : "connect",
            odManual, "https://www.microsoft.com/en-us/microsoft-365/onedrive/download"));

        // 2. Google Drive for Desktop (checks virtual mount, My Drive, user folder, manual link)
        string? gDrive = TryManual(manualLinks, "GoogleDrive", out var gdManual);
        if (gDrive is null)
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady) continue;
                    var candidate = Path.Combine(drive.RootDirectory.FullName, "My Drive");
                    if (Directory.Exists(candidate)) { gDrive = candidate; break; }
                    if (drive.VolumeLabel.Contains("Google Drive", StringComparison.OrdinalIgnoreCase))
                    {
                        gDrive = drive.RootDirectory.FullName;
                        break;
                    }
                }
                catch { }
            }
            if (gDrive is null)
            {
                var homeGDrive = Path.Combine(userProfile, "Google Drive");
                if (Directory.Exists(homeGDrive)) gDrive = homeGDrive;
            }
        }
        var gdOk = !string.IsNullOrWhiteSpace(gDrive) && Directory.Exists(gDrive);
        list.Add(new("GoogleDrive", "Google Drive", gdOk ? gDrive : null, gdOk, gdOk ? "connected" : "connect",
            gdManual, "https://www.google.com/drive/download/"));

        // 3. Dropbox info.json + standard folder + manual link
        string? dropbox = TryManual(manualLinks, "Dropbox", out var dbManual);
        if (dropbox is null)
        {
            try
            {
                var infoPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dropbox", "info.json");
                if (!File.Exists(infoPath))
                    infoPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Dropbox", "info.json");
                if (File.Exists(infoPath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(infoPath));
                    if (doc.RootElement.TryGetProperty("personal", out var p) && p.TryGetProperty("path", out var pathProp))
                        dropbox = pathProp.GetString();
                    else if (doc.RootElement.TryGetProperty("business", out var b) && b.TryGetProperty("path", out var bPath))
                        dropbox = bPath.GetString();
                }
            }
            catch { }
            if (dropbox is null)
            {
                var homeDb = Path.Combine(userProfile, "Dropbox");
                if (Directory.Exists(homeDb)) dropbox = homeDb;
            }
        }
        var dbOk = !string.IsNullOrWhiteSpace(dropbox) && Directory.Exists(dropbox);
        list.Add(new("Dropbox", "Dropbox", dbOk ? dropbox : null, dbOk, dbOk ? "connected" : "connect",
            dbManual, "https://www.dropbox.com/install"));

        // 4. S3 / WebDAV (rclone binary or manual folder)
        string? rclonePath = TryManual(manualLinks, "Rclone", out var rcManual);
        if (rclonePath is null) rclonePath = FindOnPath("rclone.exe");
        var rcOk = !string.IsNullOrWhiteSpace(rclonePath) && (File.Exists(rclonePath) || Directory.Exists(rclonePath));
        list.Add(new("Rclone", "S3 / WebDAV", rcOk ? rclonePath : null, rcOk, rcOk ? "ready" : "via rclone",
            rcManual, "https://rclone.org/downloads/"));

        return list;
    }

    private static string? TryManual(IReadOnlyDictionary<string, string>? manualLinks, string provider, out bool isManual)
    {
        isManual = false;
        if (manualLinks is null || !manualLinks.TryGetValue(provider, out var path) || string.IsNullOrWhiteSpace(path))
            return null;
        if (Directory.Exists(path) || File.Exists(path))
        {
            isManual = true;
            return path;
        }
        return null;
    }

    private static string? FindOnPath(string exeName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }
}
