using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SmartDiskHub.Desktop.Services;

/// <summary>
/// Thread-safe rolling file logger (5 MB × 3 files) with strict path and account-name redaction.
/// </summary>
public sealed partial class AppLogService
{
    private const long MaxBytes = 5L * 1024 * 1024;
    private const int MaxFiles = 3;
    private readonly string _logPath;
    private readonly object _gate = new();

    private static readonly string UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string UserName = Environment.UserName;

    public string LogDirectory => Path.GetDirectoryName(_logPath) ?? "";
    public string ActiveLogPath => _logPath;

    public AppLogService(string logDirectory)
    {
        Directory.CreateDirectory(logDirectory);
        _logPath = Path.Combine(logDirectory, "app.log");
    }

    public void Info(string category, string message) => Write("INF", category, message);
    public void Warn(string category, string message) => Write("WRN", category, message);
    public void Error(string category, Exception ex) => Write("ERR", category, ex.ToString());
    public void Error(string category, string message) => Write("ERR", category, message);

    /// <summary>
    /// Redacts a file path as: "&lt;drive root&gt;\…\&lt;first 8 hex chars of SHA-256 of full path&gt;.&lt;extension&gt;".
    /// </summary>
    public static string RedactPath(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return "";
        var root = Path.GetPathRoot(fullPath) ?? "";
        var ext = Path.GetExtension(fullPath);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath)))[..8].ToLowerInvariant();
        return string.IsNullOrEmpty(root)
            ? $@"…\{hash}{ext}"
            : $@"{root.TrimEnd('\\')}\…\{hash}{ext}";
    }

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var redacted = text;
        if (!string.IsNullOrEmpty(UserProfile))
            redacted = redacted.Replace(UserProfile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);

        // Redact any remaining drive-letter paths (e.g. D:\Secret\file.txt -> D:\…\<8hex>.txt)
        redacted = Regex.Replace(
            redacted,
            @"[A-Za-z]:\\(?:[^\\/:*?""<>|\r\n]+\\)*[^\\/:*?""<>|\r\n\s]+",
            m => RedactPath(m.Value));

        if (!string.IsNullOrEmpty(UserName) && UserName.Length >= 2)
            redacted = Regex.Replace(redacted, $@"\b{Regex.Escape(UserName)}\b", "<user>", RegexOptions.IgnoreCase);

        return redacted;
    }

    private void Write(string level, string category, string message)
    {
        try
        {
            lock (_gate)
            {
                RotateIfNeeded();
                var line = $"{DateTimeOffset.Now:O} [{level}] [{category}] {Redact(message)}{Environment.NewLine}";
                File.AppendAllText(_logPath, line);
            }
        }
        catch
        {
            // Never throw out of diagnostic logging
        }
    }

    private void RotateIfNeeded()
    {
        var fi = new FileInfo(_logPath);
        if (!fi.Exists || fi.Length < MaxBytes) return;

        for (int i = MaxFiles - 1; i >= 1; i--)
        {
            var src = i == 1 ? _logPath : $"{_logPath}.{i - 1}";
            var dst = $"{_logPath}.{i}";
            if (File.Exists(dst)) File.Delete(dst);
            if (File.Exists(src)) File.Move(src, dst);
        }
    }
}
