using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SmartDiskHub.Desktop.Services;

public sealed record BackgroundHeaderInfo(int PixelWidth, int PixelHeight, int ExifOrientation, long FileSizeBytes);

/// <summary>
/// Handles custom background validation (20 MB, 12000 px, 100 MP header check before decode),
/// WebP codec probing, EXIF orientation 274 normalization, monitor-sized decoding,
/// and %LocalAppData%\SmartDiskHub\backgrounds\ lifecycle cleanup (v4.4 Part 3).
/// </summary>
public static class BackgroundImageService
{
    public const long MaxFileSizeBytes = 20L * 1024 * 1024;
    public const int MaxDimensionPx = 12_000;
    public const long MaxMegapixels = 100_000_000L;

    public static string BackgroundsFolder(string dataDirectory) =>
        Path.Combine(dataDirectory, "backgrounds");

    public static BackgroundHeaderInfo ValidateAndInspectHeader(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("Background image file not found.", path);

        var fi = new FileInfo(path);
        if (fi.Length > MaxFileSizeBytes)
            throw new InvalidDataException($"Image is {fi.Length / (1024.0 * 1024.0):F1} MB; maximum supported size is 20 MB.");

        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp"))
            throw new InvalidDataException("Supported image formats are JPG, PNG, WebP, and BMP.");

        try
        {
            using var stream = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (decoder.Frames.Count == 0)
                throw new InvalidDataException("Image contains no readable frames.");

            var frame = decoder.Frames[0];
            int w = frame.PixelWidth;
            int h = frame.PixelHeight;
            if (w <= 0 || h <= 0)
                throw new InvalidDataException("Image dimensions are invalid.");
            if (w > MaxDimensionPx || h > MaxDimensionPx)
                throw new InvalidDataException($"Image is {w}×{h} px; maximum dimension is {MaxDimensionPx:N0} px.");
            if ((long)w * h > MaxMegapixels)
                throw new InvalidDataException($"Image is {(long)w * h / 1_000_000.0:F1} MP; maximum is 100 MP.");

            int orientation = 1;
            if (frame.Metadata is BitmapMetadata meta)
            {
                try
                {
                    if (meta.GetQuery("/app1/ifd/{ushort=274}") is ushort ori) orientation = ori;
                    else if (meta.GetQuery("/ifd/{ushort=274}") is ushort ori2) orientation = ori2;
                }
                catch { }
            }
            return new BackgroundHeaderInfo(w, h, orientation, fi.Length);
        }
        catch (Exception ex) when (ext == ".webp" && ex is NotSupportedException or COMException or FileFormatException)
        {
            throw new InvalidDataException("WebP needs the free Microsoft WebP Image Extension from the Microsoft Store.", ex);
        }
    }

    public static string CopyToAppData(string sourcePath, string dataDirectory)
    {
        ValidateAndInspectHeader(sourcePath);
        var dir = BackgroundsFolder(dataDirectory);
        Directory.CreateDirectory(dir);
        var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        var dest = Path.Combine(dir, $"current{ext}");

        foreach (var existing in Directory.EnumerateFiles(dir, "current.*"))
        {
            if (!string.Equals(existing, dest, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(existing); } catch { }
            }
        }
        File.Copy(sourcePath, dest, overwrite: true);
        return dest;
    }

    public static void ClearAppDataBackgrounds(string dataDirectory)
    {
        var dir = BackgroundsFolder(dataDirectory);
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir, "current.*"))
        {
            try { File.Delete(file); } catch { }
        }
    }

    public static BitmapSource? LoadForMonitor(string? path, int monitorPixelWidth)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var info = ValidateAndInspectHeader(path);
            int targetDecodeWidth = Math.Clamp(monitorPixelWidth > 0 ? monitorPixelWidth : 1920, 640, 3840);
            if (info.PixelWidth < targetDecodeWidth) targetDecodeWidth = info.PixelWidth;

            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bi.DecodePixelWidth = targetDecodeWidth;
            bi.UriSource = new Uri(Path.GetFullPath(path), UriKind.Absolute);
            bi.EndInit();
            bi.Freeze();

            return ApplyExifOrientation(bi, info.ExifOrientation);
        }
        catch
        {
            return null;
        }
    }

    public static BitmapSource ApplyExifOrientation(BitmapSource source, int orientation)
    {
        if (orientation <= 1 || orientation > 8) return source;
        Transform? transform = orientation switch
        {
            2 => new ScaleTransform(-1, 1),
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1),
            5 => CreateGroup(new RotateTransform(90), new ScaleTransform(-1, 1)),
            6 => new RotateTransform(90),
            7 => CreateGroup(new RotateTransform(270), new ScaleTransform(-1, 1)),
            8 => new RotateTransform(270),
            _ => null
        };
        if (transform is null) return source;
        var tb = new TransformedBitmap(source, transform);
        tb.Freeze();
        return tb;
    }

    private static TransformGroup CreateGroup(params Transform[] items)
    {
        var g = new TransformGroup();
        foreach (var item in items) g.Children.Add(item);
        return g;
    }

    public static int GetActiveMonitorWidth(Window? window)
    {
        if (window is null) return 1920;
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return 1920;
            var monitor = MonitorFromWindow(hwnd, 0x00000002 /* MONITOR_DEFAULTTONEAREST */);
            if (monitor != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(monitor, ref mi))
                    return Math.Max(640, Math.Abs(mi.rcMonitor.right - mi.rcMonitor.left));
            }
        }
        catch { }
        return 1920;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
}
