using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace SmartDiskHub.Desktop.Services;

/// <summary>
/// Exports a redacted diagnostic zip to the Desktop (logs, version, OS info, sanitized settings)
/// and builds prefilled GitHub feedback URLs. Never uploads anything automatically.
/// </summary>
public static class DiagnosticReportService
{
    public const string GitHubRepoIssuesUrl = "https://github.com/smartdiskhub/smart-disk-hub/issues/new";

    public static string GetAppVersion()
    {
        var attr = typeof(DiagnosticReportService).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        return attr?.InformationalVersion ?? "0.9.0-beta.1";
    }

    public static string SaveDiagnosticReport(string outputDirectory, string logDirectory, LocalAppSettings settings)
    {
        Directory.CreateDirectory(outputDirectory);
        var zipName = $"SmartDiskHub-Diagnostic-{DateTime.Now:yyyyMMdd-HHmmss}.zip";
        var zipPath = Path.Combine(outputDirectory, zipName);
        if (File.Exists(zipPath)) File.Delete(zipPath);

        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);

        // 1. System info
        var sysInfo = new StringBuilder();
        sysInfo.AppendLine($"App Version: {GetAppVersion()}");
        sysInfo.AppendLine($"OS Version: {Environment.OSVersion}");
        sysInfo.AppendLine($"64-Bit OS: {Environment.Is64BitOperatingSystem}");
        sysInfo.AppendLine($".NET Runtime: {Environment.Version}");
        sysInfo.AppendLine($"Processors: {Environment.ProcessorCount}");
        sysInfo.AppendLine($"Total RAM (MB): {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024)}");
        sysInfo.AppendLine($"Generated UTC: {DateTimeOffset.UtcNow:O}");
        WriteEntry(archive, "system-info.txt", AppLogService.Redact(sysInfo.ToString()));

        // 2. Sanitized settings (strip paths & PIN hash/salt)
        var sanitized = settings with
        {
            BackgroundImage = string.IsNullOrWhiteSpace(settings.BackgroundImage)
                ? null
                : AppLogService.RedactPath(settings.BackgroundImage),
            PasswordHash = string.IsNullOrEmpty(settings.PasswordHash) ? null : "<redacted>",
            Salt = string.IsNullOrEmpty(settings.Salt) ? null : "<redacted>",
            ExcludedFolders = settings.ExcludedFolders?.Select(AppLogService.RedactPath).ToArray()
        };

        var settingsJson = JsonSerializer.Serialize(sanitized, new JsonSerializerOptions { WriteIndented = true });
        WriteEntry(archive, "settings-redacted.json", AppLogService.Redact(settingsJson));

        // 3. Logs (re-sanitized before zipping, including non-rotating first-error session log)
        if (Directory.Exists(logDirectory))
        {
            var logFiles = Directory.GetFiles(logDirectory, "app.log*")
                .Concat(Directory.GetFiles(logDirectory, AppLogService.FirstErrorFileName))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var logFile in logFiles)
            {
                try
                {
                    var content = File.ReadAllText(logFile);
                    WriteEntry(archive, $"logs/{Path.GetFileName(logFile)}", AppLogService.Redact(content));
                }
                catch { }
            }
        }

        return zipPath;
    }

    public static string BuildGitHubIssueUrl(string whatHappened, string expected, string? optionalEmail)
    {
        var title = Uri.EscapeDataString($"[Beta Feedback {GetAppVersion()}] Issue report");
        var bodyText = new StringBuilder();
        bodyText.AppendLine($"**Version:** {GetAppVersion()}");
        bodyText.AppendLine($"**OS:** {Environment.OSVersion}");
        bodyText.AppendLine();
        bodyText.AppendLine("**What happened:**");
        bodyText.AppendLine(string.IsNullOrWhiteSpace(whatHappened) ? "(describe here)" : whatHappened.Trim());
        bodyText.AppendLine();
        bodyText.AppendLine("**Expected behavior:**");
        bodyText.AppendLine(string.IsNullOrWhiteSpace(expected) ? "(describe here)" : expected.Trim());
        if (!string.IsNullOrWhiteSpace(optionalEmail))
        {
            bodyText.AppendLine();
            bodyText.AppendLine($"**Contact:** {optionalEmail.Trim()}");
        }
        bodyText.AppendLine();
        bodyText.AppendLine("_(If you saved a diagnostic report zip to your Desktop, please drag and drop it here.)_");

        var body = Uri.EscapeDataString(bodyText.ToString());
        return $"{GitHubRepoIssuesUrl}?title={title}&body={body}";
    }

    private static void WriteEntry(ZipArchive archive, string entryName, string text)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, Encoding.UTF8);
        writer.Write(text);
    }
}
