using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace SmartDiskHub.Desktop.Services;

public sealed record AccentOption(string Name, string DisplayName, string DarkHex, string DarkSoftHex, string DarkBorderHex, string DarkOnHex,
    string LightHex, string LightSoftHex, string LightBorderHex, string LightOnHex);

public static class ThemeService
{
    public const int DwmwaUseImmersiveDarkMode = 20;
    public const int DwmwaWindowCornerPreference = 33;
    public const int DwmwaSystemBackdropType = 38;
    public const int DwmSbtNone = 1;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static IReadOnlyList<AccentOption> Accents { get; } =
    [
        new("Lime",       "Lime",       "#C8F53C", "#1F2410", "#3C4A14", "#0F1012", "#4C7A00", "#ECF3DC", "#BDD48A", "#FFFFFF"),
        new("Periwinkle", "Periwinkle", "#8B97FF", "#181B33", "#363D78", "#0F1012", "#4350C6", "#ECEEFE", "#B5BDF4", "#FFFFFF"),
        new("Amber",      "Amber",      "#F3A95B", "#261C10", "#5C401E", "#0F1012", "#9A5408", "#FCF2E4", "#E6C296", "#FFFFFF"),
        new("Coral",      "Coral",      "#F0706A", "#261312", "#5D2A28", "#0F1012", "#B8322E", "#FDECEB", "#E8B0AE", "#FFFFFF"),
        new("Mint",       "Mint",       "#4DE0A5", "#11241C", "#245743", "#0F1012", "#0D704A", "#E5F6EE", "#9CD4BC", "#FFFFFF")
    ];

