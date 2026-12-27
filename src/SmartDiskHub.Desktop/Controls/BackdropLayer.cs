using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SmartDiskHub.Desktop.Controls;

/// <summary>
/// Renders the background wall behind the application:
/// - Default: geometric shapes over #5B8CF0 (Light) or #090A0D (Dark)
/// - Solid: user-chosen colour
/// - Image: custom monitor-decoded image with Fill/Fit/Centre/Tile &amp; Position
/// Plus optional dim overlay (0–80%).
/// </summary>
public sealed class BackdropLayer : FrameworkElement
{
    public static readonly DependencyProperty IsDarkProperty =
        DependencyProperty.Register(nameof(IsDark), typeof(bool), typeof(BackdropLayer),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BackgroundTypeProperty =
        DependencyProperty.Register(nameof(BackgroundType), typeof(string), typeof(BackdropLayer),
            new FrameworkPropertyMetadata("Default", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SolidColorProperty =
        DependencyProperty.Register(nameof(SolidColor), typeof(Color), typeof(BackdropLayer),
            new FrameworkPropertyMetadata(Color.FromRgb(0x5B, 0x8C, 0xF0), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CustomImageProperty =
        DependencyProperty.Register(nameof(CustomImage), typeof(BitmapSource), typeof(BackdropLayer),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ImageFitProperty =
        DependencyProperty.Register(nameof(ImageFit), typeof(string), typeof(BackdropLayer),
            new FrameworkPropertyMetadata("Fill", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ImagePositionProperty =
        DependencyProperty.Register(nameof(ImagePosition), typeof(string), typeof(BackdropLayer),
            new FrameworkPropertyMetadata("Centre", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DimAlphaProperty =
        DependencyProperty.Register(nameof(DimAlpha), typeof(double), typeof(BackdropLayer),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public bool IsDark { get => (bool)GetValue(IsDarkProperty); set => SetValue(IsDarkProperty, value); }
    public string BackgroundType { get => (string)GetValue(BackgroundTypeProperty); set => SetValue(BackgroundTypeProperty, value); }
    public Color SolidColor { get => (Color)GetValue(SolidColorProperty); set => SetValue(SolidColorProperty, value); }
    public BitmapSource? CustomImage { get => (BitmapSource?)GetValue(CustomImageProperty); set => SetValue(CustomImageProperty, value); }
    public string ImageFit { get => (string)GetValue(ImageFitProperty); set => SetValue(ImageFitProperty, value); }
    public string ImagePosition { get => (string)GetValue(ImagePositionProperty); set => SetValue(ImagePositionProperty, value); }
    public double DimAlpha { get => (double)GetValue(DimAlphaProperty); set => SetValue(DimAlphaProperty, value); }

    private static readonly SolidColorBrush DarkBaseBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x09, 0x0A, 0x0D)));
    private static readonly SolidColorBrush LightImageBaseBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x18, 0x20, 0x30)));
    private static readonly SolidColorBrush LightDefaultBaseBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x5B, 0x8C, 0xF0)));
    private static readonly SolidColorBrush DarkPillFill = Freeze(new SolidColorBrush(Color.FromRgb(0x2A, 0x2F, 0x45)));
    private static readonly Pen DarkPillPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF))), 1));
    private static readonly SolidColorBrush DarkE1Fill = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0x21, 0x3B)));
    private static readonly Pen DarkE1Pen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF))), 1));
    private static readonly SolidColorBrush DarkE2Fill = Freeze(new SolidColorBrush(Color.FromRgb(0x22, 0x30, 0x4F)));
    private static readonly Pen DarkE2Pen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0x29, 0xFF, 0xFF, 0xFF))), 1));
    private static readonly SolidColorBrush DarkE3Fill = Freeze(new SolidColorBrush(Color.FromRgb(0x1D, 0x2A, 0x4A)));
    private static readonly Pen DarkE3Pen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF))), 1));
    private static readonly SolidColorBrush LightPillFill = Freeze(new SolidColorBrush(Color.FromRgb(0xB8, 0xC8, 0xFF)));
    private static readonly Pen LightPillPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF))), 2));
    private static readonly SolidColorBrush LightE1Fill = Freeze(new SolidColorBrush(Color.FromRgb(0x3F, 0x6F, 0xE0)));
    private static readonly Pen LightE1Pen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF))), 1));
    private static readonly SolidColorBrush LightE2Fill = Freeze(new SolidColorBrush(Color.FromRgb(0x7F, 0xB2, 0xFF)));
    private static readonly Pen LightE2Pen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF))), 2));
    private static readonly SolidColorBrush LightE3Fill = Freeze(new SolidColorBrush(Color.FromRgb(0xA9, 0xE4, 0xFF)));
    private static readonly Pen LightE3Pen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF))), 2));

    private static T Freeze<T>(T freezable) where T : Freezable { freezable.Freeze(); return freezable; }

    public BackdropLayer()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        if (string.Equals(BackgroundType, "Solid", StringComparison.OrdinalIgnoreCase))
        {
            var solidBrush = Freeze(new SolidColorBrush(SolidColor));
            dc.DrawRectangle(solidBrush, null, new Rect(0, 0, w, h));
        }
        else if (string.Equals(BackgroundType, "Image", StringComparison.OrdinalIgnoreCase) && CustomImage is { } img)
        {
            dc.DrawRectangle(IsDark ? DarkBaseBrush : LightImageBaseBrush, null, new Rect(0, 0, w, h));
            DrawCustomImage(dc, img, w, h);
        }
        else
        {
            DrawDefaultShapes(dc, w, h);
        }

        if (DimAlpha > 0.001)
        {
            byte alpha = (byte)Math.Clamp(Math.Round(DimAlpha * 255.0), 0, 204);
            var dimBrush = Freeze(new SolidColorBrush(Color.FromArgb(alpha, 0, 0, 0)));
            dc.DrawRectangle(dimBrush, null, new Rect(0, 0, w, h));
        }
    }

    private void DrawCustomImage(DrawingContext dc, BitmapSource img, double w, double h)
    {
        var alignX = ImagePosition switch { "Left" => AlignmentX.Left, "Right" => AlignmentX.Right, _ => AlignmentX.Center };
        var alignY = ImagePosition switch { "Top" => AlignmentY.Top, "Bottom" => AlignmentY.Bottom, _ => AlignmentY.Center };

        if (string.Equals(ImageFit, "Tile", StringComparison.OrdinalIgnoreCase))
        {
            var brush = new ImageBrush(img)
            {
                TileMode = TileMode.Tile,
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new Rect(0, 0, Math.Max(1, img.Width), Math.Max(1, img.Height)),
                Stretch = Stretch.None
            };
            dc.DrawRectangle(brush, null, new Rect(0, 0, w, h));
            return;
        }

        var stretch = ImageFit switch
        {
            "Fit" => Stretch.Uniform,
            "Centre" => Stretch.None,
            _ => Stretch.UniformToFill
        };
        var imgBrush = new ImageBrush(img)
        {
            Stretch = stretch,
            AlignmentX = alignX,
            AlignmentY = alignY
        };
        dc.DrawRectangle(imgBrush, null, new Rect(0, 0, w, h));
    }

    private void DrawDefaultShapes(DrawingContext dc, double w, double h)
    {
        if (IsDark)
        {
            dc.DrawRectangle(DarkBaseBrush, null, new Rect(0, 0, w, h));
            DrawPill(dc, w, h, DarkPillFill, DarkPillPen);
            dc.DrawEllipse(DarkE1Fill, DarkE1Pen, new Point(w * 0.62, h * 0.58), 190, 190);
            dc.DrawEllipse(DarkE2Fill, DarkE2Pen, new Point(w * 0.14, h * 0.96), 260, 260);
            dc.DrawEllipse(DarkE3Fill, DarkE3Pen, new Point(w * 0.92, h * 0.06), 300, 300);
        }
        else
        {
            dc.DrawRectangle(LightDefaultBaseBrush, null, new Rect(0, 0, w, h));
            DrawPill(dc, w, h, LightPillFill, LightPillPen);
            dc.DrawEllipse(LightE1Fill, LightE1Pen, new Point(w * 0.62, h * 0.58), 190, 190);
            dc.DrawEllipse(LightE2Fill, LightE2Pen, new Point(w * 0.14, h * 0.96), 260, 260);
            dc.DrawEllipse(LightE3Fill, LightE3Pen, new Point(w * 0.92, h * 0.06), 300, 300);
        }
    }

    private static void DrawPill(DrawingContext dc, double w, double h, Brush fill, Pen pen)
    {
        var pillTransform = new TransformGroup();
        pillTransform.Children.Add(new RotateTransform(-12, 260, 60));
        pillTransform.Children.Add(new TranslateTransform(w * 0.30, h * 0.78));
        dc.PushTransform(pillTransform);
        dc.DrawRoundedRectangle(fill, pen, new Rect(0, 0, 520, 120), 60, 60);
        dc.Pop();
    }
}
