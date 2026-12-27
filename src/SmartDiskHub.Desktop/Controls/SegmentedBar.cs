using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SmartDiskHub.Desktop.Controls;

public sealed record SegmentedBarItem(string Label, double Fraction, Brush Color);

/// <summary>
/// Segmented horizontal capacity / breakdown bar with optional diagonal-hatched Free slot.
/// </summary>
public sealed class SegmentedBar : FrameworkElement
{
    public static readonly DependencyProperty SegmentsProperty =
        DependencyProperty.Register(nameof(Segments), typeof(IEnumerable<SegmentedBarItem>),
            typeof(SegmentedBar), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowFreeHatchProperty =
        DependencyProperty.Register(nameof(ShowFreeHatch), typeof(bool),
            typeof(SegmentedBar), new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BarHeightProperty =
        DependencyProperty.Register(nameof(BarHeight), typeof(double),
            typeof(SegmentedBar), new FrameworkPropertyMetadata(14d, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GapProperty =
        DependencyProperty.Register(nameof(Gap), typeof(double),
            typeof(SegmentedBar), new FrameworkPropertyMetadata(3d, FrameworkPropertyMetadataOptions.AffectsRender));

    public IEnumerable<SegmentedBarItem>? Segments
    {
        get => (IEnumerable<SegmentedBarItem>?)GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public bool ShowFreeHatch
    {
        get => (bool)GetValue(ShowFreeHatchProperty);
        set => SetValue(ShowFreeHatchProperty, value);
    }

    public double BarHeight
    {
        get => (double)GetValue(BarHeightProperty);
        set => SetValue(BarHeightProperty, value);
    }

    public double Gap
    {
        get => (double)GetValue(GapProperty);
        set => SetValue(GapProperty, value);
    }

    public SegmentedBar()
    {
        Services.ThemeService.SubscribeWeak(this, static el => el.InvalidateVisual());
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 200 : availableSize.Width, BarHeight);

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 2 || h <= 2) return;

        var items = Segments?.Where(s => s.Fraction > 0).ToList() ?? [];
        var line2 = TryFindResource("Line2Brush") as Brush ?? Brushes.DimGray;
        var x = 0d;
        var gap = Gap;
        var radius = Math.Min(3d, h / 2d);

        foreach (var seg in items)
        {
            var sw = Math.Max(4d, Math.Min(w - x, seg.Fraction * w - gap));
            if (x >= w) break;
            var rect = new Rect(x, 0, sw, h);
            dc.DrawRoundedRectangle(seg.Color, null, rect, radius, radius);
            x += sw + gap;
        }

        if (ShowFreeHatch && x < w - 2)
        {
            var freeRect = new Rect(x, 0.5, w - x, Math.Max(1, h - 1));
            var clip = new RectangleGeometry(freeRect, radius, radius);
            dc.PushClip(clip);
            var pen = new Pen(line2, 1);
            for (var d = -h; d < freeRect.Width + h; d += 6)
            {
                dc.DrawLine(pen, new Point(freeRect.X + d, freeRect.Bottom),
                    new Point(freeRect.X + d + h, freeRect.Top));
            }
            dc.Pop();
            dc.DrawRoundedRectangle(null, pen, freeRect, radius, radius);
        }
        else if (!ShowFreeHatch && x == 0)
        {
            var line = TryFindResource("LineBrush") as Brush ?? Brushes.DimGray;
            dc.DrawRoundedRectangle(line, null, new Rect(0, 0, w, h), radius, radius);
        }
    }
}