    public static AccentOption FindAccent(string? name) =>
        Accents.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)) ?? Accents[0];

    public static bool IsWindowsLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v != 0;
        }
        catch { return false; }
    }

    public static bool IsTransparencyEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("EnableTransparency") is int v && v != 0;
        }
        catch { return true; }
    }

    public static bool ResolveReduceTransparency(string? mode) => mode switch
    {
        "On" => true,
        "Off" => false,
        _ => !IsTransparencyEnabled()
    };

    public static bool CanUseMica => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && IsTransparencyEnabled() && !SystemParameters.HighContrast;

    public static bool ResolveIsLight(string themeMode) => themeMode switch
    {
        "Light" => true,
        "Dark" => false,
        _ => IsWindowsLightTheme()
    };

    public static event EventHandler? ThemeChanged;

    private static readonly object WeakLock = new();
    private static readonly List<(WeakReference<FrameworkElement> Target, Action<FrameworkElement> Callback)> WeakSubscribers = [];

    /// <summary>
    /// Tracks the last resolved theme state so WM_SETTINGCHANGE only re-applies when effective theme changed.
    /// </summary>
    private static (bool IsLight, bool IsGlass, bool IsHighContrast, bool Transparency, string Accent, bool Initialized) _lastResolved;

    /// <summary>
    /// Returns whether the currently applied theme resolves to light mode.
    /// </summary>
    public static bool CurrentIsLight => _lastResolved.Initialized ? _lastResolved.IsLight : ResolveIsLight("Auto");

    /// <summary>
    /// Subscribes a FrameworkElement to ThemeChanged without rooting it in memory.
    /// Pass a static callback (no closure capturing target).
    /// </summary>
    public static void SubscribeWeak(FrameworkElement target, Action<FrameworkElement> callback)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(callback);
        lock (WeakLock)
        {
            WeakSubscribers.RemoveAll(s => !s.Target.TryGetTarget(out var el) || ReferenceEquals(el, target));
            WeakSubscribers.Add((new WeakReference<FrameworkElement>(target), callback));
        }
    }

    private static void RaiseThemeChanged()
    {
        ThemeChanged?.Invoke(null, EventArgs.Empty);

        List<(FrameworkElement Target, Action<FrameworkElement> Callback)> live;
        lock (WeakLock)
        {
            live = new List<(FrameworkElement, Action<FrameworkElement>)>(WeakSubscribers.Count);
            for (int i = WeakSubscribers.Count - 1; i >= 0; i--)
            {
                if (WeakSubscribers[i].Target.TryGetTarget(out var el))
                    live.Add((el, WeakSubscribers[i].Callback));
                else
                    WeakSubscribers.RemoveAt(i);
            }
        }

        foreach (var (el, cb) in live)
        {
            try { cb(el); }
            catch { }
        }
    }

    public static bool IsDarkColor(Color c) =>
        ContrastEnforcementService.RelativeLuminance(c) <= 0.5;

    /// <summary>
    /// Populates HighContrast.xaml Color keys from live SystemColors because WPF BAML
    /// does not evaluate x:Static markup inside &lt;Color&gt; element text.
    /// </summary>
    public static void PopulateHighContrastColors(ResourceDictionary dict)
    {
        dict["BgColor"] = SystemColors.WindowColor;
        dict["SurfaceColor"] = SystemColors.WindowColor;
        dict["Surface2Color"] = SystemColors.ControlColor;
        dict["SurfaceMutedColor"] = SystemColors.ControlColor;
        dict["LineColor"] = SystemColors.WindowFrameColor;
        dict["Line2Color"] = SystemColors.WindowFrameColor;
        dict["TextColor"] = SystemColors.WindowTextColor;
        dict["TextDimColor"] = SystemColors.WindowTextColor;
        dict["TextMuteColor"] = SystemColors.GrayTextColor;

        dict["AccentColor"] = SystemColors.HighlightColor;
        dict["AccentSoftColor"] = SystemColors.WindowColor;
        dict["AccentBorderColor"] = SystemColors.HighlightColor;
        dict["OnAccentColor"] = SystemColors.HighlightTextColor;

        dict["SystemAppsColor"] = SystemColors.HotTrackColor;
        dict["UserDataColor"] = SystemColors.HighlightColor;
        dict["SuccessColor"] = SystemColors.HighlightColor;
        dict["WarnColor"] = SystemColors.HotTrackColor;
        dict["DangerColor"] = SystemColors.HighlightColor;
        dict["UncategorizedColor"] = SystemColors.GrayTextColor;
    }

    public static bool HasResolvedThemeChanged(string themeMode, string accentName, string styleMode, LocalAppSettings? appearance = null)
    {
        var isHc = SystemParameters.HighContrast;
        var isLight = isHc ? !IsDarkColor(SystemColors.WindowColor) : ResolveIsLight(themeMode);
        var isGlass = !isHc && string.Equals(styleMode, "Glass", StringComparison.OrdinalIgnoreCase);
        var transparency = appearance is not null
            ? !ResolveReduceTransparency(appearance.ReduceTransparencyMode)
            : IsTransparencyEnabled();
        var next = (isLight, isGlass, isHc, transparency, accentName, true);
        return !_lastResolved.Initialized || _lastResolved != next;
    }

    private static SolidColorBrush FrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    /// <summary>
    /// 7.1 Single place that constructs all frozen accent-derived brushes for a theme dictionary.
    /// </summary>
    public static void ApplyAccentBrushes(ResourceDictionary dict, Color acColor, Color softColor, Color bdColor, Color onColor,
        Color? tabUnderlineColor = null, Color? primaryBtnBgColor = null, Color? primaryBtnBorderColor = null, Color? primaryBtnFgColor = null)
    {
        dict["AccentColor"] = acColor;
        dict["AccentSoftColor"] = softColor;
        dict["AccentBorderColor"] = bdColor;
        dict["OnAccentColor"] = onColor;

        dict["AccentBrush"] = FrozenBrush(acColor);
        dict["AccentSoftBrush"] = FrozenBrush(softColor);
        dict["AccentBorderBrush"] = FrozenBrush(bdColor);
        dict["OnAccentBrush"] = FrozenBrush(onColor);
        dict["TabUnderlineBrush"] = FrozenBrush(tabUnderlineColor ?? acColor);
        dict["PrimaryBtnBgBrush"] = FrozenBrush(primaryBtnBgColor ?? acColor);
        dict["PrimaryBtnBorderBrush"] = FrozenBrush(primaryBtnBorderColor ?? acColor);
        dict["PrimaryBtnFgBrush"] = FrozenBrush(primaryBtnFgColor ?? onColor);
    }

    public static void Apply(string themeMode, string accentName, string styleMode, Window? window = null, bool allowGlassBlur = true, string? animationsMode = null, string? performanceMode = null, LocalAppSettings? appearance = null)
    {
        if (animationsMode is not null || performanceMode is not null)
            Motion.UpdateGate(animationsMode ?? Motion.UserAnimationsSetting, performanceMode ?? Motion.CurrentPerformanceMode);

        var app = System.Windows.Application.Current;
        if (app is null) return;

        if (SystemParameters.HighContrast)
        {
            var hcIsLight = !IsDarkColor(SystemColors.WindowColor);
            var hcDict = new ResourceDictionary
            {
                Source = new Uri("Themes/HighContrast.xaml", UriKind.Relative)
            };
            PopulateHighContrastColors(hcDict);
            app.Resources.MergedDictionaries[0] = hcDict;
            GlassBackdropService.Instance.SetState(false, false, false, IsTransparencyEnabled(), RenderCapability.Tier >> 16, true);
            if (window is not null) ApplyWindowChrome(window, isLight: hcIsLight, isGlass: false, isDarkGlass: false);
            _lastResolved = (hcIsLight, false, true, IsTransparencyEnabled(), accentName, true);
            RaiseThemeChanged();
            return;
        }

        var isLight = ResolveIsLight(themeMode);
        var isGlass = string.Equals(styleMode, "Glass", StringComparison.OrdinalIgnoreCase);

        if (appearance is not null)
        {
            var isCustomBg = !string.Equals(appearance.BackgroundType, "Default", StringComparison.OrdinalIgnoreCase);
            if (isGlass || isCustomBg)
            {
                var bgBmp = string.Equals(appearance.BackgroundType, "Image", StringComparison.OrdinalIgnoreCase)
                    ? BackgroundImageService.LoadForMonitor(appearance.BackgroundImage, BackgroundImageService.GetActiveMonitorWidth(window))
                    : null;
                GlassBackdropService.Instance.ConfigureAppearance(
                    appearance.BackgroundType,
                    appearance.BackgroundSolidHex,
                    bgBmp,
                    appearance.BackgroundImageFit,
                    appearance.BackgroundImagePosition,
                    appearance.BackgroundDimPercent,
                    isGlass ? appearance.GlassBlurRadius : 0,
                    appearance.CardOpacityPercent);
            }
            else
            {
                // Flat + Default: bypass BackgroundImageService decoding and blur allocations completely.
                GlassBackdropService.Instance.ConfigureAppearance("Default", appearance.BackgroundSolidHex, null, "Fill", "Centre", 0, 0, 100);
            }
        }
        GlassBackdropService.Instance.ResetSlowRenderCounter();

        var transparencyEffective = appearance is not null
            ? !ResolveReduceTransparency(appearance.ReduceTransparencyMode)
            : IsTransparencyEnabled();

        if (isGlass)
        {
            var uri = isLight ? "Themes/Glass.xaml" : "Themes/GlassDark.xaml";
            var glassDict = new ResourceDictionary { Source = new Uri(uri, UriKind.Relative) };

            if (isLight)
            {
                ApplyAccentBrushes(glassDict,
                    Parse("#1747D6"), Parse("#1F1747D6"), Parse("#401747D6"), Parse("#FFFFFF"),
                    tabUnderlineColor: Parse("#0E1B3D"));
            }
            else
            {
                ApplyAccentBrushes(glassDict,
                    Parse("#7AA2FF"), Parse("#1F7AA2FF"), Parse("#4D7AA2FF"), Parse("#0B0C10"),
                    tabUnderlineColor: Parse("#F2F3F5"),
                    primaryBtnBgColor: Parse("#EBF2F3F5"),
                    primaryBtnBorderColor: Parse("#FFFFFF"),
                    primaryBtnFgColor: Parse("#0B0C10"));
            }

            app.Resources.MergedDictionaries[0] = glassDict;

            var tier = RenderCapability.Tier >> 16;
            GlassBackdropService.Instance.SetState(true, !isLight, allowGlassBlur, transparencyEffective, tier, false);
            if (window is not null)
            {
                ApplyWindowChrome(window, isLight, isGlass: true, isDarkGlass: !isLight);
                if (GlassBackdropService.Instance.AllowBlur)
                {
                    var w = window.ActualWidth > 0 ? window.ActualWidth : window.Width;
                    var h = window.ActualHeight > 0 ? window.ActualHeight : window.Height;
                    var dpi = VisualTreeHelper.GetDpi(window);
                    GlassBackdropService.Instance.ScheduleRebuild(w, h, dpi.DpiScaleX, dpi.DpiScaleY, immediate: true);
                }
            }
            _lastResolved = (isLight, true, false, transparencyEffective, accentName, true);
            RaiseThemeChanged();
            return;
        }

        // Flat Dark / Flat Light
        GlassBackdropService.Instance.SetState(false, false, false, IsTransparencyEnabled(), RenderCapability.Tier >> 16, false);
        var dict = new ResourceDictionary
        {
            Source = new Uri($"Themes/{(isLight ? "Light" : "Dark")}.xaml", UriKind.Relative)
        };

        var accent = FindAccent(accentName);
        var acColor = Parse(isLight ? accent.LightHex : accent.DarkHex);
        var softColor = Parse(isLight ? accent.LightSoftHex : accent.DarkSoftHex);
        var bdColor = Parse(isLight ? accent.LightBorderHex : accent.DarkBorderHex);
        var onColor = Parse(isLight ? accent.LightOnHex : accent.DarkOnHex);

        ApplyAccentBrushes(dict, acColor, softColor, bdColor, onColor);

        app.Resources.MergedDictionaries[0] = dict;
        if (window is not null) ApplyWindowChrome(window, isLight, isGlass: false, isDarkGlass: false);
        _lastResolved = (isLight, false, false, transparencyEffective, accentName, true);
        RaiseThemeChanged();
    }

    public static void ApplyWindowChrome(Window window, bool isLight, bool isGlass, bool isDarkGlass)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero)
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
            {
                var dark = isDarkGlass || (!isGlass && !isLight) ? 1 : 0;
                DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
            }
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                var round = 2; // DWMWCP_ROUND
                DwmSetWindowAttribute(handle, DwmwaWindowCornerPreference, ref round, sizeof(int));
            }
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
            {
                var backdrop = DwmSbtNone;
                DwmSetWindowAttribute(handle, DwmwaSystemBackdropType, ref backdrop, sizeof(int));
            }
        }

        window.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "BgBrush");
    }

    /// <summary>
    /// Applies current window chrome matching the active theme (used by ThemedDialog on SourceInitialized).
    /// </summary>
    public static void ApplyCurrentWindowChrome(Window window)
    {
        if (SystemParameters.HighContrast)
        {
            var hcIsLight = !IsDarkColor(SystemColors.WindowColor);
            ApplyWindowChrome(window, isLight: hcIsLight, isGlass: false, isDarkGlass: false);
            return;
        }
        ApplyWindowChrome(window, isLight: _lastResolved.IsLight, isGlass: _lastResolved.IsGlass, isDarkGlass: _lastResolved.IsGlass && !_lastResolved.IsLight);
    }

    private static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);
}
