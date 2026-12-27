using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SmartDiskHub.Desktop.Services;

public sealed record EffectiveAppearanceResult(
    double EffectiveOpacity,
    double EffectiveDim,
    double WorstContrastRatio,
    bool WasAdjusted);

/// <summary>
/// Enforces WCAG >= 4.5:1 text contrast on Glass and custom-background cards
/// by sampling the worst-case 1% pixels under each card and raising card opacity (40–90%)
/// and/or background dim (0–80%) when needed (v4.4 Part 2 & Part 3).
/// </summary>
public static class ContrastEnforcementService
{
    public const double MinWcagContrast = 4.5;
    public const double MinOpacity = 0.40;
    public const double MaxOpacity = 0.90;
    public const double MaxDim = 0.80;
    public const double DarkBackgroundThreshold = 0.42;

    public static bool IsBackgroundDark(BitmapSource? bmp, Color fallback, Rect? region = null)
    {
        var rect = region ?? (bmp is not null
            ? new Rect(0, 0, bmp.PixelWidth, bmp.PixelHeight)
            : new Rect(0, 0, 1, 1));
        var samples = SampleRegionColors(bmp, fallback, rect);
        if (samples.Count == 0)
            return RelativeLuminance(fallback) < DarkBackgroundThreshold;

        var lums = samples.Select(RelativeLuminance).OrderBy(x => x).ToArray();
        double median = lums[lums.Length / 2];
        return median < DarkBackgroundThreshold;
    }

    public static double SampleRegionMedianLuminance(BitmapSource? bmp, Color fallback, Rect region)
    {
        var samples = SampleRegionColors(bmp, fallback, region);
        if (samples.Count == 0) return RelativeLuminance(fallback);
        var lums = samples.Select(RelativeLuminance).OrderBy(x => x).ToArray();
        return lums[lums.Length / 2];
    }

    public static EffectiveAppearanceResult EffectiveAppearance(
        BitmapSource? backgroundBitmap,
        Color solidFallback,
        Rect cardRect,
        double requestedOpacity,
        double requestedDim,
        bool isDarkTheme)
    {
        var samples = SampleRegionColors(backgroundBitmap, solidFallback, cardRect);
        return EffectiveAppearanceFromSamples(samples, requestedOpacity, requestedDim, isDarkTheme);
    }

    public static EffectiveAppearanceResult EffectiveAppearance(
        Color backgroundColor,
        double requestedOpacity,
        double requestedDim,
        bool isDarkTheme)
    {
        return EffectiveAppearanceFromSamples([backgroundColor], requestedOpacity, requestedDim, isDarkTheme);
    }

