using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SmartDiskHub.Desktop.Services;

public enum PreviewKind { None, Image, Text, Thumbnail, Tile }

public sealed record FilePreviewResult(PreviewKind Kind, ImageSource? Image, string? TextContent, string Label);

/// <summary>
/// Async preview engine for Deep Search:
/// - Images render directly via BitmapImage (decoded cleanly off-thread &amp; frozen).
/// - Text/code files display the first ~60 lines in Geist Mono.
/// - Other files on a connected drive try Windows Shell IShellItemImageFactory thumbnail extraction.
/// - Fallback: FileTypeTile (extension on category-tinted square).
/// </summary>
public static class ShellPreviewService
{
    private sealed record CachedPreview(FilePreviewResult Result, long ByteSize);

    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, CachedPreview Value)>> LruMap = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<(string Key, CachedPreview Value)> LruList = new();
    private static int _maxItems = 50;
    private static long _maxBytes = 32L * 1024 * 1024;
    private static long _currentBytes;
    private static bool _thumbnailsEnabled = true;
    private static int _maxDecodePx = 320;

    public static void ConfigureLimits(int maxItems, int maxMb, bool thumbnailsEnabled)
    {
        lock (CacheLock)
        {
            _maxItems = Math.Max(1, maxItems);
            _maxBytes = Math.Max(1L, maxMb) * 1024 * 1024;
            _thumbnailsEnabled = thumbnailsEnabled;
            _maxDecodePx = maxMb <= 16 ? 240 : maxMb <= 48 ? 320 : 400;
            TrimLocked();
        }
    }

    public static void ClearCache()
    {
        lock (CacheLock)
        {
            LruMap.Clear();
            LruList.Clear();
            _currentBytes = 0;
        }
    }

    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".ico", ".tif", ".tiff" };

    private static readonly HashSet<string> TextExts = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".md", ".log", ".csv", ".json", ".xml", ".yaml", ".yml", ".ini", ".cfg", ".conf",
          ".cs", ".xaml", ".csproj", ".sln", ".js", ".ts", ".jsx", ".tsx", ".py", ".ps1", ".cmd",
          ".bat", ".sh", ".sql", ".html", ".css", ".scss", ".rs", ".go", ".java", ".c", ".cpp", ".h", ".toml" };

    public static async Task<FilePreviewResult> LoadAsync(string? fullPath, bool online, bool isFolder, CancellationToken ct)
    {
        if (isFolder) return new(PreviewKind.Tile, null, null, "Folder");
        if (!online || string.IsNullOrWhiteSpace(fullPath))
            return new(PreviewKind.Tile, null, null, "Drive not connected");

        if (TryGetCached(fullPath, out var cached))
            return cached;

        var ext = Path.GetExtension(fullPath);

        if (_thumbnailsEnabled && ImageExts.Contains(ext))
        {
            var img = await Task.Run(() => TryLoadImage(fullPath), ct);
            if (img is not null)
            {
                var res = new FilePreviewResult(PreviewKind.Image, img, null, $"{ext.TrimStart('.').ToUpperInvariant()} image");
                StoreCached(fullPath, res);
                return res;
            }
        }

        if (TextExts.Contains(ext))
        {
            var text = await Task.Run(() => TryLoadTextSnippet(fullPath, 60), ct);
            if (text is not null)
            {
                var res = new FilePreviewResult(PreviewKind.Text, null, text, $"{ext.TrimStart('.').ToUpperInvariant()} · first 60 lines");
                StoreCached(fullPath, res);
                return res;
            }
        }

        if (_thumbnailsEnabled)
        {
            var thumb = await Task.Run(() => TryGetShellThumbnail(fullPath, 256), ct);
            if (thumb is not null)
            {
                var res = new FilePreviewResult(PreviewKind.Thumbnail, thumb, null, $"{ext.TrimStart('.').ToUpperInvariant()} preview");
                StoreCached(fullPath, res);
                return res;
            }
        }

        return new(PreviewKind.Tile, null, null, _thumbnailsEnabled ? "No preview available" : "Thumbnails disabled in Low mode");
    }

    private static bool TryGetCached(string key, out FilePreviewResult result)
    {
        lock (CacheLock)
        {
            if (LruMap.TryGetValue(key, out var node))
            {
                LruList.Remove(node);
                LruList.AddFirst(node);
                result = node.Value.Value.Result;
                return true;
            }
        }
        result = null!;
        return false;
    }

    private static void StoreCached(string key, FilePreviewResult result)
    {
        long bytes = result.TextContent is not null ? result.TextContent.Length * 2L : 0L;
        if (result.Image is BitmapSource bmp)
            bytes += (long)bmp.PixelWidth * bmp.PixelHeight * 4L;
        bytes = Math.Max(256, bytes);

        lock (CacheLock)
        {
            if (LruMap.TryGetValue(key, out var existing))
            {
                _currentBytes -= existing.Value.Value.ByteSize;
                LruList.Remove(existing);
                LruMap.Remove(key);
            }
            var node = new LinkedListNode<(string, CachedPreview)>((key, new CachedPreview(result, bytes)));
            LruList.AddFirst(node);
            LruMap[key] = node;
            _currentBytes += bytes;
            TrimLocked();
        }
    }

    private static void TrimLocked()
    {
        while ((LruList.Count > _maxItems || _currentBytes > _maxBytes) && LruList.Last is { } last)
        {
            _currentBytes -= last.Value.Value.ByteSize;
            LruMap.Remove(last.Value.Key);
            LruList.RemoveLast();
        }
    }

    private static ImageSource? TryLoadImage(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            int maxPx;
            lock (CacheLock) { maxPx = _maxDecodePx; }
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int? decodeW = null, decodeH = null;
            try
            {
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                if (decoder.Frames.Count > 0)
                {
                    var frame = decoder.Frames[0];
                    if (frame.PixelHeight > frame.PixelWidth)
                        decodeH = Math.Min(frame.PixelHeight, maxPx);
                    else
                        decodeW = Math.Min(frame.PixelWidth, maxPx);
                }
            }
            catch { decodeW = maxPx; }
            stream.Position = 0;
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            if (decodeH.HasValue) bi.DecodePixelHeight = decodeH.Value;
            else bi.DecodePixelWidth = decodeW ?? maxPx;
            bi.StreamSource = stream;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch { return null; }
    }

    private static string? TryLoadTextSnippet(string path, int maxLines)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var lines = new List<string>(maxLines);
            for (int i = 0; i < maxLines; i++)
            {
                var line = reader.ReadLine();
                if (line is null) break;
                lines.Add(line.Length > 160 ? line[..160] + "…" : line);
            }
            return lines.Count == 0 ? "(empty file)" : string.Join(Environment.NewLine, lines);
        }
        catch { return null; }
    }

    private static ImageSource? TryGetShellThumbnail(string path, int size)
    {
        if (!File.Exists(path)) return null;
        IShellItemImageFactory? factory = null;
        var hBitmap = IntPtr.Zero;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            var hr = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory);
            if (hr != 0 || factory is null) return null;
            hr = factory.GetImage(new SIZE(size, size), SIIGBF.ThumbnailOnly | SIIGBF.ResizeToFit, out hBitmap);
            if (hr != 0 || hBitmap == IntPtr.Zero) return null;
            var source = Imaging.CreateBitmapSourceFromHBitmap(hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch { return null; }
        finally
        {
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (factory is not null) Marshal.FinalReleaseComObject(factory);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE(int cx, int cy) { public int cx = cx; public int cy = cy; }

    [Flags]
    private enum SIIGBF { ResizeToFit = 0x0, ThumbnailOnly = 0x8 }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B")]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, SIIGBF flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string pszPath, IntPtr pbc, ref Guid riid, out IShellItemImageFactory? ppv);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}
