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
    public const double MaxRenderBudgetMs = 30.0;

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
    public bool IsBackdropDark { get; private set; } = true;
    public bool IsSidebarBackdropDark { get; private set; } = true;
    public bool HasCustomBackground => BackgroundType is "Solid" or "Image";

    public bool ShouldUseBlur => IsGlassActive && FallbackReason is null && BlurredBitmap is not null;

    public event Action? BackdropUpdated;

    private DispatcherTimer? _debounce;
    private double _pendingW, _pendingH, _pendingDpiX = 1.0, _pendingDpiY = 1.0;
    private double _lastBuiltW, _lastBuiltH, _lastBuiltDpiX, _lastBuiltDpiY;
    private bool _lastBuiltIsDark;
    private string _lastBuiltBackgroundType = "Default";
    private Color _lastBuiltSolidColor;
    private int _lastBuiltBlurRadius;
    private int _consecutiveSlowRenders;
    private WeakReference<BitmapSource>? _lastBuiltCustomImage;

    public bool NeedsRebuild(double width, double height, double dpiX, double dpiY)
    {
        if (BlurredBitmap is null || _lastBuiltW <= 0 || _lastBuiltH <= 0) return true;
        if (_lastBuiltIsDark != IsGlassDark) return true;
        if (Math.Abs(dpiX - _lastBuiltDpiX) >= 0.01 || Math.Abs(dpiY - _lastBuiltDpiY) >= 0.01) return true;
        if (Math.Abs(width - _lastBuiltW) > 2.0) return true;
        if (Math.Abs(height - _lastBuiltH) > 2.0) return true;
        if (!string.Equals(_lastBuiltBackgroundType, BackgroundType, StringComparison.Ordinal)) return true;
        if (_lastBuiltSolidColor != SolidColor) return true;
        if (_lastBuiltBlurRadius != BlurRadiusPx) return true;

        BitmapSource? prevImg = null;
        _lastBuiltCustomImage?.TryGetTarget(out prevImg);
        if (!ReferenceEquals(prevImg, CustomImage)) return true;
        return false;
    }

    public Rect ScaleViewbox(Rect windowRect)
    {
        var maxW = LogicalWidth > 0 ? LogicalWidth * BackdropScale : double.MaxValue;
        var maxH = LogicalHeight > 0 ? LogicalHeight * BackdropScale : double.MaxValue;
        var x = Math.Clamp(windowRect.X * BackdropScale, 0.0, Math.Max(0.0, maxW - 1.0));
        var y = Math.Clamp(windowRect.Y * BackdropScale, 0.0, Math.Max(0.0, maxH - 1.0));
        var w = Math.Max(1.0, Math.Min(windowRect.Width * BackdropScale, maxW - x));
        var h = Math.Max(1.0, Math.Min(windowRect.Height * BackdropScale, maxH - y));
        return new Rect(x, y, w, h);
    }

    public void SetState(bool active, bool isDark, bool allowPerfBlur, bool transparencyEnabled, int renderTier, bool isHighContrast)
    {
        var fallback = EvaluateFallbackReason(active, isHighContrast, allowPerfBlur, transparencyEnabled, renderTier, ForcePreviewInDebug);
        var allow = active && fallback is null;

        var changed = IsGlassActive != active || IsGlassDark != isDark || AllowBlur != allow || FallbackReason != fallback;
        if (changed) _consecutiveSlowRenders = 0;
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

        UpdateEffectiveContrast(customImage ?? BlurredBitmap);
        BackdropUpdated?.Invoke();
    }

    public void ResetSlowRenderCounter() => _consecutiveSlowRenders = 0;

    private Color ResolveThemeBgColor()
    {
        if (SystemParameters.HighContrast)
            return SystemColors.WindowColor;
        // 7.8: Always use flat theme BgColor as fill for the overscan host, never Glass's blue (#5B8CF0).
        return IsGlassDark ? Color.FromRgb(0x0F, 0x10, 0x12) : Color.FromRgb(0xF6, 0xF6, 0xF3);
    }

    private void UpdateEffectiveContrast(BitmapSource? sampleBmp)
    {
        var fallbackColor = BackgroundType == "Solid"
            ? SolidColor
            : ResolveThemeBgColor();
        var sampleRect = sampleBmp is not null
            ? new Rect(0, 0, sampleBmp.PixelWidth, sampleBmp.PixelHeight)
            : new Rect(0, 0, 1, 1);

        var res = ContrastEnforcementService.EffectiveAppearance(
            sampleBmp, fallbackColor, sampleRect, RequestedCardOpacity, RequestedDim, IsGlassDark);
        EffectiveCardOpacity = res.EffectiveOpacity;
        EffectiveDim = res.EffectiveDim;
        WorstContrastRatio = res.WorstContrastRatio;

        var effectiveSample = sampleBmp ?? CustomImage;
        IsBackdropDark = ContrastEnforcementService.IsBackgroundDark(effectiveSample, fallbackColor);
        if (effectiveSample is not null && effectiveSample.PixelWidth > 0 && effectiveSample.PixelHeight > 0)
        {
            var sidebarW = Math.Max(1, effectiveSample.PixelWidth * 0.22);
            var sidebarRect = new Rect(0, 0, sidebarW, effectiveSample.PixelHeight);
            IsSidebarBackdropDark = ContrastEnforcementService.IsBackgroundDark(effectiveSample, fallbackColor, sidebarRect);
        }
        else
        {
            IsSidebarBackdropDark = IsBackdropDark;
        }
    }

    public void ScheduleRebuild(double width, double height, double dpiX = 1.0, double dpiY = 1.0, bool immediate = false)
    {
        if (!IsGlassActive || !AllowBlur || width < 16 || height < 16) return;
        var normDpiX = dpiX > 0 ? dpiX : 1.0;
        var normDpiY = dpiY > 0 ? dpiY : 1.0;

        if (!immediate && !NeedsRebuild(width, height, normDpiX, normDpiY))
            return;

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
            // 7.8: Use 2x blur radius overscan on each side and crop back; fill with flat theme BgColor (never blue).
            var scaledW = width * scale;
            var scaledH = height * scale;
            var blurRadius = BlurRadiusPx * scale;
            var overscanDip = Math.Ceiling(blurRadius * 2.0);
            var overscanPxW = (int)Math.Ceiling(overscanDip * dpiX);
            var overscanPxH = (int)Math.Ceiling(overscanDip * dpiY);
            var hostW = scaledW + overscanDip * 2.0;
            var hostH = scaledH + overscanDip * 2.0;
            var hostPxW = Math.Max(1, pxW + overscanPxW * 2);
            var hostPxH = Math.Max(1, pxH + overscanPxH * 2);
            var fillBg = new SolidColorBrush(ResolveThemeBgColor());
            fillBg.Freeze();

            var img = new Image
            {
                Source = rawRtb,
                Width = scaledW,
                Height = scaledH,
                Stretch = Stretch.Fill,
                Margin = new Thickness(overscanDip),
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
                Width = hostW,
                Height = hostH,
                Background = fillBg,
                Child = img,
                Visibility = Visibility.Visible
            };
            host.Measure(new Size(hostW, hostH));
            host.Arrange(new Rect(0, 0, hostW, hostH));
            host.UpdateLayout();

            var overscanRtb = new RenderTargetBitmap(hostPxW, hostPxH, 96.0 * dpiX, 96.0 * dpiY, PixelFormats.Pbgra32);
            // Measure the actual blur render pass (excluding one-time WPF element layout)
            // so a cold first-frame layout spike does not permanently disable Glass blur.
            sw.Restart();
            overscanRtb.Render(host);
            sw.Stop();
            overscanRtb.Freeze();

            BitmapSource blurred;
            if (overscanPxW > 0 || overscanPxH > 0)
            {
                var cropW = Math.Max(1, Math.Min(pxW, overscanRtb.PixelWidth - overscanPxW));
                var cropH = Math.Max(1, Math.Min(pxH, overscanRtb.PixelHeight - overscanPxH));
                var cropped = new CroppedBitmap(overscanRtb, new Int32Rect(overscanPxW, overscanPxH, cropW, cropH));
                cropped.Freeze();
                blurred = cropped;
            }
            else
            {
                blurred = overscanRtb;
            }

            if (!HasNonEmptyPixels(blurred))
                Trace.TraceWarning("[Glass] Rendered blur bitmap appears empty ({0}x{1}).", pxW, pxH);

            LastRenderMs = sw.Elapsed.TotalMilliseconds;
            Trace.TraceInformation("[Glass] Backdrop rendered in {0:F1} ms ({1}x{2})", LastRenderMs, pxW, pxH);

            // Keep the already-rendered cached bitmap even if a single cold render ran long;
            // it costs 0 ms per frame once cached. Only fall back if consecutive renders are slow.
            if (LastRenderMs > MaxRenderBudgetMs && _consecutiveSlowRenders >= 2)
            {
                FallbackReason = $"Blur render took {LastRenderMs:F1} ms (> {MaxRenderBudgetMs:F0} ms); falling back to flat frost";
                AllowBlur = false;
                BlurredBitmap = null;
                BitmapPixelWidth = 0;
                BitmapPixelHeight = 0;
                Trace.TraceWarning("[Glass] {0}", FallbackReason);
                BackdropUpdated?.Invoke();
                return;
            }
            _consecutiveSlowRenders = LastRenderMs > MaxRenderBudgetMs ? _consecutiveSlowRenders + 1 : 0;

            BlurredBitmap = blurred;
            UpdateEffectiveContrast(CustomImage ?? blurred);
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
            _lastBuiltDpiY = dpiY;
            _lastBuiltIsDark = IsGlassDark;
            _lastBuiltBackgroundType = BackgroundType;
            _lastBuiltSolidColor = SolidColor;
            _lastBuiltBlurRadius = BlurRadiusPx;
            _lastBuiltCustomImage = CustomImage is null ? null : new WeakReference<BitmapSource>(CustomImage);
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
