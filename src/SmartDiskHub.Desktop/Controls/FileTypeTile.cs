using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SmartDiskHub.Desktop.Controls;

/// <summary>
/// Large tinted file-type tile displaying the uppercase extension when preview is unavailable or offline.
/// </summary>
public sealed class FileTypeTile : Border
{
    public static readonly DependencyProperty FileNameProperty =
        DependencyProperty.Register(nameof(FileName), typeof(string), typeof(FileTypeTile),
            new PropertyMetadata("", (o, _) => ((FileTypeTile)o).UpdateTile()));

    public static readonly DependencyProperty SubtitleProperty =
        DependencyProperty.Register(nameof(Subtitle), typeof(string), typeof(FileTypeTile),
            new PropertyMetadata("", (o, _) => ((FileTypeTile)o).UpdateTile()));

    public string FileName
    {
        get => (string)GetValue(FileNameProperty);
        set => SetValue(FileNameProperty, value);
    }

    public string Subtitle
    {
        get => (string)GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public FileTypeTile()
    {
        CornerRadius = new CornerRadius(10);
        BorderThickness = new Thickness(1);
        UpdateTile();
        Services.ThemeService.SubscribeWeak(this, static el => ((FileTypeTile)el).UpdateTile());
    }

    public static (string Category, string ColorKey) Classify(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt" or ".md" or ".csv" or ".rtf"
                => ("Documents", "SystemAppsColor"),
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp" or ".svg" or ".heic" or ".psd" or ".raw"
                => ("Images", "DangerColor"),
            ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" or ".wav" or ".mp3" or ".flac" or ".m4a"
                => ("Video", "UserDataColor"),
            ".cs" or ".xaml" or ".json" or ".xml" or ".py" or ".js" or ".ts" or ".html" or ".css" or ".sql" or ".ps1" or ".yml" or ".yaml"
                => ("Code", "AccentColor"),
            _ => ("Other", "UncategorizedColor")
        };
    }

    private void UpdateTile()
    {
        var ext = Path.GetExtension(FileName).TrimStart('.').ToUpperInvariant();
        if (string.IsNullOrEmpty(ext)) ext = "FILE";
        if (ext.Length > 6) ext = ext[..6];

        var (_, colorKey) = Classify(FileName);
        var tint = TryFindResource(colorKey) is Color c ? c : Color.FromRgb(165, 166, 174);
        Background = new SolidColorBrush(Color.FromArgb(30, tint.R, tint.G, tint.B));
        BorderBrush = new SolidColorBrush(Color.FromArgb(80, tint.R, tint.G, tint.B));

        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        stack.Children.Add(new TextBlock
        {
            Text = ext,
            FontFamily = TryFindResource("MonoFont") as FontFamily ?? new FontFamily("Consolas"),
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(tint),
            HorizontalAlignment = HorizontalAlignment.Center
        });
        if (!string.IsNullOrWhiteSpace(Subtitle))
        {
            stack.Children.Add(new TextBlock
            {
                Text = Subtitle,
                FontSize = 11.5,
                Margin = new Thickness(0, 6, 0, 0),
                Foreground = TryFindResource("TextDimBrush") as Brush ?? Brushes.Gray,
                HorizontalAlignment = HorizontalAlignment.Center
            });
        }
        Child = stack;
    }
}
