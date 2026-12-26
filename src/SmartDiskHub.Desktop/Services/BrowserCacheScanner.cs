using System.IO;
using SmartDiskHub.Infrastructure;

namespace SmartDiskHub.Desktop.Services;

/// <summary>
/// Scans Windows temp folders (%TEMP%, Windows\Temp) and Edge/Chrome caches (marked Review)
/// in addition to StorageCleanerService results.
/// </summary>
public static class BrowserCacheScanner
{
    public static Task<IReadOnlyList<CleanerCandidate>> ScanWindowsTempAsync(CancellationToken ct) => Task.Run<IReadOnlyList<CleanerCandidate>>(() =>
    {
        var results = new List<CleanerCandidate>();
        var roots = new[] { Path.GetTempPath(), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp") }
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            ct.ThrowIfCancellationRequested();
            CollectFiles(root, "Windows temp", results, ct, maxFiles: 2500);
        }
        return results;
    }, ct);

    public static Task<IReadOnlyList<CleanerCandidate>> ScanBrowserCachesAsync(CancellationToken ct) => Task.Run<IReadOnlyList<CleanerCandidate>>(() =>
    {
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
            CollectFiles(root, "Browser caches", results, ct, maxFiles: 2500);
        }
        return results;
    }, ct);

    private static void CollectFiles(string root, string category, List<CleanerCandidate> results, CancellationToken ct, int maxFiles)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        var count = 0;
        while (stack.Count > 0 && count < maxFiles)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(dir); }
            catch { continue; }
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var attrs = File.GetAttributes(entry);
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attrs & FileAttributes.Directory) != 0) stack.Push(entry);
                    else
                    {
                        var fi = new FileInfo(entry);
                        results.Add(new(fi.Name, entry, category, fi.Length, false, fi.LastWriteTimeUtc));
                        count++;
                        if (count >= maxFiles) break;
                    }
                }
                catch { }
            }
        }
    }
}
