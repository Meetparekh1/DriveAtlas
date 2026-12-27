using System.Windows;
using System.Windows.Media;

namespace SmartDiskHub.Desktop.Controls;

public sealed record ChartPoint(DateTimeOffset Timestamp, double Value);

/// <summary>
/// Minimalist flat line chart with dashed red limit line and faint danger band above limit (used for 24h Temperature).
/// </summary>
public sealed class LineChart : FrameworkElement
{
    public static readonly DependencyProperty PointsProperty =
        DependencyProperty.Register(nameof(Points), typeof(IReadOnlyList<ChartPoint>),
            typeof(LineChart), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LimitValueProperty =
        DependencyProperty.Register(nameof(LimitValue), typeof(double),
            typeof(LineChart), new FrameworkPropertyMetadata(70d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MinYProperty =
        DependencyProperty.Register(nameof(MinY), typeof(double),
            typeof(LineChart), new FrameworkPropertyMetadata(20d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaxYProperty =
        DependencyProperty.Register(nameof(MaxY), typeof(double),
            typeof(LineChart), new FrameworkPropertyMetadata(82d, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<ChartPoint>? Points
    {
        get => (IReadOnlyList<ChartPoint>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    public double LimitValue
    {
        get => (double)GetValue(LimitValueProperty);
        set => SetValue(LimitValueProperty, value);
    }

    public double MinY
    {
        get => (double)GetValue(MinYProperty);
        set => SetValue(MinYProperty, value);
    }

    public double MaxY
    {
        get => (double)GetValue(MaxYProperty);
        set => SetValue(MaxYProperty, value);
    }

    public LineChart()
    {
        Services.ThemeService.SubscribeWeak(this, static el => el.InvalidateVisual());
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 10 || h <= 10) return;

        var padTop = 8d;
        var padBottom = 10d;
        var plotH = Math.Max(10, h - padTop - padBottom);
        var min = MinY;
        var max = MaxY;

        if (Points is { Count: > 0 } pts)
        {
            min = Math.Min(min, pts.Min(p => p.Value) - 4);
            max = Math.Max(max, Math.Max(LimitValue + 8, pts.Max(p => p.Value) + 6));
        }
        var range = Math.Max(1, max - min);
        double MapY(double v) => padTop + plotH * (1d - (v - min) / range);

        // Danger band above LimitValue
        var limitY = Math.Clamp(MapY(LimitValue), padTop, padTop + plotH);
        var bandBrush = TryFindResource("DangerBandBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(24, 240, 112, 106));
        dc.DrawRectangle(bandBrush, null, new Rect(0, padTop, w, Math.Max(0, limitY - padTop)));

        var dangerBrush = TryFindResource("DangerBrush") as Brush ?? Brushes.IndianRed;
        var limitPen = new Pen(dangerBrush, 1.2) { DashStyle = new DashStyle([4, 4], 0) };
        dc.DrawLine(limitPen, new Point(0, limitY), new Point(w, limitY));

        if (Points is not { Count: > 0 } list) return;

        var accent = TryFindResource("AccentBrush") as Brush ?? Brushes.LimeGreen;
        var linePen = new Pen(accent, 1.9) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

        if (list.Count == 1)
        {
            var py = MapY(list[0].Value);
            dc.DrawLine(linePen, new Point(0, py), new Point(w, py));
            dc.DrawEllipse(accent, null, new Point(w - 4, py), 4, 4);
            return;
        }

        var geo = new StreamGeometry();
        Point lastPt = default;
        using (var ctx = geo.Open())
        {
            for (int i = 0; i < list.Count; i++)
            {
                var x = i / (double)(list.Count - 1) * (w - 6) + 2;
                var y = MapY(list[i].Value);
                var pt = new Point(x, y);
                if (i == 0) ctx.BeginFigure(pt, false, false);
                else ctx.LineTo(pt, true, false);
                lastPt = pt;
            }
        }
        geo.Freeze();
        dc.DrawGeometry(null, linePen, geo);

        var lastColor = list[^1].Value >= LimitValue ? dangerBrush : accent;
        var surface = TryFindResource("SurfaceBrush") as Brush ?? Brushes.Black;
        dc.DrawEllipse(lastColor, new Pen(surface, 1.5), lastPt, 4.2, 4.2);
    }
}
