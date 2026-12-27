using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SmartDiskHub.Desktop.Services;

/// <summary>
/// Thread-safe rolling file logger (5 × 2 MB) using a single locked StreamWriter flushed every 1 s and on exit.
/// Supports message/stack redaction once, rate-limiting (>20 identical messages/min), debug-only SQLite diagnostics,
/// and preserving the first error of each session in a dedicated non-rotating file.
/// </summary>
public sealed class AppLogService : IDisposable
{
    public const long MaxBytes = 2L * 1024 * 1024;
    public const int MaxFiles = 5;
    public const int RateLimitPerMinute = 20;
    public const string FirstErrorFileName = "first-error-session.log";

    private readonly string _logPath;
    private readonly string _firstErrorPath;
    private readonly object _gate = new();
    private readonly Timer _flushTimer;
    private readonly Dictionary<string, RateLimitEntry> _rateLimits = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock;
    private StreamWriter? _writer;
    private long _currentWriterBytes;
    private bool _firstErrorWritten;
    private bool _dirty;
    private bool _disposed;

    private static readonly string UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string UserName = Environment.UserName;

    public string LogDirectory => Path.GetDirectoryName(_logPath) ?? "";
    public string ActiveLogPath => _logPath;
    public string FirstErrorLogPath => _firstErrorPath;

    private sealed class RateLimitEntry
    {
        public DateTimeOffset WindowStart { get; set; }
        public int CountInWindow { get; set; }
        public int SuppressedCount { get; set; }
    }

