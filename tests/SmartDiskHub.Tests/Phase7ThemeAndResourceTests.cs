using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;
using SmartDiskHub.Desktop.Services;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class Phase7ThemeAndResourceTests
{
    private static readonly string[] ThemeNames = ["Dark.xaml", "Light.xaml", "Glass.xaml", "GlassDark.xaml", "HighContrast.xaml"];
    private static readonly string[] SharedDictionaries = ["Controls.xaml", "Icons.xaml", "Motion.xaml", "Tokens.xaml"];

    private static string FindDesktopDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "SmartDiskHub.Desktop");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate src/SmartDiskHub.Desktop from test base directory.");
    }

    private static HashSet<string> ExtractDefinedKeys(string xamlPath)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var doc = XDocument.Load(xamlPath);
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        foreach (var el in doc.Descendants())
        {
            var keyAttr = el.Attribute(xNs + "Key");
            if (keyAttr is not null && !string.IsNullOrWhiteSpace(keyAttr.Value))
                keys.Add(keyAttr.Value);
        }
        return keys;
    }

    private static Dictionary<string, string> ExtractColorHexValues(string xamlPath)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var doc = XDocument.Load(xamlPath);
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        foreach (var el in doc.Descendants())
        {
            if (el.Name.LocalName != "Color") continue;
            var key = el.Attribute(xNs + "Key")?.Value;
            var val = el.Value.Trim();
            if (!string.IsNullOrWhiteSpace(key) && val.StartsWith('#'))
                map[key] = val;
        }
        return map;
    }

    [Fact]
    public void AllThemeDictionaries_HaveIdenticalKeys_AndContainRequiredPhase7Keys()
    {
        var desktopDir = FindDesktopDir();
        var themesDir = Path.Combine(desktopDir, "Themes");

        var themeKeys = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var theme in ThemeNames)
        {
            var path = Path.Combine(themesDir, theme);
            Assert.True(File.Exists(path), $"Missing theme dictionary: {path}");
            themeKeys[theme] = ExtractDefinedKeys(path);
        }

        // Required Phase 7 keys in ALL five themes
        string[] requiredKeys =
        [
            "SurfaceMutedBrush", "SurfaceMutedColor",
            "SuccessBrush", "SuccessColor",
            "WarnBrush", "WarnColor",
            "DangerBrush", "DangerColor",
            "AccentBrush", "AccentSoftBrush", "AccentBorderBrush", "OnAccentBrush",
            "TabUnderlineBrush", "PrimaryBtnBgBrush", "PrimaryBtnBorderBrush", "PrimaryBtnFgBrush"
        ];

        foreach (var theme in ThemeNames)
        {
            foreach (var req in requiredKeys)
            {
                Assert.True(themeKeys[theme].Contains(req),
                    $"Theme '{theme}' is missing required key '{req}'.");
            }
        }

        // Union of all keys defined in any theme must exist in ALL five themes
        var union = new HashSet<string>(StringComparer.Ordinal);
        foreach (var set in themeKeys.Values) union.UnionWith(set);

        var missing = new List<string>();
        foreach (var theme in ThemeNames)
        {
            foreach (var key in union)
            {
                if (!themeKeys[theme].Contains(key))
                    missing.Add($"{theme}: missing '{key}'");
            }
        }

        Assert.True(missing.Count == 0,
            "Theme dictionaries have mismatched keys:\n" + string.Join("\n", missing));
    }

    [Fact]
    public void EveryXamlResourceReference_ExistsInSharedOrAllFiveThemes()
    {
        var desktopDir = FindDesktopDir();
        var themesDir = Path.Combine(desktopDir, "Themes");

        var sharedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var shared in SharedDictionaries)
            sharedKeys.UnionWith(ExtractDefinedKeys(Path.Combine(themesDir, shared)));

        sharedKeys.UnionWith(ExtractDefinedKeys(Path.Combine(desktopDir, "App.xaml")));

        var themeKeySets = ThemeNames.ToDictionary(
            t => t,
            t => ExtractDefinedKeys(Path.Combine(themesDir, t)),
            StringComparer.OrdinalIgnoreCase);

        var refRegex = new Regex(@"\{(?:Static|Dynamic)Resource\s+(?:ResourceKey=)?([A-Za-z0-9_.\-]+)\}",
            RegexOptions.Compiled);

        var xamlFiles = Directory.EnumerateFiles(desktopDir, "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                        !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase));

        var missing = new List<string>();
        foreach (var file in xamlFiles)
        {
            var rel = Path.GetRelativePath(desktopDir, file);
            var text = File.ReadAllText(file);
            var localKeys = ExtractDefinedKeys(file);
            foreach (Match m in refRegex.Matches(text))
            {
                var key = m.Groups[1].Value;
                if (sharedKeys.Contains(key) || localKeys.Contains(key))
                    continue;

                var missingThemes = ThemeNames.Where(t => !themeKeySets[t].Contains(key)).ToList();
                if (missingThemes.Count > 0)
                    missing.Add($"{rel} references '{key}' (missing in: {string.Join(", ", missingThemes)})");
            }
        }

        Assert.True(missing.Count == 0,
            "Unresolved XAML resource references found:\n" + string.Join("\n", missing.Distinct()));
    }

    [Fact]
    public void FlatThemes_MeetWcagAA_45To1_ForTextAndSemanticColors()
    {
        var desktopDir = FindDesktopDir();
        var themesDir = Path.Combine(desktopDir, "Themes");

        foreach (var theme in new[] { "Dark.xaml", "Light.xaml" })
        {
            var colors = ExtractColorHexValues(Path.Combine(themesDir, theme));
            var surface = (Color)ColorConverter.ConvertFromString(colors["SurfaceColor"]);
            var surfaceLum = ContrastEnforcementService.RelativeLuminance(surface);

            foreach (var fgKey in new[] { "TextColor", "TextDimColor", "TextMuteColor", "SuccessColor", "WarnColor", "DangerColor" })
            {
                var fg = (Color)ColorConverter.ConvertFromString(colors[fgKey]);
                var ratio = ContrastEnforcementService.ContrastRatio(ContrastEnforcementService.RelativeLuminance(fg), surfaceLum);
                Assert.True(ratio >= 4.5, $"{theme} {fgKey} ({colors[fgKey]}) on SurfaceColor ({colors["SurfaceColor"]}) contrast {ratio:F2} < 4.5:1");
            }
        }

        // Also check all AccentOption pairs for both Dark and Light
        foreach (var accent in ThemeService.Accents)
        {
            var darkBg = ContrastEnforcementService.RelativeLuminance((Color)ColorConverter.ConvertFromString(accent.DarkHex));
            var darkOn = ContrastEnforcementService.RelativeLuminance((Color)ColorConverter.ConvertFromString(accent.DarkOnHex));
            Assert.True(ContrastEnforcementService.ContrastRatio(darkBg, darkOn) >= 4.5,
                $"Accent {accent.Name} Dark OnAccent contrast < 4.5");

            var lightBg = ContrastEnforcementService.RelativeLuminance((Color)ColorConverter.ConvertFromString(accent.LightHex));
            var lightOn = ContrastEnforcementService.RelativeLuminance((Color)ColorConverter.ConvertFromString(accent.LightOnHex));
            Assert.True(ContrastEnforcementService.ContrastRatio(lightBg, lightOn) >= 4.5,
                $"Accent {accent.Name} Light OnAccent contrast < 4.5");
        }
    }

    [Fact]
    public void HighContrast_MapsColorKeysToSystemColors_AndHoverDoesNotUseHighlight()
    {
        var hcPath = Path.Combine(FindDesktopDir(), "Themes", "HighContrast.xaml");
        var text = File.ReadAllText(hcPath);

        // No hardcoded hex colors in HighContrast.xaml
        Assert.DoesNotMatch(new Regex(@"#[0-9A-Fa-f]{6,8}"), text);
        // HoverBrush must not paint HighlightColor behind WindowTextColor
        Assert.DoesNotMatch(new Regex(@"x:Key=""HoverBrush""[^>]*HighlightColor"), text);
    }

    [Fact]
    public void ApplyAccentBrushes_CreatesFrozenBrushes()
    {
        var dict = new ResourceDictionary();
        ThemeService.ApplyAccentBrushes(
            dict,
            Color.FromRgb(0x4C, 0x7A, 0x00),
            Color.FromRgb(0xEC, 0xF3, 0xDC),
            Color.FromRgb(0xBD, 0xD4, 0x8A),
            Colors.White);

        foreach (var key in new[]
                 {
                     "AccentBrush", "AccentSoftBrush", "AccentBorderBrush", "OnAccentBrush",
                     "TabUnderlineBrush", "PrimaryBtnBgBrush", "PrimaryBtnBorderBrush", "PrimaryBtnFgBrush"
                 })
        {
            var brush = Assert.IsType<SolidColorBrush>(dict[key]);
            Assert.True(brush.IsFrozen, $"Brush '{key}' must be frozen.");
        }
    }

    [Fact]
    public void HighContrast_IsDarkColor_DistinguishesBlackAndWhite()
    {
        Assert.True(ThemeService.IsDarkColor(Colors.Black));
        Assert.False(ThemeService.IsDarkColor(Colors.White));
    }
}
