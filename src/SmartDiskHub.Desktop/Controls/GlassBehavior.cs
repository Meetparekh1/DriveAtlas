using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SmartDiskHub.Desktop.Services;

namespace SmartDiskHub.Desktop.Controls;

/// <summary>
/// Attached translucent glass material for Card, SubCard, and floating Sidebar Border.
/// Aligns the cached blurred backdrop ImageBrush via TransformToAncestor(window) with ViewboxUnits=Absolute,
/// applies the exact ARGB glass tint (#42FFFFFF Light / #0AFFFFFF Dark), and refreshes on
/// LayoutUpdated (when bounds/origin change), SizeChanged, ScrollChanged, and DPI change.
/// </summary>
public static class GlassBehavior
{
    public static readonly DependencyProperty TintAlphaProperty =
        DependencyProperty.RegisterAttached("TintAlpha", typeof(double), typeof(GlassBehavior),
            new PropertyMetadata(0d, OnChanged));

    private sealed class TrackedState
    {
        public Action BackdropHandler = null!;
        public EventHandler LayoutHandler = null!;
        public ScrollChangedEventHandler ScrollHandler = null!;
        public Rect LastWindowRect;
        public double LastDpiX;
        public bool LastGlassActive;
        public bool LastIsDark;
        public bool LastShouldBlur;
    }

    private static readonly ConcurrentDictionary<Border, TrackedState> Tracked = new();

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
        var state = new TrackedState();
        state.BackdropHandler = () => border.Dispatcher.InvokeAsync(() => ApplyFrost(border, force: true));
        state.LayoutHandler = (_, _) => RefreshIfMoved(border, state);
        state.ScrollHandler = (_, _) => RefreshIfMoved(border, state);

        Tracked[border] = state;
        GlassBackdropService.Instance.BackdropUpdated += state.BackdropHandler;
        border.LayoutUpdated += state.LayoutHandler;
        if (FindAncestorScrollViewer(border) is { } sv)
            sv.ScrollChanged += state.ScrollHandler;
    }

    private static void Cleanup(Border border)
    {
        if (!Tracked.TryRemove(border, out var state)) return;
        GlassBackdropService.Instance.BackdropUpdated -= state.BackdropHandler;
        border.LayoutUpdated -= state.LayoutHandler;
        if (FindAncestorScrollViewer(border) is { } sv)
            sv.ScrollChanged -= state.ScrollHandler;
    }

    private static void OnBorderSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Border border && GlassBackdropService.Instance.IsGlassActive)
            ApplyFrost(border, force: true);
    }

    private static void OnBorderIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is Border border && (bool)e.NewValue && GlassBackdropService.Instance.IsGlassActive)
            border.Dispatcher.InvokeAsync(() => ApplyFrost(border, force: true));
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
        var rect = ComputeWindowRect(border);
        var dpi = VisualTreeHelper.GetDpi(border).DpiScaleX;

        if (!force && state is not null && state.LastGlassActive &&
            state.LastIsDark == isDark &&
            state.LastShouldBlur == useBlur &&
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
            state.LastWindowRect = rect;
            state.LastDpiX = dpi;
        }

        var group = new DrawingGroup
        {
            ClipGeometry = new RectangleGeometry(new Rect(0, 0, w, h))
        };

        if (useBlur && svc.BlurredBitmap is { } bmp)
        {
            // 1. Blurred backdrop slice aligned to panel's window rectangle (ViewboxUnits=Absolute)
            var imgBrush = new ImageBrush(bmp)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = svc.ScaleViewbox(rect),
                ViewportUnits = BrushMappingMode.RelativeToBoundingBox,
                Viewport = new Rect(0, 0, 1, 1),
                Stretch = Stretch.Fill
            };
            group.Children.Add(new GeometryDrawing(imgBrush, null, new RectangleGeometry(new Rect(0, 0, w, h))));

            // 2. Exact ARGB tint brush from spec: #42FFFFFF (26% Light), #38FFFFFF (22% Light sidebar),
            //    #0AFFFFFF (4% Dark), #09FFFFFF (3.5% Dark sidebar)
            var tintColor = isDark
                ? Color.FromArgb((byte)(isSidebar ? 0x09 : 0x0A), 0xFF, 0xFF, 0xFF)
                : Color.FromArgb((byte)(isSidebar ? 0x38 : 0x42), 0xFF, 0xFF, 0xFF);
            group.Children.Add(new GeometryDrawing(new SolidColorBrush(tintColor), null,
                new RectangleGeometry(new Rect(0, 0, w, h))));
        }
        else
        {
            // Solid fallback (Transparency off / Low mode / Tier < 2)
            var solid = isDark
                ? (isSidebar ? Color.FromRgb(0x11, 0x13, 0x17) : Color.FromRgb(0x14, 0x18, 0x22))
                : (isSidebar ? Color.FromRgb(0xDD, 0xE7, 0xFF) : Color.FromRgb(0xE9, 0xF0, 0xFF));
            group.Children.Add(new GeometryDrawing(new SolidColorBrush(solid), null,
                new RectangleGeometry(new Rect(0, 0, w, h))));
        }

        // 3. Subtle specular top edge glint (1px) — does not wash out center shapes
        var topColor = isDark ? Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF);
        var topGlint = new LinearGradientBrush(new GradientStopCollection
        {
            new(Colors.Transparent, 0.12),
            new(topColor, 0.50),
            new(Colors.Transparent, 0.88)
        }, new Point(0, 0), new Point(1, 0));
        group.Children.Add(new GeometryDrawing(null, new Pen(topGlint, 1.25),
            new LineGeometry(new Point(0, 0.6), new Point(w, 0.6))));

        // 4. Subtle bottom edge glint (1px)
        var botColor = isDark ? Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF);
        var botGlint = new LinearGradientBrush(new GradientStopCollection
        {
            new(Colors.Transparent, 0.25),
            new(botColor, 0.50),
            new(Colors.Transparent, 0.75)
        }, new Point(0, 0), new Point(1, 0));
        group.Children.Add(new GeometryDrawing(null, new Pen(botGlint, 1),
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