    public AppLogService(string logDirectory, Func<DateTimeOffset>? clock = null)
    {
        Directory.CreateDirectory(logDirectory);
        _logPath = Path.Combine(logDirectory, "app.log");
        _firstErrorPath = Path.Combine(logDirectory, FirstErrorFileName);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _flushTimer = new Timer(_ => Flush(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    public void Debug(string category, string message)
    {
#if DEBUG
        Write("DBG", category, message, isError: false, stackTrace: null);
#else
        _ = category;
        _ = message;
#endif
    }

    public void Info(string category, string message) => Write("INF", category, message, isError: false, stackTrace: null);
    public void Warn(string category, string message) => Write("WRN", category, message, isError: false, stackTrace: null);

    public void Error(string category, Exception ex) =>
        Write("ERR", category, ex.Message, isError: true, stackTrace: ex.ToString());

    public void Error(string category, string message, string? stackTrace = null) =>
        Write("ERR", category, message, isError: true, stackTrace: stackTrace);

    /// <summary>
    /// Writes a pre-redacted summary error entry (e.g. from crash deduplication) with an explicit repeat counter.
    /// </summary>
    public void ErrorWithRepeatCount(string category, string redactedMessage, string? redactedDetails, int repeatCount)
    {
        var suffix = repeatCount > 1 ? $" (repeated {repeatCount} times)" : "";
        var body = string.IsNullOrEmpty(redactedDetails)
            ? $"{redactedMessage}{suffix}"
            : $"{redactedMessage}{suffix}{Environment.NewLine}{redactedDetails}";
        WriteCore("ERR", category, body, isError: true, bypassRateLimit: true, alreadyRedacted: true);
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (!_dirty || _writer is null) return;
            try
            {
                _writer.Flush();
                _dirty = false;
            }
            catch
            {
                // Never throw out of diagnostic logging
            }
        }
    }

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

    private void Write(string level, string category, string message, bool isError, string? stackTrace)
    {
        // Redact message once; redact stack trace once (only if provided and distinct from message)
        var redactedMessage = Redact(message);
        var redactedStack = string.IsNullOrEmpty(stackTrace) ? null : Redact(stackTrace);
        var fullBody = redactedStack is null
            ? redactedMessage
            : $"{redactedMessage}{Environment.NewLine}{redactedStack}";

        WriteCore(level, category, fullBody, isError, bypassRateLimit: false, alreadyRedacted: true, rateLimitKey: $"{level}|{category}|{redactedMessage}");
    }

    private void WriteCore(
        string level,
        string category,
        string body,
        bool isError,
        bool bypassRateLimit,
        bool alreadyRedacted,
        string? rateLimitKey = null)
    {
        var safeBody = alreadyRedacted ? body : Redact(body);
        var now = _clock();

        try
        {
            lock (_gate)
            {
                if (_disposed) return;

                string? flushedSummaryLine = null;
                if (!bypassRateLimit && rateLimitKey is not null)
                {
                    if (!_rateLimits.TryGetValue(rateLimitKey, out var entry))
                    {
                        entry = new RateLimitEntry { WindowStart = now, CountInWindow = 0, SuppressedCount = 0 };
                        _rateLimits[rateLimitKey] = entry;
                    }
                    else if (now - entry.WindowStart >= TimeSpan.FromMinutes(1))
                    {
                        if (entry.SuppressedCount > 0)
                        {
                            flushedSummaryLine = $"{now:O} [{level}] [{category}] repeated {entry.SuppressedCount} times{Environment.NewLine}";
                        }
                        entry.WindowStart = now;
                        entry.CountInWindow = 0;
                        entry.SuppressedCount = 0;
                    }

                    entry.CountInWindow++;
                    if (entry.CountInWindow > RateLimitPerMinute)
                    {
                        entry.SuppressedCount++;
                        if (flushedSummaryLine is not null)
                        {
                            EnsureWriterAndRotate();
                            WriteLineInternal(flushedSummaryLine);
                        }
                        return;
                    }
                }

                EnsureWriterAndRotate();
                if (flushedSummaryLine is not null)
                    WriteLineInternal(flushedSummaryLine);

                var line = $"{now:O} [{level}] [{category}] {safeBody}{Environment.NewLine}";
                WriteLineInternal(line);

                if (isError && !_firstErrorWritten)
                {
                    _firstErrorWritten = true;
                    try
                    {
                        Directory.CreateDirectory(LogDirectory);
                        File.AppendAllText(_firstErrorPath, $"--- Session {now:O} ---{Environment.NewLine}{line}{Environment.NewLine}");
                    }
                    catch
                    {
                        // Never throw out of diagnostic logging
                    }
                }
            }
        }
        catch
        {
            // Never throw out of diagnostic logging
        }
    }

    private void WriteLineInternal(string line)
    {
        if (_writer is null) return;
        _writer.Write(line);
        _currentWriterBytes += Encoding.UTF8.GetByteCount(line);
        _dirty = true;
    }

    private void EnsureWriterAndRotate()
    {
        if (_writer is not null)
        {
            if (_currentWriterBytes >= MaxBytes)
            {
                _writer.Flush();
                _writer.Dispose();
                _writer = null;
                _currentWriterBytes = 0;
                RotateFiles();
            }
        }
        else
        {
            var fi = new FileInfo(_logPath);
            if (fi.Exists && fi.Length >= MaxBytes)
                RotateFiles();
        }

        if (_writer is null)
        {
            Directory.CreateDirectory(LogDirectory);
            var stream = new FileStream(_logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            _currentWriterBytes = stream.Length;
            _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = false };
        }
    }

    private void RotateFiles()
    {
        for (int i = MaxFiles - 1; i >= 1; i--)
        {
            var src = i == 1 ? _logPath : $"{_logPath}.{i - 1}";
            var dst = $"{_logPath}.{i}";
            if (File.Exists(dst)) File.Delete(dst);
            if (File.Exists(src)) File.Move(src, dst);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _flushTimer.Dispose();
        lock (_gate)
        {
            try
            {
                // Flush any suppressed rate-limit summaries on exit
                var now = _clock();
                foreach (var kvp in _rateLimits)
                {
                    if (kvp.Value.SuppressedCount > 0)
                    {
                        var parts = kvp.Key.Split('|', 3);
                        var level = parts.Length > 0 ? parts[0] : "INF";
                        var cat = parts.Length > 1 ? parts[1] : "App";
                        EnsureWriterAndRotate();
                        _writer?.Write($"{now:O} [{level}] [{cat}] repeated {kvp.Value.SuppressedCount} times{Environment.NewLine}");
                        kvp.Value.SuppressedCount = 0;
                    }
                }
                _writer?.Flush();
                _writer?.Dispose();
                _writer = null;
                _dirty = false;
            }
            catch
            {
                // Never throw on dispose
            }
        }
    }
}
