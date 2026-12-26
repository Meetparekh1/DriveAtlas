using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SmartDiskHub.Desktop.Controls;

namespace SmartDiskHub.Desktop.Services;

/// <summary>
/// Caches a single blurred RenderTargetBitmap of BackdropLayer at window size * DPI
/// with Gaussian 16-18 px blur so Glass panels are genuinely translucent with zero per-frame blur cost.
/// </summary>
public sealed class GlassBackdropService
{
    public static GlassBackdropService Instance { get; } = new();

    public const double QuarterScale = 0.25;

    public BitmapSource? BlurredBitmap { get; private set; }
    public double LogicalWidth { get; private set; }
    public double LogicalHeight { get; private set; }
    public double DpiScaleX { get; private set; } = 1.0;
    public double DpiScaleY { get; private set; } = 1.0;
    public double BackdropScale { get; private set; } = QuarterScale;
    public int BitmapPixelWidth { get; private set; }
    public int BitmapPixelHeight { get; private set; }
    public double LastRenderMs { get; private set; }
    public bool IsGlassActive { get; private set; }
    public bool IsGlassDark { get; private set; }
    public bool AllowBlur { get; set; } = true;
    public bool ForcePreviewInDebug { get; set; }
    public string? FallbackReason { get; private set; }

    // v4.4 Part 3 Appearance & Contrast Enforcement state
    public string BackgroundType { get; private set; } = "Default";
    public Color SolidColor { get; private set; } = Color.FromRgb(0x5B, 0x8C, 0xF0);
    public BitmapSource? CustomImage { get; private set; }
    public string ImageFit { get; private set; } = "Fill";
    public string ImagePosition { get; private set; } = "Centre";
    public double RequestedDim { get; private set; } = 0.35;
    public int BlurRadiusPx { get; private set; } = 24;
    public double RequestedCardOpacity { get; private set; } = 0.65;
    public double EffectiveCardOpacity { get; private set; } = 0.65;
    public double EffectiveDim { get; private set; } = 0.35;
    public double WorstContrastRatio { get; private set; } = 7.0;
    public bool HasCustomBackground => BackgroundType is "Solid" or "Image";

    public bool ShouldUseBlur => IsGlassActive && FallbackReason is null && BlurredBitmap is not null;

    public event Action? BackdropUpdated;

    private DispatcherTimer? _debounce;
    private double _pendingW, _pendingH, _pendingDpiX = 1.0, _pendingDpiY = 1.0;
    private double _lastBuiltW, _lastBuiltH, _lastBuiltDpiX;
    private bool _lastBuiltIsDark;

    public Rect ScaleViewbox(Rect windowRect) => new(
        windowRect.X * BackdropScale,
        windowRect.Y * BackdropScale,
        Math.Max(1.0, windowRect.Width * BackdropScale),
        Math.Max(1.0, windowRect.Height * BackdropScale));

    public void SetState(bool active, bool isDark, bool allowPerfBlur, bool transparencyEnabled, int renderTier, bool isHighContrast)
    {
        var fallback = EvaluateFallbackReason(active, isHighContrast, allowPerfBlur, transparencyEnabled, renderTier, ForcePreviewInDebug);
        var allow = active && fallback is null;

        var changed = IsGlassActive != active || IsGlassDark != isDark || AllowBlur != allow || FallbackReason != fallback;
        IsGlassActive = active;
        IsGlassDark = isDark;
        AllowBlur = allow;
        FallbackReason = fallback;

        if (active && fallback is not null)
            Trace.TraceInformation("[Glass] Solid fallback triggered: {0}", fallback);

        if (!active || !allow)
        {
            BlurredBitmap = null;
            BitmapPixelWidth = 0;
            BitmapPixelHeight = 0;
            _lastBuiltW = 0;
            _lastBuiltH = 0;
            LastRenderMs = 0;
        }

        if (changed) BackdropUpdated?.Invoke();
    }

