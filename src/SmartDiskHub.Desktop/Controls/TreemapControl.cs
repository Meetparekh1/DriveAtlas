using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using SmartDiskHub.Desktop.Converters;
using SmartDiskHub.Desktop.Services;

namespace SmartDiskHub.Desktop.Controls;

public sealed record CategoryMixEntry(string Category, long Bytes, long FileCount, double Share);

public sealed record SystemPartEntry(string Name, string Description, string FullPath, long Bytes, string IconKey)
{
    public string SizeText => SizeFormatter.Format(Bytes);
}

public sealed record TreemapNode(
    string Name,
    string FullPath,
    string RelativePath,
    long Bytes,
    long FileCount,
    long FolderCount,
    double DrivePercent,
    double ParentPercent,
    string Category,
    double DominantShare,
    bool IsFolder,
    bool IsSystem,
    DateTimeOffset LastModified,
    long WeeklyDeltaBytes,
    long DuplicateBytes,
    int OldFilesCount,
    long OldFilesBytes,
    IReadOnlyList<CategoryMixEntry> TypeMix,
    IReadOnlyList<SystemPartEntry>? SystemParts = null)
{
    public string SizeText => SizeFormatter.Format(Bytes);
}

public static class AnalyzerCategoryPalette
{
    public static readonly string[] OrderedCategories =
        ["Video", "Images", "Code", "Documents", "Apps", "Archives", "Mixed", "System"];

    public static string ClassifyFile(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" or ".wmv" or ".flv" or ".m4v"
                or ".ts" or ".mpg" or ".mpeg" or ".3gp" or ".mp3" or ".wav" or ".flac" or ".aac"
                or ".ogg" or ".m4a" or ".opus" or ".wma"
                => "Video",
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp" or ".svg" or ".heic"
                or ".psd" or ".psb" or ".raw" or ".cr2" or ".nef" or ".arw" or ".dng" or ".ico" or ".tiff"
                => "Images",
            ".cs" or ".xaml" or ".js" or ".ts" or ".tsx" or ".jsx" or ".py" or ".java" or ".cpp"
                or ".c" or ".h" or ".hpp" or ".go" or ".rs" or ".json" or ".xml" or ".yaml" or ".yml"
                or ".sql" or ".html" or ".css" or ".scss" or ".ps1" or ".sh" or ".sln" or ".csproj"
                or ".vb" or ".php" or ".rb" or ".swift" or ".kt"
                => "Code",
            ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt"
                or ".md" or ".csv" or ".rtf" or ".odt" or ".epub" or ".log"
                => "Documents",
            ".exe" or ".msi" or ".dll" or ".appx" or ".msix" or ".bat" or ".cmd" or ".lnk"
                or ".jar" or ".pdb" or ".sys" or ".drv" or ".ocx" or ".apk" or ".ipa" or ".deb"
                => "Apps",
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".bz2" or ".xz" or ".iso"
                or ".cab" or ".zst" or ".img" or ".vhd" or ".vhdx"
                => "Archives",
            _ => "Other"
        };
    }

    public static (string Dominant, double Share) ResolveDominant(IReadOnlyDictionary<string, long> catBytes, long totalBytes)
    {
        if (totalBytes <= 0 || catBytes.Count == 0) return ("Mixed", 0);

        // Prefer colored categories over "Other"/"Mixed" so folders never turn plain grey when they hold real content
        var colored = catBytes
            .Where(kv => kv.Key is not ("Other" or "Mixed") && kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .ToList();

        if (colored.Count == 0) return ("Mixed", 0);
        var top = colored[0];
        var coloredSum = colored.Sum(kv => kv.Value);
        var shareOfTotal = top.Value / (double)totalBytes;
        var shareOfColored = coloredSum > 0 ? top.Value / (double)coloredSum : 0;
        return shareOfColored >= 0.34 ? (top.Key, Math.Max(shareOfTotal, shareOfColored * 0.65)) : ("Mixed", shareOfTotal);
    }

    public static Color GetColor(string category, FrameworkElement? resourceScope = null)
    {
        Color Resolve(string key, Color fallback)
        {
            if (resourceScope?.TryFindResource(key) is Color c) return c;
            if (System.Windows.Application.Current?.TryFindResource(key) is Color ac) return ac;
            return fallback;
        }

        return category.ToLowerInvariant() switch
        {
            "video" or "videos" or "media" => Resolve("WarnColor", Color.FromRgb(0xF3, 0xA9, 0x5B)),
            "images" or "image" or "photos" => Resolve("DangerColor", Color.FromRgb(0xF0, 0x70, 0x6A)),
            "code" or "dev" => Resolve("AccentColor", Color.FromRgb(0xC8, 0xF5, 0x3C)),
            "documents" or "docs" => Resolve("SystemAppsColor", Color.FromRgb(0x8B, 0x97, 0xFF)),
            "apps" or "apps/programs" or "programs" => Resolve("SuccessColor", Color.FromRgb(0x7E, 0xE2, 0xC4)),
            "archives" or "archive" => Color.FromRgb(0xE0, 0xB3, 0xFF),
            "system" => Resolve("UncategorizedColor", Color.FromRgb(0x7A, 0x80, 0x8D)),
            _ => Resolve("UncategorizedColor", Color.FromRgb(0x8E, 0x95, 0xA3))
        };
    }

    public static string GetDisplayLabel(string category) => category switch
    {
        "Apps" => "Apps / Programs",
        _ => category
    };

    public static string GetIconKey(string category, bool isFolder, bool isSystem)
    {
        if (isSystem) return "IconLock";
        return category switch
        {
            "Video" => "IconVideo",
            "Images" => "IconImage",
            "Code" => "IconCode",
            "Documents" => "IconFile",
            "Apps" => "IconDrive",
            "Archives" => "IconDuplicates",
            _ => isFolder ? "IconFolder" : "IconFile"
        };
    }
}

