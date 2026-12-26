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

    public static void Apply(string themeMode, string accentName, string styleMode, Window? window = null, bool allowGlassBlur = true, string? animationsMode = null, string? performanceMode = null, LocalAppSettings? appearance = null)
    {
        if (animationsMode is not null || performanceMode is not null)
            Motion.UpdateGate(animationsMode ?? Motion.UserAnimationsSetting, performanceMode ?? Motion.CurrentPerformanceMode);

        var app = System.Windows.Application.Current;
        if (app is null) return;

        if (SystemParameters.HighContrast)
        {
            app.Resources.MergedDictionaries[0] = new ResourceDictionary
            {
                Source = new Uri("Themes/HighContrast.xaml", UriKind.Relative)
            };
            GlassBackdropService.Instance.SetState(false, false, false, IsTransparencyEnabled(), RenderCapability.Tier >> 16, true);
            if (window is not null) ApplyWindowChrome(window, isLight: false, isGlass: false, isDarkGlass: false);
            return;
        }

        var isLight = ResolveIsLight(themeMode);
        var isGlass = string.Equals(styleMode, "Glass", StringComparison.OrdinalIgnoreCase);

        if (appearance is not null)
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

        var transparencyEffective = appearance is not null
            ? !ResolveReduceTransparency(appearance.ReduceTransparencyMode)
            : IsTransparencyEnabled();

        if (isGlass)
        {
            var uri = isLight ? "Themes/Glass.xaml" : "Themes/GlassDark.xaml";
            app.Resources.MergedDictionaries[0] = new ResourceDictionary { Source = new Uri(uri, UriKind.Relative) };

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

        dict["AccentColor"] = acColor;
        dict["AccentSoftColor"] = softColor;
        dict["AccentBorderColor"] = bdColor;
        dict["OnAccentColor"] = onColor;
        dict["AccentBrush"] = new SolidColorBrush(acColor);
        dict["AccentSoftBrush"] = new SolidColorBrush(softColor);
        dict["AccentBorderBrush"] = new SolidColorBrush(bdColor);
        dict["OnAccentBrush"] = new SolidColorBrush(onColor);
        dict["TabUnderlineBrush"] = new SolidColorBrush(acColor);

        app.Resources.MergedDictionaries[0] = dict;
        if (window is not null) ApplyWindowChrome(window, isLight, isGlass: false, isDarkGlass: false);
    }

    private static void ApplyWindowChrome(Window window, bool isLight, bool isGlass, bool isDarkGlass)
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

    private static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);
}
