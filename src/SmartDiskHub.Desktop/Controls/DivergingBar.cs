using System.Windows;
using System.Windows.Media;

namespace SmartDiskHub.Desktop.Controls;

public sealed record DivergingBarDatum(string Label, long DeltaBytes, string DeltaText, bool IsPositive);

/// <summary>
/// Diverging horizontal bar used for "What changed this week" (green right for growth, red left for shrink).
/// </summary>
public sealed class DivergingBar : FrameworkElement
{
    public static readonly DependencyProperty RatioProperty =
        DependencyProperty.Register(nameof(Ratio), typeof(double),
            typeof(DivergingBar), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsPositiveProperty =
        DependencyProperty.Register(nameof(IsPositive), typeof(bool),
            typeof(DivergingBar), new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Ratio
    {
        get => (double)GetValue(RatioProperty);
        set => SetValue(RatioProperty, value);
    }

    public bool IsPositive
    {
        get => (bool)GetValue(IsPositiveProperty);
        set => SetValue(IsPositiveProperty, value);
    }

    public DivergingBar()
    {
        Height = 8;
        Services.ThemeService.SubscribeWeak(this, static el => el.InvalidateVisual());
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 4 || h <= 2) return;

        var mid = w / 2d;
        var line2 = TryFindResource("Line2Brush") as Brush ?? Brushes.DimGray;
        dc.DrawLine(new Pen(line2, 1), new Point(mid, 0), new Point(mid, h));

        var clamped = Math.Clamp(Math.Abs(Ratio), 0d, 1d);
        if (clamped <= 0.001) return;

        var barW = Math.Max(4d, clamped * (mid - 2));
        var brush = TryFindResource(IsPositive ? "AccentBrush" : "DangerBrush") as Brush
            ?? (IsPositive ? Brushes.LimeGreen : Brushes.IndianRed);
        var rect = IsPositive
            ? new Rect(mid + 1, 0, barW, h)
            : new Rect(mid - 1 - barW, 0, barW, h);
        dc.DrawRoundedRectangle(brush, null, rect, 2, 2);
    }
}