/// <summary>
/// Squarified treemap with muted category-tinted fills, 4px type-mix bottom bar,
/// progressive tile labels, hover tooltip, 220ms scale-and-fade zoom, and context menu.
/// </summary>
public sealed class TreemapControl : FrameworkElement
{
    public static readonly DependencyProperty ItemsProperty =
        DependencyProperty.Register(nameof(Items), typeof(IReadOnlyList<TreemapNode>),
            typeof(TreemapControl), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnItemsChanged));

    public static readonly DependencyProperty HighlightedCategoryProperty =
        DependencyProperty.Register(nameof(HighlightedCategory), typeof(string),
            typeof(TreemapControl), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SelectedNodeProperty =
        DependencyProperty.Register(nameof(SelectedNode), typeof(TreemapNode),
            typeof(TreemapControl), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ZoomNonceProperty =
        DependencyProperty.Register(nameof(ZoomNonce), typeof(int),
            typeof(TreemapControl), new PropertyMetadata(0, OnZoomNonceChanged));

    public IReadOnlyList<TreemapNode>? Items
    {
        get => (IReadOnlyList<TreemapNode>?)GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    public string? HighlightedCategory
    {
        get => (string?)GetValue(HighlightedCategoryProperty);
        set => SetValue(HighlightedCategoryProperty, value);
    }

    public TreemapNode? SelectedNode
    {
        get => (TreemapNode?)GetValue(SelectedNodeProperty);
        set => SetValue(SelectedNodeProperty, value);
    }

    public int ZoomNonce
    {
        get => (int)GetValue(ZoomNonceProperty);
        set => SetValue(ZoomNonceProperty, value);
    }

    public event Action<TreemapNode>? NodeClicked;
    public event Action<TreemapNode?>? NodeHovered;
    public event Action<TreemapNode, string>? NodeActionRequested;

    private readonly List<(Rect Rect, TreemapNode Node)> _layout = [];
    private TreemapNode? _hovered;
    private readonly ContextMenu _menu = new();
    private TreemapNode? _menuTarget;
    private static readonly CubicEase EaseEnter = CreateEase();

    private static CubicEase CreateEase()
    {
        var e = new CubicEase { EasingMode = EasingMode.EaseOut };
        e.Freeze();
        return e;
    }

    public TreemapControl()
    {
        ClipToBounds = true;
        Cursor = Cursors.Hand;
        Focusable = true;
        Motion.EnsureTransformGroup(this, 0.5, 0.5);
        ToolTipService.SetInitialShowDelay(this, 100);
        ToolTipService.SetShowDuration(this, 15000);
        BuildContextMenu();
        Loaded += (_, _) => PlayZoomIn();
        ThemeService.SubscribeWeak(this, static el => el.InvalidateVisual());
    }

    private void BuildContextMenu()
    {
        foreach (var (header, action) in new[]
                 {
                     ("Open in Explorer", "open"),
                     ("Copy path", "copy"),
                     ("Find duplicates here", "duplicates"),
                     ("Clean this folder", "clean"),
                     ("Exclude from index", "exclude")
                 })
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) =>
            {
                if (_menuTarget is not null) NodeActionRequested?.Invoke(_menuTarget, action);
            };
            _menu.Items.Add(item);
        }
        ContextMenu = _menu;
    }

    private static void OnItemsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TreemapControl tm)
        {
            tm._hovered = null;
            tm.ToolTip = null;
            tm.InvalidateVisual();
            if (tm.IsLoaded && e.NewValue is IReadOnlyList<TreemapNode> { Count: > 0 })
                tm.PlayZoomIn();
        }
    }

    private static void OnZoomNonceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TreemapControl tm && tm.IsLoaded) tm.PlayZoomIn();
    }

    public void PlayZoomIn()
    {
        if (Motion.CurrentMode == MotionMode.Off)
        {
            Opacity = 1;
            Motion.AnimateScaleAndTranslate(this, 1, 1, 0, 0, 0);
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var tg = Motion.EnsureTransformGroup(this, 0.5, 0.5);
            var scale = (ScaleTransform)tg.Children[0];
            if (Motion.CurrentMode == MotionMode.Reduced)
            {
                BeginAnimation(OpacityProperty, new DoubleAnimation(0.75, 1.0, TimeSpan.FromMilliseconds(140)) { EasingFunction = EaseEnter });
                scale.ScaleX = 1;
                scale.ScaleY = 1;
                return;
            }

            var dur = TimeSpan.FromMilliseconds(220);
            BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = EaseEnter });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1.0, dur) { EasingFunction = EaseEnter });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1.0, dur) { EasingFunction = EaseEnter });
        });
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pos = e.GetPosition(this);
        var hit = _layout.FirstOrDefault(x => x.Rect.Contains(pos)).Node;
        if (ReferenceEquals(hit, _hovered)) return;
        _hovered = hit;
        NodeHovered?.Invoke(hit);

        if (hit is not null)
        {
            ToolTip = BuildTooltip(hit);
        }
        else
        {
            ToolTip = null;
        }
        InvalidateVisual();
    }

    private StackPanel BuildTooltip(TreemapNode hit)
    {
        var panel = new StackPanel { MaxWidth = 340 };
        panel.Children.Add(new TextBlock
        {
            Text = hit.IsSystem ? "System (Protected OS & reserved files)" : hit.FullPath,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"{SizeFormatter.Format(hit.Bytes)} · {hit.DrivePercent:F1}% of drive · {hit.FileCount:N0} files",
            FontFamily = TryFindResource("MonoFont") as FontFamily ?? new FontFamily("Consolas"),
            FontSize = 11,
            Margin = new Thickness(0, 4, 0, 4),
            Foreground = TryFindResource("TextDimBrush") as Brush ?? Brushes.Gray
        });

        if (hit.TypeMix.Count > 0)
        {
            var top3 = string.Join(" · ", hit.TypeMix.Take(3).Select(t =>
                $"{AnalyzerCategoryPalette.GetDisplayLabel(t.Category)} {t.Share * 100:F0}%"));
            panel.Children.Add(new TextBlock
            {
                Text = $"Top types: {top3}",
                FontSize = 11,
                Foreground = TryFindResource("TextDimBrush") as Brush ?? Brushes.Gray
            });
        }

        if (Math.Abs(hit.WeeklyDeltaBytes) >= 1024 * 1024)
        {
            var pos = hit.WeeklyDeltaBytes > 0;
            panel.Children.Add(new TextBlock
            {
                Text = $"This week: {(pos ? "+" : "−")}{SizeFormatter.Format(Math.Abs(hit.WeeklyDeltaBytes))}",
                FontFamily = TryFindResource("MonoFont") as FontFamily ?? new FontFamily("Consolas"),
                FontSize = 11,
                Margin = new Thickness(0, 3, 0, 0),
                Foreground = TryFindResource(pos ? "DangerBrush" : "AccentBrush") as Brush ?? Brushes.LimeGreen
            });
        }

        panel.Children.Add(new TextBlock
        {
            Text = hit.IsSystem
                ? "Click to inspect system components"
                : hit.IsFolder ? "Click to zoom in · Right-click for actions" : "Right-click for actions",
            FontSize = 11,
            Margin = new Thickness(0, 4, 0, 0),
            Foreground = TryFindResource("AccentBrush") as Brush ?? Brushes.LimeGreen
        });
        return panel;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hovered is not null)
        {
            _hovered = null;
            ToolTip = null;
            NodeHovered?.Invoke(null);
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        var pos = e.GetPosition(this);
        var hit = _layout.FirstOrDefault(x => x.Rect.Contains(pos)).Node;
        if (hit is not null)
        {
            SelectedNode = hit;
            NodeClicked?.Invoke(hit);
        }
    }

    protected override void OnContextMenuOpening(ContextMenuEventArgs e)
    {
        var pos = Mouse.GetPosition(this);
        _menuTarget = _layout.FirstOrDefault(x => x.Rect.Contains(pos)).Node;
        if (_menuTarget is null || _menuTarget.IsSystem) e.Handled = true;
    }

    private static Color Blend(Color bg, Color tint, double amount) => Color.FromRgb(
        (byte)Math.Round(bg.R * (1 - amount) + tint.R * amount),
        (byte)Math.Round(bg.G * (1 - amount) + tint.G * amount),
        (byte)Math.Round(bg.B * (1 - amount) + tint.B * amount));

    private static Color Alpha(Color c, double a) =>
        Color.FromArgb((byte)Math.Clamp(Math.Round(a * 255), 0, 255), c.R, c.G, c.B);

    protected override void OnRender(DrawingContext dc)
    {
        _layout.Clear();
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 8 || h <= 8 || Items is not { Count: > 0 } raw) return;

        var items = raw.Where(x => x.Bytes > 0).OrderByDescending(x => x.Bytes).Take(32).ToList();
        if (items.Count == 0) return;

        var total = items.Sum(x => (double)x.Bytes);
        if (total <= 0) return;

        Squarify(items, new Rect(0, 0, w, h), total);

        var isGlass = GlassBackdropService.Instance.IsGlassActive;
        var isGlassDark = GlassBackdropService.Instance.IsGlassDark;
        var surface = TryFindResource("SurfaceColor") is Color sc ? sc : Color.FromRgb(22, 23, 26);
        var textBrush = TryFindResource("TextBrush") as Brush ?? Brushes.White;
        var dimBrush = TryFindResource("TextDimBrush") as Brush ?? Brushes.LightGray;
        var muteBrush = TryFindResource("TextMuteBrush") as Brush ?? Brushes.Gray;
        var uiFamily = TryFindResource("UiFont") as FontFamily ?? new FontFamily("Segoe UI");
        var monoFamily = TryFindResource("MonoFont") as FontFamily ?? new FontFamily("Consolas");
        var uiBold = new Typeface(uiFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var monoBold = new Typeface(monoFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var monoReg = new Typeface(monoFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        var filterCat = string.IsNullOrWhiteSpace(HighlightedCategory) ? null : HighlightedCategory;
        const double gap = 4d;

        foreach (var (rect, node) in _layout)
        {
            var r = new Rect(rect.X + gap / 2, rect.Y + gap / 2,
                Math.Max(0, rect.Width - gap), Math.Max(0, rect.Height - gap));
            if (r.Width < 3 || r.Height < 3) continue;

            var baseColor = AnalyzerCategoryPalette.GetColor(node.Category, this);
            var isHover = ReferenceEquals(node, _hovered);
            var isSelected = ReferenceEquals(node, SelectedNode);
            var isDimmed = filterCat is not null && !string.Equals(node.Category, filterCat, StringComparison.OrdinalIgnoreCase);

            var dominanceTint = Math.Clamp(0.12 + 0.10 * node.DominantShare, 0.12, 0.22);
            Brush fillBrush;
            Brush borderBrush;
            var isDimmedFill = false;

            if (isGlass)
            {
                // Glass mode: glass tint (#42FFFFFF Light / #0AFFFFFF Dark) + pure type colour at 12%+ (hover 26%)
                var typeAlpha = isHover ? 0.26 : (isGlassDark ? 0.12 + 0.06 * node.DominantShare : 0.15 + 0.08 * node.DominantShare);
                if (isDimmed) typeAlpha *= 0.30;
                fillBrush = new SolidColorBrush(Alpha(baseColor, typeAlpha));
                isDimmedFill = true;
                borderBrush = isHover || isSelected
                    ? new SolidColorBrush(baseColor)
                    : new SolidColorBrush(Alpha(baseColor, isDimmed ? 0.16 : 0.35));
            }
            else
            {
                var fillAmt = isHover ? 0.26 : dominanceTint;
                var fillCol = Blend(surface, baseColor, isDimmed ? fillAmt * 0.35 : fillAmt);
                fillBrush = new SolidColorBrush(fillCol);
                borderBrush = isHover || isSelected
                    ? new SolidColorBrush(baseColor)
                    : new SolidColorBrush(Blend(surface, baseColor, isDimmed ? 0.14 : 0.35));
            }

            var borderPen = new Pen(borderBrush, isHover || isSelected ? 1.5 : 1.0);
            var tileClip = new RectangleGeometry(r, 8, 8);
            dc.PushClip(tileClip);
            if (isDimmedFill)
            {
                var glassTint = isGlassDark ? Color.FromArgb(0x0A, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x42, 0xFF, 0xFF, 0xFF);
                dc.DrawRoundedRectangle(new SolidColorBrush(glassTint), null, r, 8, 8);
            }
            dc.DrawRoundedRectangle(fillBrush, borderPen, r, 8, 8);

            // 4px stacked type-mix bar along bottom of each tile
            if (r.Height >= 18 && r.Width >= 20 && node.TypeMix.Count > 0)
            {
                var barY = r.Bottom - 4;
                var bx = r.X;
                foreach (var mix in node.TypeMix)
                {
                    var segW = r.Width * mix.Share;
                    if (segW < 1) continue;
                    var segCol = AnalyzerCategoryPalette.GetColor(mix.Category, this);
                    var segBrush = new SolidColorBrush(isDimmed ? Alpha(segCol, 0.30) : Alpha(segCol, 0.85));
                    dc.DrawRectangle(segBrush, null, new Rect(bx, barY, segW + 0.5, 4));
                    bx += segW;
                }
            }

            if (r.Width >= 46 && r.Height >= 28)
            {
                if (isDimmed) dc.PushOpacity(0.35);

                // Top-right chip when relevant & space allows
                var chip = BuildTileChip(node);
                double reservedRight = 0;
                if (chip is not null && r.Width >= 210 && r.Height >= 58)
                {
                    var chipFt = new FormattedText(chip.Value.Text, CultureInfo.CurrentUICulture,
                        FlowDirection.LeftToRight, monoReg, 10.5, chip.Value.Fg, dpi);
                    var chipW = chipFt.Width + 14;
                    if (r.Width - chipW - 26 >= 75)
                    {
                        var chipRect = new Rect(r.Right - chipW - 10, r.Y + 8, chipW, 18);
                        dc.DrawRoundedRectangle(chip.Value.Bg, new Pen(chip.Value.Bd, 0.8), chipRect, 5, 5);
                        dc.DrawText(chipFt, new Point(chipRect.X + 7, chipRect.Y + 2));
                        reservedRight = chipW + 14;
                    }
                }

                // Top-left: type icon + folder name
                var iconKey = AnalyzerCategoryPalette.GetIconKey(node.Category, node.IsFolder, node.IsSystem);
                var iconOffset = 0d;
                if (TryFindResource(iconKey) is Geometry iconGeo && r.Width >= 60)
                {
                    var iconRect = iconGeo.Bounds;
                    if (iconRect.Width > 0 && iconRect.Height > 0)
                    {
                        var targetSize = 13d;
                        var scale = Math.Min(targetSize / iconRect.Width, targetSize / iconRect.Height);
                        dc.PushTransform(new TranslateTransform(r.X + 10, r.Y + 10));
                        dc.PushTransform(new ScaleTransform(scale, scale));
                        dc.PushTransform(new TranslateTransform(-iconRect.X, -iconRect.Y));
                        dc.DrawGeometry(null, new Pen(new SolidColorBrush(baseColor), 1.6 / scale)
                        {
                            StartLineCap = PenLineCap.Round,
                            EndLineCap = PenLineCap.Round,
                            LineJoin = PenLineJoin.Round
                        }, iconGeo);
                        dc.Pop();
                        dc.Pop();
                        dc.Pop();
                        iconOffset = 19d;
                    }
                }

                var maxNameW = Math.Max(12, r.Width - 20 - iconOffset - reservedRight);
                var nameFt = new FormattedText(node.Name, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    uiBold, 12.5, textBrush, dpi)
                {
                    MaxTextWidth = maxNameW,
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis
                };
                dc.DrawText(nameFt, new Point(r.X + 10 + iconOffset, r.Y + 8));

                // Bottom row: Size (mono, larger) + % of drive (left), file count (right)
                if (r.Height >= 54 && r.Width >= 82)
                {
                    var sizeText = SizeFormatter.Format(node.Bytes);
                    var sizeFt = new FormattedText(sizeText, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                        monoBold, 13.5, textBrush, dpi);
                    var bottomY = r.Bottom - 26;
                    dc.DrawText(sizeFt, new Point(r.X + 10, bottomY));

                    var leftUsed = 10 + sizeFt.Width;
                    if (r.Width >= 135)
                    {
                        var pctFt = new FormattedText($" {node.DrivePercent:F1}%", CultureInfo.CurrentUICulture,
                            FlowDirection.LeftToRight, monoReg, 11, dimBrush, dpi);
                        if (leftUsed + pctFt.Width + 12 < r.Width)
                        {
                            dc.DrawText(pctFt, new Point(r.X + leftUsed + 2, bottomY + 2));
                            leftUsed += pctFt.Width + 4;
                        }
                    }

                    if (r.Width >= 195 && !node.IsSystem)
                    {
                        var filesText = $"{node.FileCount:N0} file{(node.FileCount == 1 ? "" : "s")}";
                        var filesFt = new FormattedText(filesText, CultureInfo.CurrentUICulture,
                            FlowDirection.LeftToRight, monoReg, 10.5, muteBrush, dpi);
                        if (leftUsed + filesFt.Width + 18 < r.Width)
                            dc.DrawText(filesFt, new Point(r.Right - filesFt.Width - 10, bottomY + 2));
                    }
                }

                if (isDimmed) dc.Pop();
            }

            dc.Pop(); // tileClip
        }
    }

    private (string Text, Brush Fg, Brush Bg, Brush Bd)? BuildTileChip(TreemapNode node)
    {
        (Brush Fg, Brush Bg, Brush Bd) ResolveTone(string brushKey, Color fallback)
        {
            var fg = TryFindResource(brushKey) as Brush;
            var col = fg is SolidColorBrush scb ? scb.Color : fallback;
            return (fg ?? new SolidColorBrush(col), new SolidColorBrush(Alpha(col, 0.16)), new SolidColorBrush(Alpha(col, 0.40)));
        }

        if (Math.Abs(node.WeeklyDeltaBytes) >= 10 * 1024 * 1024)
        {
            var pos = node.WeeklyDeltaBytes > 0;
            var text = $"{(pos ? "+" : "−")}{SizeFormatter.Format(Math.Abs(node.WeeklyDeltaBytes))} this week";
            var (fg, bg, bd) = pos
                ? ResolveTone("DangerBrush", Color.FromRgb(0xF0, 0x70, 0x6A))
                : ResolveTone("SuccessBrush", Color.FromRgb(0x4D, 0xE0, 0xA5));
            return (text, fg, bg, bd);
        }
        if (node.DuplicateBytes >= 10 * 1024 * 1024)
        {
            var (fg, bg, bd) = ResolveTone("DangerBrush", Color.FromRgb(0xF0, 0x70, 0x6A));
            return ($"Duplicates {SizeFormatter.Format(node.DuplicateBytes)}", fg, bg, bd);
        }
        var ageDays = (DateTimeOffset.UtcNow - node.LastModified).TotalDays;
        if (node.IsFolder && !node.IsSystem && ageDays >= 365)
        {
            var yrs = Math.Max(1, (int)Math.Floor(ageDays / 365));
            var (fg, bg, bd) = ResolveTone("WarnBrush", Color.FromRgb(0xF3, 0xA9, 0x5B));
            return ($"Old: {yrs} yr{(yrs == 1 ? "" : "s")} untouched", fg, bg, bd);
        }
        return null;
    }

    private void Squarify(List<TreemapNode> items, Rect bounds, double totalValue)
    {
        if (items.Count == 0 || bounds.Width < 2 || bounds.Height < 2) return;
        if (items.Count == 1)
        {
            _layout.Add((bounds, items[0]));
            return;
        }

        double half = totalValue / 2.0;
        double acc = 0;
        int split = 1;
        for (int i = 0; i < items.Count - 1; i++)
        {
            acc += items[i].Bytes;
            split = i + 1;
            if (acc >= half) break;
        }

        var first = items.GetRange(0, split);
        var second = items.GetRange(split, items.Count - split);
        double firstSum = first.Sum(x => (double)x.Bytes);
        double ratio = Math.Clamp(firstSum / totalValue, 0.05, 0.95);

        if (bounds.Width >= bounds.Height)
        {
            var w1 = bounds.Width * ratio;
            Squarify(first, new Rect(bounds.X, bounds.Y, w1, bounds.Height), firstSum);
            Squarify(second, new Rect(bounds.X + w1, bounds.Y, bounds.Width - w1, bounds.Height), totalValue - firstSum);
        }
        else
        {
            var h1 = bounds.Height * ratio;
            Squarify(first, new Rect(bounds.X, bounds.Y, bounds.Width, h1), firstSum);
            Squarify(second, new Rect(bounds.X, bounds.Y + h1, bounds.Width, bounds.Height - h1), totalValue - firstSum);
        }
    }
}