    internal static EffectiveAppearanceResult EffectiveAppearanceFromSamples(
        IReadOnlyList<Color> samples,
        double requestedOpacity,
        double requestedDim,
        bool isDarkTheme)
    {
        double opacity = Math.Clamp(requestedOpacity, MinOpacity, MaxOpacity);
        double dim = Math.Clamp(requestedDim, 0.0, MaxDim);

        // Card surface & text colors matching Light / Dark theme tokens
        var cardRgb = isDarkTheme ? Color.FromRgb(0x12, 0x16, 0x22) : Color.FromRgb(0xFF, 0xFF, 0xFF);
        var textRgb = isDarkTheme ? Color.FromRgb(0xF4, 0xF7, 0xFC) : Color.FromRgb(0x0F, 0x17, 0x2A);
        double textLum = RelativeLuminance(textRgb);

        // Find 5th and 95th percentile luminance so isolated bright/dark pixels don't skew contrast math.
        var ordered = samples.Select(c => (Color: c, Lum: RelativeLuminance(c)))
            .OrderBy(x => x.Lum)
            .ToArray();
        int idxLow = Math.Clamp((int)Math.Floor((ordered.Length - 1) * 0.05), 0, ordered.Length - 1);
        int idxHigh = Math.Clamp((int)Math.Ceiling((ordered.Length - 1) * 0.95), 0, ordered.Length - 1);
        var extremeColors = new[] { ordered[idxLow].Color, ordered[idxHigh].Color };

        double ComputeWorstContrast(double op, double dm)
        {
            double worst = double.MaxValue;
            foreach (var bg in extremeColors)
            {
                // Dim overlays black at alpha = dm over bg (only applied in Dark mode).
                double bgR = bg.R * (1.0 - dm);
                double bgG = bg.G * (1.0 - dm);
                double bgB = bg.B * (1.0 - dm);

                // Card surface at alpha = op over dimmed bg
                double outR = cardRgb.R * op + bgR * (1.0 - op);
                double outG = cardRgb.G * op + bgG * (1.0 - op);
                double outB = cardRgb.B * op + bgB * (1.0 - op);

                double cardLum = RelativeLuminance(
                    (byte)Math.Clamp(Math.Round(outR), 0, 255),
                    (byte)Math.Clamp(Math.Round(outG), 0, 255),
                    (byte)Math.Clamp(Math.Round(outB), 0, 255));
                double cr = ContrastRatio(textLum, cardLum);
                if (cr < worst) worst = cr;
            }
            return worst;
        }

        double initialOpacity = opacity;
        double initialDim = dim;
        double contrast = ComputeWorstContrast(opacity, dim);

        // Step 1: raise card opacity up to 90%
        while (contrast < MinWcagContrast && opacity < MaxOpacity - 1e-6)
        {
            opacity = Math.Min(MaxOpacity, opacity + 0.02);
            contrast = ComputeWorstContrast(opacity, dim);
        }

        // Step 2: only raise black dim in Dark mode to protect light text on bright backgrounds.
        // In Light mode, darkening the wallpaper further backfires for dark text; keep dim unchanged.
        if (isDarkTheme)
        {
            while (contrast < MinWcagContrast && dim < MaxDim - 1e-6)
            {
                dim = Math.Min(MaxDim, dim + 0.02);
                contrast = ComputeWorstContrast(opacity, dim);
            }
        }

        bool adjusted = Math.Abs(opacity - initialOpacity) > 1e-4 || Math.Abs(dim - initialDim) > 1e-4;
        return new EffectiveAppearanceResult(opacity, dim, contrast, adjusted);
    }

    private static List<Color> SampleRegionColors(BitmapSource? bmp, Color fallback, Rect rect)
    {
        if (bmp is null || bmp.PixelWidth <= 0 || bmp.PixelHeight <= 0)
            return [fallback];

        try
        {
            var converted = bmp.Format == PixelFormats.Bgra32
                ? bmp
                : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);

            int w = converted.PixelWidth;
            int h = converted.PixelHeight;
            int x0 = Math.Clamp((int)Math.Floor(rect.X), 0, w - 1);
            int y0 = Math.Clamp((int)Math.Floor(rect.Y), 0, h - 1);
            int x1 = Math.Clamp((int)Math.Ceiling(rect.Right), x0 + 1, w);
            int y1 = Math.Clamp((int)Math.Ceiling(rect.Bottom), y0 + 1, h);

            int rw = Math.Max(1, x1 - x0);
            int rh = Math.Max(1, y1 - y0);
            int stride = rw * 4;
            var pixels = new byte[stride * rh];
            converted.CopyPixels(new Int32Rect(x0, y0, rw, rh), pixels, stride, 0);

            var list = new List<Color>(256);
            int stepX = Math.Max(1, rw / 16);
            int stepY = Math.Max(1, rh / 16);
            for (int y = 0; y < rh; y += stepY)
            {
                int rowOffset = y * stride;
                for (int x = 0; x < rw; x += stepX)
                {
                    int idx = rowOffset + x * 4;
                    list.Add(Color.FromRgb(pixels[idx + 2], pixels[idx + 1], pixels[idx]));
                }
            }
            return list.Count > 0 ? list : [fallback];
        }
        catch
        {
            return [fallback];
        }
    }

    public static double RelativeLuminance(Color c) => RelativeLuminance(c.R, c.G, c.B);

    public static double RelativeLuminance(byte r, byte g, byte b)
    {
        static double Linear(byte channel)
        {
            double s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(r) + 0.7152 * Linear(g) + 0.0722 * Linear(b);
    }

    public static double ContrastRatio(double l1, double l2) =>
        (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
}
