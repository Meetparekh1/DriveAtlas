using System.IO;
using System.IO.Enumeration;
using SmartDiskHub.Infrastructure;

namespace SmartDiskHub.Desktop.Services;

/// <summary>
/// Scans Windows temp folders (%TEMP%, Windows\Temp) and Edge/Chrome caches (marked Review)
/// in addition to StorageCleanerService results.
/// </summary>
public static class BrowserCacheScanner
{
    public static Task<IReadOnlyList<CleanerCandidate>> ScanWindowsTempAsync(CancellationToken ct, TimeSpan? minimumFileAge = null) => Task.Run<IReadOnlyList<CleanerCandidate>>(() =>
    {
        var cutoffUtc = DateTime.UtcNow - (minimumFileAge ?? TimeSpan.FromHours(24));
        var enforceAge = (minimumFileAge ?? TimeSpan.FromHours(24)) > TimeSpan.Zero;
        var results = new List<CleanerCandidate>();
        var roots = new[] { Path.GetTempPath(), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp") }
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            ct.ThrowIfCancellationRequested();
            CollectFiles(root, "Windows temp", results, ct, maxFiles: 2500, enforceAge, cutoffUtc);
        }
        return results;
    }, ct);

    public static Task<IReadOnlyList<CleanerCandidate>> ScanBrowserCachesAsync(CancellationToken ct, TimeSpan? minimumFileAge = null) => Task.Run<IReadOnlyList<CleanerCandidate>>(() =>
    {
        var cutoffUtc = DateTime.UtcNow - (minimumFileAge ?? TimeSpan.FromHours(24));
        var enforceAge = (minimumFileAge ?? TimeSpan.FromHours(24)) > TimeSpan.Zero;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roots = new[]
        {
            Path.Combine(local, "Microsoft", "Edge", "User Data", "Default", "Cache"),
            Path.Combine(local, "Google", "Chrome", "User Data", "Default", "Cache"),
            Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data", "Default", "Cache")
        }.Where(Directory.Exists);

        var results = new List<CleanerCandidate>();
        foreach (var root in roots)
        {
            ct.ThrowIfCancellationRequested();
            CollectFiles(root, "Browser caches", results, ct, maxFiles: 2500, enforceAge, cutoffUtc);
        }
        return results;
    }, ct);

    private static void CollectFiles(string root, string category, List<CleanerCandidate> results, CancellationToken ct, int maxFiles, bool enforceAge, DateTime cutoffUtc)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };

        var enumerable = new FileSystemEnumerable<CleanerCandidate?>(
            root,
            (ref FileSystemEntry entry) =>
            {
                if (entry.IsDirectory) return null;
                var name = entry.FileName.ToString();
                if (StorageCleanerService.IsOfficeLockFile(name)) return null;
                var lastWriteUtc = entry.LastWriteTimeUtc.UtcDateTime;
                if (enforceAge && lastWriteUtc > cutoffUtc) return null;
                return new CleanerCandidate(name, entry.ToFullPath(), category, entry.Length, false, lastWriteUtc);
            },
            options);

        var count = 0;
        try
        {
            foreach (var candidate in enumerable)
            {
                ct.ThrowIfCancellationRequested();
                if (candidate is null) continue;
                results.Add(candidate);
                count++;
                if (count >= maxFiles) break;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Skip inaccessible roots cleanly.
        }
    }
}