    public static string? EvaluateFallbackReason(
        bool isGlassActive,
        bool isHighContrast,
        bool allowPerfBlur,
        bool transparencyEnabled,
        int renderTier,
        bool forcePreviewInDebug)
    {
        if (!isGlassActive) return "Flat mode active";
        if (isHighContrast) return "High Contrast is active";
        if (!allowPerfBlur) return "Performance mode is Low";
        if (renderTier < 2) return $"RenderCapability.Tier < 2 (Tier {renderTier})";
        if (!transparencyEnabled && !forcePreviewInDebug) return "Windows Transparency effects are off";
        return null;
    }

    public void ConfigureAppearance(
        string backgroundType,
        string solidHex,
        BitmapSource? customImage,
        string imageFit,
        string imagePosition,
        int dimPercent,
        int blurRadiusPx,
        int cardOpacityPercent)
    {
        BackgroundType = string.IsNullOrWhiteSpace(backgroundType) ? "Default" : backgroundType;
        try { SolidColor = (Color)ColorConverter.ConvertFromString(solidHex); }
        catch { SolidColor = Color.FromRgb(0x5B, 0x8C, 0xF0); }
        CustomImage = customImage;
        ImageFit = string.IsNullOrWhiteSpace(imageFit) ? "Fill" : imageFit;
        ImagePosition = string.IsNullOrWhiteSpace(imagePosition) ? "Centre" : imagePosition;
        RequestedDim = Math.Clamp(dimPercent / 100.0, 0.0, 0.80);
        BlurRadiusPx = Math.Clamp(blurRadiusPx, 0, 40);
        RequestedCardOpacity = Math.Clamp(cardOpacityPercent / 100.0, 0.40, 0.90);

        UpdateEffectiveContrast(BlurredBitmap);
        _lastBuiltW = 0; // force rebuild when appearance changes
        BackdropUpdated?.Invoke();
    }

    private void UpdateEffectiveContrast(BitmapSource? sampleBmp)
    {
        var fallbackColor = BackgroundType == "Solid"
            ? SolidColor
            : (IsGlassDark ? Color.FromRgb(0x09, 0x0A, 0x0D) : Color.FromRgb(0x5B, 0x8C, 0xF0));
        var sampleRect = sampleBmp is not null
            ? new Rect(0, 0, sampleBmp.PixelWidth, sampleBmp.PixelHeight)
            : new Rect(0, 0, 1, 1);

        var res = ContrastEnforcementService.EffectiveAppearance(
            sampleBmp, fallbackColor, sampleRect, RequestedCardOpacity, RequestedDim, IsGlassDark);
        EffectiveCardOpacity = res.EffectiveOpacity;
        EffectiveDim = res.EffectiveDim;
        WorstContrastRatio = res.WorstContrastRatio;
    }

    public void ScheduleRebuild(double width, double height, double dpiX = 1.0, double dpiY = 1.0, bool immediate = false)
    {
        if (!IsGlassActive || !AllowBlur || width < 16 || height < 16) return;
        var normDpiX = dpiX > 0 ? dpiX : 1.0;
        var normDpiY = dpiY > 0 ? dpiY : 1.0;

        if (!immediate && BlurredBitmap is not null && _lastBuiltW > 0 && _lastBuiltIsDark == IsGlassDark &&
            Math.Abs(normDpiX - _lastBuiltDpiX) < 0.01 &&
            Math.Abs(width - _lastBuiltW) <= _lastBuiltW * 0.10 &&
            Math.Abs(height - _lastBuiltH) <= _lastBuiltH * 0.10)
        {
            return;
        }

        _pendingW = width;
        _pendingH = height;
        _pendingDpiX = normDpiX;
        _pendingDpiY = normDpiY;

        if (immediate)
        {
            BuildNow(_pendingW, _pendingH, _pendingDpiX, _pendingDpiY);
            return;
        }

        _debounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _debounce.Stop();
        _debounce.Tick -= OnDebounceTick;
        _debounce.Tick += OnDebounceTick;
        _debounce.Start();
    }

