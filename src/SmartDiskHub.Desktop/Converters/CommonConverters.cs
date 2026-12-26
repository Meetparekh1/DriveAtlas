using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace SmartDiskHub.Desktop.Converters;

public sealed class NullToCollapsedConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var invert = parameter is "invert";
        var isEmpty = value is null || (value is string s && string.IsNullOrWhiteSpace(s));
        var visible = invert ? isEmpty : !isEmpty;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var b = value is true;
        if (parameter is "invert") b = !b;
        return b ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Visibility.Visible;
}

public sealed class EqualityToTagConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Equals(value?.ToString(), parameter?.ToString()) ? "Active" : "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class EqualityToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Equals(value?.ToString(), parameter?.ToString());

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? parameter?.ToString() ?? Binding.DoNothing : Binding.DoNothing;
}

public sealed class EqualityToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Equals(value?.ToString(), parameter?.ToString()) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class CountToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var count = value is int i ? i : 0;
        var invert = parameter is "invert";
        var visible = invert ? count == 0 : count > 0;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BadgeToneConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var tone = value?.ToString()?.ToLowerInvariant() ?? "neutral";
        var role = parameter?.ToString() ?? "fg";
        var app = System.Windows.Application.Current;
        if (app is null) return Brushes.Gray;
        return (tone, role) switch
        {
            ("ok" or "connected" or "healthy" or "done" or "uploaded" or "safe" or "on" or "good", "fg") =>
                app.TryFindResource("AccentBrush") as Brush ?? Brushes.LimeGreen,
            ("ok" or "connected" or "healthy" or "done" or "uploaded" or "safe" or "on" or "good", "bg") =>
                app.TryFindResource("AccentSoftBrush") as Brush ?? Brushes.Transparent,
            ("ok" or "connected" or "healthy" or "done" or "uploaded" or "safe" or "on" or "good", "bd") =>
                app.TryFindResource("AccentBorderBrush") as Brush ?? Brushes.LimeGreen,

            ("warn" or "watch" or "paused" or "review", "fg") =>
                app.TryFindResource("UserDataBrush") as Brush ?? Brushes.Orange,
            ("warn" or "watch" or "paused" or "review", "bg") =>
                app.TryFindResource("WarnSoftBrush") as Brush ?? Brushes.Transparent,
            ("warn" or "watch" or "paused" or "review", "bd") =>
                app.TryFindResource("WarnBorderBrush") as Brush ?? Brushes.Orange,

            ("error" or "failed" or "danger" or "offline-error" or "warning", "fg") =>
                app.TryFindResource("DangerBrush") as Brush ?? Brushes.IndianRed,
            ("error" or "failed" or "danger" or "offline-error" or "warning", "bg") =>
                app.TryFindResource("DangerSoftBrush") as Brush ?? Brushes.Transparent,
            ("error" or "failed" or "danger" or "offline-error" or "warning", "bd") =>
                app.TryFindResource("DangerBorderBrush") as Brush ?? Brushes.IndianRed,

            (_, "fg") => app.TryFindResource("TextDimBrush") as Brush ?? Brushes.Gray,
            (_, "bg") => Brushes.Transparent,
            _ => app.TryFindResource("Line2Brush") as Brush ?? Brushes.DimGray
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class IconGeometryConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string key && System.Windows.Application.Current?.TryFindResource(key) is Geometry g)
            return g;
        return null;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class SelectedBorderBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var active = value is bool b ? b : Equals(value?.ToString(), parameter?.ToString());
        var app = System.Windows.Application.Current;
        return (active ? app?.TryFindResource("AccentBrush") : app?.TryFindResource("LineBrush")) as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class DeltaToneBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var pos = value is true;
        var app = System.Windows.Application.Current;
        return (pos ? app?.TryFindResource("AccentBrush") : app?.TryFindResource("DangerBrush")) as Brush ?? Brushes.LimeGreen;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class RunStripBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var app = System.Windows.Application.Current;
        return value?.ToString() switch
        {
            "ok" => app?.TryFindResource("AccentBrush") as Brush ?? Brushes.LimeGreen,
            "bad" => app?.TryFindResource("DangerBrush") as Brush ?? Brushes.IndianRed,
            _ => app?.TryFindResource("Line2Brush") as Brush ?? Brushes.DimGray
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class HexStringToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string hex && !string.IsNullOrWhiteSpace(hex))
        {
            try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); }
            catch { }
        }
        return Brushes.Transparent;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public static class SizeFormatter
{
    public static string Format(long bytes)
    {
        if (bytes < 0) return "−" + Format(-bytes);
        if (bytes == 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes:N0} B" : value >= 100 ? $"{value:F0} {units[unit]}" : $"{value:F1} {units[unit]}";
    }

    public static (string Number, string Unit) Split(long bytes)
    {
        var formatted = Format(bytes);
        var idx = formatted.LastIndexOf(' ');
        return idx < 0 ? (formatted, "") : (formatted[..idx], formatted[(idx + 1)..]);
    }
}
