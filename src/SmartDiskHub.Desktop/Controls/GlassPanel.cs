using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SmartDiskHub.Desktop.Services;

namespace SmartDiskHub.Desktop.Controls;

/// <summary>
/// Frosted glass panel:
/// 1. Cached blurred backdrop ImageBrush aligned via TransformToAncestor(window) with ViewboxUnits=Absolute.
/// 2. Exact ARGB translucent white tint (#42FFFFFF Light / #0AFFFFFF Dark).
/// 3. Crisp 1px border + 1px top inner highlight.
/// 4. Refreshed on LayoutUpdated (only when bounds/origin change), SizeChanged, ScrollChanged, and DPI change.
/// </summary>
public sealed class GlassPanel : Border
{
    public static readonly DependencyProperty TintBrushProperty =
        DependencyProperty.Register(nameof(TintBrush), typeof(Brush), typeof(GlassPanel),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GlassRadiusProperty =
        DependencyProperty.Register(nameof(GlassRadius), typeof(CornerRadius), typeof(GlassPanel),
            new FrameworkPropertyMetadata(new CornerRadius(22), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty EnableShadowProperty =
        DependencyProperty.Register(nameof(EnableShadow), typeof(bool), typeof(GlassPanel),
            new PropertyMetadata(true));

    public static readonly DependencyProperty IsSidebarProperty =
        DependencyProperty.Register(nameof(IsSidebar), typeof(bool), typeof(GlassPanel),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush? TintBrush
    {
        get => (Brush?)GetValue(TintBrushProperty);
        set => SetValue(TintBrushProperty, value);
    }

    public CornerRadius GlassRadius
    {
        get => (CornerRadius)GetValue(GlassRadiusProperty);
        set => SetValue(GlassRadiusProperty, value);
    }

    public bool EnableShadow
    {
        get => (bool)GetValue(EnableShadowProperty);
        set => SetValue(EnableShadowProperty, value);
    }

    public bool IsSidebar
    {
        get => (bool)GetValue(IsSidebarProperty);
        set => SetValue(IsSidebarProperty, value);
    }

    private Rect _lastWindowRect;
    private double _lastDpiX = 1.0;
    private ScrollViewer? _scrollHost;

    public GlassPanel()
    {
        SnapsToDevicePixels = true;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
        LayoutUpdated += OnLayoutUpdated;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        GlassBackdropService.Instance.BackdropUpdated += RefreshBrush;
        _scrollHost = FindScrollViewer();
        if (_scrollHost is not null) _scrollHost.ScrollChanged += OnScrollChanged;
        _lastWindowRect = GlassBehavior.ComputeWindowRect(this);
        _lastDpiX = VisualTreeHelper.GetDpi(this).DpiScaleX;
        InvalidateVisual();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        GlassBackdropService.Instance.BackdropUpdated -= RefreshBrush;
        if (_scrollHost is not null)
        {
            _scrollHost.ScrollChanged -= OnScrollChanged;
            _scrollHost = null;
        }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (GlassBackdropService.Instance.IsGlassActive)
        {
            _lastWindowRect = GlassBehavior.ComputeWindowRect(this);
            InvalidateVisual();
        }
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (GlassBackdropService.Instance.IsGlassActive)
        {
            _lastWindowRect = GlassBehavior.ComputeWindowRect(this);
            InvalidateVisual();
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _lastDpiX = newDpi.DpiScaleX;
        InvalidateVisual();
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (!GlassBackdropService.Instance.IsGlassActive || !IsVisible) return;
        var rect = GlassBehavior.ComputeWindowRect(this);
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (Math.Abs(rect.X - _lastWindowRect.X) > 0.5 ||
            Math.Abs(rect.Y - _lastWindowRect.Y) > 0.5 ||
            Math.Abs(rect.Width - _lastWindowRect.Width) > 0.5 ||
            Math.Abs(rect.Height - _lastWindowRect.Height) > 0.5 ||
            Math.Abs(dpi - _lastDpiX) > 0.001)
        {
            _lastWindowRect = rect;
            _lastDpiX = dpi;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var svc = GlassBackdropService.Instance;
        var w = ActualWidth;
        var h = ActualHeight;

        if (!svc.IsGlassActive)
        {
            // Flat mode: draw standard card background & border cleanly
            var rFlat = CornerRadius.TopLeft > 0 ? CornerRadius.TopLeft : 12;
            var bg = Background ?? TryFindResource("SurfaceBrush") as Brush ?? Brushes.Transparent;
            var bd = BorderBrush ?? TryFindResource("LineBrush") as Brush ?? Brushes.Transparent;
            dc.DrawRoundedRectangle(bg, new Pen(bd, 1), new Rect(0.5, 0.5, Math.Max(0, w - 1), Math.Max(0, h - 1)), rFlat, rFlat);
            return;
        }

        if (w <= 2 || h <= 2) return;

        var r = CornerRadius.TopLeft > 0 ? CornerRadius.TopLeft : GlassRadius.TopLeft;
        var clip = new RectangleGeometry(new Rect(0, 0, w, h), r, r);

        dc.PushClip(clip);
        if (svc.ShouldUseBlur && svc.BlurredBitmap is { } bmp)
        {
            var rect = GlassBehavior.ComputeWindowRect(this);
            var brush = new ImageBrush(bmp)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = svc.ScaleViewbox(rect),
                ViewportUnits = BrushMappingMode.RelativeToBoundingBox,
                Viewport = new Rect(0, 0, 1, 1),
                Stretch = Stretch.Fill
            };
            dc.DrawRectangle(brush, null, new Rect(0, 0, w, h));

            var tint = TintBrush ?? ResolveTintBrush(svc.IsGlassDark, IsSidebar);
            dc.DrawRectangle(tint, null, new Rect(0, 0, w, h));
        }
        else
        {
            // Solid fallback matching Light or Dark theme
            var fallback = ResolveFallbackBrush(svc.IsGlassDark, IsSidebar);
            dc.DrawRectangle(fallback, null, new Rect(0, 0, w, h));
        }

        // Top inner 1px specular highlight
        var topHighlight = TryFindResource("GlassTopHighlightBrush") as Brush
            ?? new SolidColorBrush(Color.FromArgb((byte)(svc.IsGlassDark ? 0x55 : 0xF2), 0xFF, 0xFF, 0xFF));
        dc.DrawLine(
            new Pen(topHighlight, 1),
            new Point(r * 0.65, 0.5),
            new Point(Math.Max(r * 0.65, w - r * 0.65), 0.5));
        dc.Pop();

        // Crisp 1px glass border
        var borderBrush = TryFindResource("GlassBorderBrush") as Brush
            ?? new SolidColorBrush(Color.FromArgb((byte)(svc.IsGlassDark ? 0x29 : 0xCC), 0xFF, 0xFF, 0xFF));
        dc.DrawRoundedRectangle(null, new Pen(borderBrush, 1), new Rect(0.5, 0.5, w - 1, h - 1), r, r);
    }

    private Brush ResolveTintBrush(bool isDark, bool isSidebar)
    {
        var effectiveOp = GlassBackdropService.Instance.EffectiveCardOpacity;
        var scaledOp = isSidebar ? effectiveOp * 0.90 : effectiveOp;
        byte alpha = (byte)Math.Clamp(Math.Round(scaledOp * (isDark ? 0.28 : 0.65) * 255.0), 0x09, 0xCC);
        var color = isDark
            ? Color.FromArgb(alpha, 0x12, 0x16, 0x22)
            : Color.FromArgb(alpha, 0xFF, 0xFF, 0xFF);
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private Brush ResolveFallbackBrush(bool isDark, bool isSidebar)
    {
        var key = isSidebar ? "GlassFallbackSidebarBrush" : "GlassFallbackBrush";
        if (TryFindResource(key) is Brush b) return b;
        return new SolidColorBrush(isDark
            ? (isSidebar ? Color.FromRgb(0x11, 0x13, 0x17) : Color.FromRgb(0x14, 0x18, 0x22))
            : (isSidebar ? Color.FromRgb(0xDD, 0xE7, 0xFF) : Color.FromRgb(0xE9, 0xF0, 0xFF)));
    }

    private ScrollViewer? FindScrollViewer()
    {
        var cur = VisualTreeHelper.GetParent(this);
        while (cur is not null)
        {
            if (cur is ScrollViewer sv) return sv;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    private void RefreshBrush() => Dispatcher.InvokeAsync(InvalidateVisual);
}