    private void OnDebounceTick(object? sender, EventArgs e)
    {
        _debounce?.Stop();
        BuildNow(_pendingW, _pendingH, _pendingDpiX, _pendingDpiY);
    }

    private void BuildNow(double width, double height, double dpiX, double dpiY)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            const double scale = QuarterScale;
            var pxW = Math.Max(1, (int)Math.Ceiling(width * dpiX * scale));
            var pxH = Math.Max(1, (int)Math.Ceiling(height * dpiY * scale));

            var layer = new BackdropLayer
            {
                Width = width,
                Height = height,
                IsDark = IsGlassDark,
                BackgroundType = BackgroundType,
                SolidColor = SolidColor,
                CustomImage = CustomImage,
                ImageFit = ImageFit,
                ImagePosition = ImagePosition,
                DimAlpha = BackgroundType == "Default" ? 0.0 : EffectiveDim,
                Visibility = Visibility.Visible
            };
            layer.Measure(new Size(width, height));
            layer.Arrange(new Rect(0, 0, width, height));
            layer.UpdateLayout();

            var rawRtb = new RenderTargetBitmap(pxW, pxH, 96.0 * dpiX * scale, 96.0 * dpiY * scale, PixelFormats.Pbgra32);
            rawRtb.Render(layer);
            rawRtb.Freeze();

            // Render quarter-resolution backdrop (1/4 width x 1/4 height, 1/4 blur radius -> 1/16 memory).
            var scaledW = width * scale;
            var scaledH = height * scale;
            var blurRadius = BlurRadiusPx * scale;
            var img = new Image
            {
                Source = rawRtb,
                Width = scaledW,
                Height = scaledH,
                Stretch = Stretch.Fill,
                Effect = blurRadius > 0.1
                    ? new BlurEffect
                    {
                        Radius = blurRadius,
                        KernelType = KernelType.Gaussian,
                        RenderingBias = RenderingBias.Performance
                    }
                    : null
            };
            var host = new Border
            {
                Width = scaledW,
                Height = scaledH,
                Background = new SolidColorBrush(IsGlassDark ? Color.FromRgb(0x09, 0x0A, 0x0D) : Color.FromRgb(0x5B, 0x8C, 0xF0)),
                Child = img,
                Visibility = Visibility.Visible
            };
            host.Measure(new Size(scaledW, scaledH));
            host.Arrange(new Rect(0, 0, scaledW, scaledH));
            host.UpdateLayout();

            var blurred = new RenderTargetBitmap(pxW, pxH, 96.0 * dpiX, 96.0 * dpiY, PixelFormats.Pbgra32);
            blurred.Render(host);
            blurred.Freeze();

            if (!HasNonEmptyPixels(blurred))
                Trace.TraceWarning("[Glass] Rendered blur bitmap appears empty ({0}x{1}).", pxW, pxH);

            sw.Stop();
            BlurredBitmap = blurred;
            UpdateEffectiveContrast(blurred);
            BackdropScale = scale;
            LogicalWidth = width;
            LogicalHeight = height;
            DpiScaleX = dpiX;
            DpiScaleY = dpiY;
            BitmapPixelWidth = pxW;
            BitmapPixelHeight = pxH;
            _lastBuiltW = width;
            _lastBuiltH = height;
            _lastBuiltDpiX = dpiX;
            _lastBuiltIsDark = IsGlassDark;
            LastRenderMs = sw.Elapsed.TotalMilliseconds;
            BackdropUpdated?.Invoke();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("[Glass] Backdrop render failed: {0}", ex.Message);
        }
    }

    private static bool HasNonEmptyPixels(BitmapSource bmp)
    {
        try
        {
            var sample = new byte[4];
            bmp.CopyPixels(new Int32Rect(bmp.PixelWidth / 2, bmp.PixelHeight / 2, 1, 1), sample, 4, 0);
            return sample[3] > 0;
        }
        catch { return false; }
    }
}
