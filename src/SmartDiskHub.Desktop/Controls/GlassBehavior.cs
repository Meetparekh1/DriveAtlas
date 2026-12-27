using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SmartDiskHub.Desktop.Services;

namespace SmartDiskHub.Desktop.Controls;

/// <summary>
/// Attached translucent glass material for Card, SubCard, and floating Sidebar Border.
/// Uses ConditionalWeakTable + WeakReference closures so unloaded pages are GC-collected immediately.
/// </summary>
public static class GlassBehavior
{
    public static readonly DependencyProperty TintAlphaProperty =
        DependencyProperty.RegisterAttached("TintAlpha", typeof(double), typeof(GlassBehavior),
            new PropertyMetadata(0d, OnChanged));

    private sealed class TrackedState
    {
        public WeakReference<Border> BorderRef = null!;
        public WeakReference<ScrollViewer>? ScrollRef;
        public Action BackdropHandler = null!;
        public EventHandler LayoutHandler = null!;
        public ScrollChangedEventHandler ScrollHandler = null!;
        public Rect LastWindowRect;
        public double LastDpiX;
        public bool LastGlassActive;
        public bool LastIsDark;
        public bool LastShouldBlur;
        public double LastEffectiveOpacity;
    }

    private static readonly ConditionalWeakTable<Border, TrackedState> Tracked = new();

    private static readonly Pen DarkTopGlintPen = CreateGlintPen(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF), 1.25, 0.12, 0.88);
    private static readonly Pen LightTopGlintPen = CreateGlintPen(Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF), 1.25, 0.12, 0.88);
    private static readonly Pen DarkBotGlintPen = CreateGlintPen(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF), 1.0, 0.25, 0.75);
    private static readonly Pen LightBotGlintPen = CreateGlintPen(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF), 1.0, 0.25, 0.75);

    private static readonly SolidColorBrush DarkSidebarFallbackBrush = FreezeBrush(Color.FromArgb(0xCC, 0x14, 0x18, 0x22));
    private static readonly SolidColorBrush DarkCardFallbackBrush = FreezeBrush(Color.FromArgb(0xD8, 0x14, 0x18, 0x22));
    private static readonly SolidColorBrush LightSidebarFallbackBrush = FreezeBrush(Color.FromArgb(0xBF, 0xF4, 0xF7, 0xFF));
    private static readonly SolidColorBrush LightCardFallbackBrush = FreezeBrush(Color.FromArgb(0xCC, 0xF4, 0xF7, 0xFF));

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Pen CreateGlintPen(Color center, double thickness, double start, double end)
    {
        var lgb = new LinearGradientBrush(new GradientStopCollection
        {
            new(Colors.Transparent, start),
            new(center, 0.50),
            new(Colors.Transparent, end)
        }, new Point(0, 0), new Point(1, 0));
        lgb.Freeze();
        var pen = new Pen(lgb, thickness);
        pen.Freeze();
        return pen;
    }

    public static double GetTintAlpha(DependencyObject obj) => (double)obj.GetValue(TintAlphaProperty);
    public static void SetTintAlpha(DependencyObject obj, double value) => obj.SetValue(TintAlphaProperty, value);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Border border) return;
        border.Loaded -= OnBorderLoaded;
        border.Unloaded -= OnBorderUnloaded;
        border.SizeChanged -= OnBorderSizeChanged;
        border.IsVisibleChanged -= OnBorderIsVisibleChanged;

        if ((double)e.NewValue > 0)
        {
            border.Loaded += OnBorderLoaded;
            border.Unloaded += OnBorderUnloaded;
            border.SizeChanged += OnBorderSizeChanged;
            border.IsVisibleChanged += OnBorderIsVisibleChanged;
            if (border.IsLoaded)
            {
                EnsureSubscribed(border);
                ApplyFrost(border);
            }
        }
        else
        {
            Cleanup(border);
            border.ClearValue(Border.BackgroundProperty);
        }
    }

    private static void OnBorderLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Border border) return;
        EnsureSubscribed(border);
        ApplyFrost(border);
    }

    private static void OnBorderUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border border) Cleanup(border);
    }

    private static void EnsureSubscribed(Border border)
    {
        Cleanup(border);
        var borderRef = new WeakReference<Border>(border);
        var state = new TrackedState { BorderRef = borderRef };
        state.BackdropHandler = () =>
        {
            if (borderRef.TryGetTarget(out var b))
                b.Dispatcher.InvokeAsync(() => ApplyFrost(b, force: true));
            else
                GlassBackdropService.Instance.BackdropUpdated -= state.BackdropHandler;
        };
        state.LayoutHandler = (_, _) =>
        {
            if (borderRef.TryGetTarget(out var b))
                RefreshIfMoved(b, state);
        };
        state.ScrollHandler = (_, _) =>
        {
            if (borderRef.TryGetTarget(out var b))
                RefreshIfMoved(b, state);
        };

        Tracked.AddOrUpdate(border, state);
        GlassBackdropService.Instance.BackdropUpdated += state.BackdropHandler;
        border.LayoutUpdated += state.LayoutHandler;
        if (FindAncestorScrollViewer(border) is { } sv)
        {
            state.ScrollRef = new WeakReference<ScrollViewer>(sv);
            sv.ScrollChanged += state.ScrollHandler;
        }
    }

    private static void Cleanup(Border border)
    {
        if (!Tracked.TryGetValue(border, out var state)) return;
        Tracked.Remove(border);
        GlassBackdropService.Instance.BackdropUpdated -= state.BackdropHandler;
        border.LayoutUpdated -= state.LayoutHandler;
        if (state.ScrollRef is not null && state.ScrollRef.TryGetTarget(out var sv))
            sv.ScrollChanged -= state.ScrollHandler;
        state.ScrollRef = null;
    }

    private static void OnBorderSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Border border && GlassBackdropService.Instance.IsGlassActive)
            ApplyFrost(border, force: true);
    }

    private static void OnBorderIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        // Synchronous apply so switching tools never flashes blank cards for 1–2 frames.
        if (sender is Border border && (bool)e.NewValue && GlassBackdropService.Instance.IsGlassActive)
            ApplyFrost(border, force: true);
    }

    private static void RefreshIfMoved(Border border, TrackedState state)
    {
        var svc = GlassBackdropService.Instance;
        if (!svc.IsGlassActive)
        {
            if (state.LastGlassActive) ApplyFrost(border, force: true);
            return;
        }
        if (!border.IsVisible || border.ActualWidth <= 2 || border.ActualHeight <= 2) return;

        var rect = ComputeWindowRect(border);
        var dpi = VisualTreeHelper.GetDpi(border).DpiScaleX;
        if (state.LastGlassActive &&
            state.LastIsDark == svc.IsGlassDark &&
            state.LastShouldBlur == svc.ShouldUseBlur &&
            Math.Abs(state.LastEffectiveOpacity - svc.EffectiveCardOpacity) < 0.005 &&
            Math.Abs(state.LastDpiX - dpi) < 0.001 &&
            Math.Abs(state.LastWindowRect.X - rect.X) < 0.5 &&
            Math.Abs(state.LastWindowRect.Y - rect.Y) < 0.5 &&
            Math.Abs(state.LastWindowRect.Width - rect.Width) < 0.5 &&
            Math.Abs(state.LastWindowRect.Height - rect.Height) < 0.5)
        {
            return;
        }
        ApplyFrost(border, force: true);
    }

    internal static Rect ComputeWindowRect(FrameworkElement element)
    {
        var w = element.ActualWidth;
        var h = element.ActualHeight;
        try
        {
            var win = Window.GetWindow(element);
            if (win is not null && win.IsVisible)
            {
                var origin = element.TransformToAncestor(win).Transform(new Point(0, 0));
                return new Rect(origin.X, origin.Y, w, h);
            }
        }
        catch { }
        return new Rect(0, 0, w, h);
    }

    private static ScrollViewer? FindAncestorScrollViewer(DependencyObject child)
    {
        var cur = VisualTreeHelper.GetParent(child);
        while (cur is not null)
        {
            if (cur is ScrollViewer sv) return sv;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    public static void ApplyFrost(Border border, bool force = false)
    {
        var svc = GlassBackdropService.Instance;
        Tracked.TryGetValue(border, out var state);

        if (!svc.IsGlassActive)
        {
            if (state is not null) state.LastGlassActive = false;
            border.ClearValue(Border.BackgroundProperty);
            return;
        }

        var alpha = GetTintAlpha(border);
        if (alpha <= 0)
        {
            border.ClearValue(Border.BackgroundProperty);
            return;
        }

        var w = border.ActualWidth;
        var h = border.ActualHeight;
        if (w <= 2 || h <= 2) return;

        var isDark = svc.IsGlassDark;
        var isSidebar = alpha < 0.36;
        var useBlur = svc.ShouldUseBlur;
        var effectiveOp = svc.EffectiveCardOpacity;
        var rect = ComputeWindowRect(border);
        var dpi = VisualTreeHelper.GetDpi(border).DpiScaleX;

        if (!force && state is not null && state.LastGlassActive &&
            state.LastIsDark == isDark &&
            state.LastShouldBlur == useBlur &&
            Math.Abs(state.LastEffectiveOpacity - effectiveOp) < 0.005 &&
            Math.Abs(state.LastDpiX - dpi) < 0.001 &&
            Math.Abs(state.LastWindowRect.X - rect.X) < 0.5 &&
            Math.Abs(state.LastWindowRect.Y - rect.Y) < 0.5 &&
            Math.Abs(state.LastWindowRect.Width - w) < 0.5 &&
            Math.Abs(state.LastWindowRect.Height - h) < 0.5)
        {
            return;
        }

        if (state is not null)
        {
            state.LastGlassActive = true;
            state.LastIsDark = isDark;
            state.LastShouldBlur = useBlur;
            state.LastEffectiveOpacity = effectiveOp;
            state.LastWindowRect = rect;
            state.LastDpiX = dpi;
        }

        var fullRect = new RectangleGeometry(new Rect(0, 0, w, h));
        var group = new DrawingGroup
        {
            ClipGeometry = fullRect
        };

        if (useBlur && svc.BlurredBitmap is { } bmp)
        {
            var imgBrush = new ImageBrush(bmp)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = svc.ScaleViewbox(rect),
                ViewportUnits = BrushMappingMode.RelativeToBoundingBox,
                Viewport = new Rect(0, 0, 1, 1),
                Stretch = Stretch.Fill
            };
            group.Children.Add(new GeometryDrawing(imgBrush, null, fullRect));

            // Use ContrastEnforcementService's EffectiveCardOpacity instead of hardcoded alphas.
            var scaledOp = isSidebar ? effectiveOp * 0.90 : effectiveOp;
            byte tintAlpha = (byte)Math.Clamp(Math.Round(scaledOp * (isDark ? 0.28 : 0.65) * 255.0), 0x09, 0xCC);
            var tintColor = isDark
                ? Color.FromArgb(tintAlpha, 0x12, 0x16, 0x22)
                : Color.FromArgb(tintAlpha, 0xFF, 0xFF, 0xFF);
            group.Children.Add(new GeometryDrawing(FreezeBrush(tintColor), null, fullRect));
        }
        else
        {
            var fallback = isDark
                ? (isSidebar ? DarkSidebarFallbackBrush : DarkCardFallbackBrush)
                : (isSidebar ? LightSidebarFallbackBrush : LightCardFallbackBrush);
            group.Children.Add(new GeometryDrawing(fallback, null, fullRect));
        }

        // Cached frozen specular top & bottom glints
        group.Children.Add(new GeometryDrawing(null, isDark ? DarkTopGlintPen : LightTopGlintPen,
            new LineGeometry(new Point(0, 0.6), new Point(w, 0.6))));
        group.Children.Add(new GeometryDrawing(null, isDark ? DarkBotGlintPen : LightBotGlintPen,
            new LineGeometry(new Point(0, h - 0.5), new Point(w, h - 0.5))));

        var brush = new DrawingBrush(group)
        {
            ViewboxUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, w, h),
            ViewportUnits = BrushMappingMode.RelativeToBoundingBox,
            Viewport = new Rect(0, 0, 1, 1),
            Stretch = Stretch.Fill
        };
        brush.Freeze();
        border.Background = brush;
    }
}
