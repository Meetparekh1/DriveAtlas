using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Desktop.Controls;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;

namespace SmartDiskHub.Desktop.ViewModels;

public sealed partial class ThemeLabViewModel : PageViewModelBase
{
    private readonly AppWorkspace _ws;

    public override AppPage Page => AppPage.ThemeLab;
    public override string PageTitle => "Theme Lab";
    public override bool ShowDriveSwitcher => false;

    [ObservableProperty] private string _currentThemeLabel = "Flat Dark";
    [ObservableProperty] private bool _isGlassActive;
    [ObservableProperty] private bool _isGlassDark;
    [ObservableProperty] private bool _forcePreviewBlur;
    [ObservableProperty] private string _pillQuery = "";
    [ObservableProperty] private double _countUpTarget = 1284;
    [ObservableProperty] private double _progressTarget = 76;
    [ObservableProperty] private int _replayNonce;

    [ObservableProperty] private string _renderTierText = "—";
    [ObservableProperty] private string _clientAreaAnimationText = "—";
    [ObservableProperty] private string _animationsSettingText = "Full";
    [ObservableProperty] private string _performanceModeText = "Balanced";
    [ObservableProperty] private string _transparencyText = "On";
    [ObservableProperty] private string _blurBitmapSizeText = "—";
    [ObservableProperty] private string _blurRenderTimeText = "—";
    [ObservableProperty] private string _fallbackRuleText = "—";

    public IReadOnlyList<SegmentedBarItem> SampleSegments { get; } =
    [
        new("Video", 0.38, new SolidColorBrush(Color.FromRgb(0xF3, 0xA9, 0x5B))),
        new("Code", 0.24, new SolidColorBrush(Color.FromRgb(0xC8, 0xF5, 0x3C))),
        new("Documents", 0.20, new SolidColorBrush(Color.FromRgb(0x8B, 0x97, 0xFF))),
        new("Images", 0.18, new SolidColorBrush(Color.FromRgb(0xF0, 0x70, 0x6A)))
    ];

    public IRelayCommand<string> SwitchPresetCommand { get; }
    public IRelayCommand<string> SetAnimationsCommand { get; }
    public IRelayCommand<string> SetPerformanceCommand { get; }
    public IRelayCommand ReplayMotionCommand { get; }
    public IRelayCommand RefreshDiagnosticsCommand { get; }
    public IRelayCommand CloseLabCommand { get; }

    public ThemeLabViewModel(AppWorkspace ws)
    {
        _ws = ws;
        SwitchPresetCommand = new RelayCommand<string>(ApplyPreset);
        SetAnimationsCommand = new RelayCommand<string>(SetAnimations);
        SetPerformanceCommand = new RelayCommand<string>(SetPerformance);
        ReplayMotionCommand = new RelayCommand(() => ReplayNonce++);
        RefreshDiagnosticsCommand = new RelayCommand(RefreshDiagnostics);
        CloseLabCommand = new RelayCommand(() => _ws.Navigation.GoBack());

        TopBarActions.Add(new("Replay motion", "IconPlay", ReplayMotionCommand));
        TopBarActions.Add(new("Back", "IconChevronLeft", CloseLabCommand));

        GlassBackdropService.Instance.BackdropUpdated += OnBackdropUpdated;
        _ws.Messenger.Register<ThemeLabViewModel, SettingsChangedMessage>(this, (r, _) => r.RefreshDiagnostics());
    }

    private void OnBackdropUpdated() =>
        System.Windows.Application.Current?.Dispatcher.InvokeAsync(RefreshDiagnostics);

    public override void OnEvictedFromCache()
    {
        GlassBackdropService.Instance.BackdropUpdated -= OnBackdropUpdated;
        _ws.Messenger.UnregisterAll(this);
        base.OnEvictedFromCache();
    }

    private bool _suppressForcePreviewCallback;

    partial void OnForcePreviewBlurChanged(bool value)
    {
        if (_suppressForcePreviewCallback) return;
        GlassBackdropService.Instance.ForcePreviewInDebug = value;
        var win = System.Windows.Application.Current?.MainWindow;
        var s = _ws.Settings;
        var svc = GlassBackdropService.Instance;
        var style = svc.IsGlassActive ? "Glass" : s.StyleMode;
        var theme = svc.IsGlassActive ? (svc.IsGlassDark ? "Dark" : "Light") : s.ThemeMode;
        var perf = PerformanceProfile.Parse(s.PerformanceMode);
        ThemeService.Apply(theme, s.AccentTheme, style, win,
            allowGlassBlur: perf.AllowGlassBlur, animationsMode: s.AnimationsMode, performanceMode: s.PerformanceMode);
        RefreshDiagnostics();
    }

    public override void OnNavigatedTo(string? parameter = null)
    {
        ForcePreviewBlur = GlassBackdropService.Instance.ForcePreviewInDebug;
        RefreshDiagnostics();
        ReplayNonce++;
    }

    private void ApplyPreset(string? preset)
    {
        if (string.IsNullOrWhiteSpace(preset)) return;
        var (style, theme) = preset switch
        {
            "GlassLight" => ("Glass", "Light"),
            "GlassDark" => ("Glass", "Dark"),
            "FlatLight" => ("Flat", "Light"),
            _ => ("Flat", "Dark")
        };
        var next = _ws.Settings with
        {
            StyleMode = style,
            ThemeMode = theme,
            LightTheme = theme == "Light"
        };
        var win = System.Windows.Application.Current?.MainWindow;
        _ws.SaveSettings(next, win);
        RefreshDiagnostics();
    }

    private void SetAnimations(string? mode)
    {
        if (mode is not ("Full" or "Reduced" or "Off")) return;
        var next = _ws.Settings with { AnimationsMode = mode };
        _ws.SaveSettings(next, System.Windows.Application.Current?.MainWindow);
        RefreshDiagnostics();
        ReplayNonce++;
    }

    private void SetPerformance(string? mode)
    {
        if (mode is not ("Low" or "Balanced" or "High")) return;
        var anim = mode == "Low" ? "Reduced" : _ws.Settings.AnimationsMode;
        var next = _ws.Settings with { PerformanceMode = mode, AnimationsMode = anim };
        _ws.SaveSettings(next, System.Windows.Application.Current?.MainWindow);
        RefreshDiagnostics();
    }

    public void RefreshDiagnostics()
    {
        var s = _ws.Settings;
        var svc = GlassBackdropService.Instance;
        var activeGlass = svc.IsGlassActive;
        var isLight = activeGlass ? !svc.IsGlassDark : ThemeService.ResolveIsLight(s.ThemeMode);
        IsGlassActive = activeGlass;
        IsGlassDark = svc.IsGlassDark;
        _suppressForcePreviewCallback = true;
        ForcePreviewBlur = svc.ForcePreviewInDebug;
        _suppressForcePreviewCallback = false;
        CurrentThemeLabel = $"{(activeGlass ? "Glass" : "Flat")} {(isLight ? "Light" : "Dark")}";

        var tier = RenderCapability.Tier >> 16;
        RenderTierText = $"Tier {tier} (0x{RenderCapability.Tier:X8})";
        ClientAreaAnimationText = SystemParameters.ClientAreaAnimation ? "True" : "False";
        AnimationsSettingText = $"{s.AnimationsMode} (effective: {Motion.CurrentMode})";
        PerformanceModeText = s.PerformanceMode;
        var osTrans = ThemeService.IsTransparencyEnabled();
        TransparencyText = osTrans ? "On" : (svc.ForcePreviewInDebug ? "Off (Lab preview)" : "Off");

        BlurBitmapSizeText = svc.BlurredBitmap is { } bmp
            ? $"{bmp.PixelWidth}×{bmp.PixelHeight} px ({svc.DpiScaleX:F2}×)"
            : "None (0×0)";
        BlurRenderTimeText = svc.LastRenderMs > 0 ? $"{svc.LastRenderMs:F1} ms" : "—";
        FallbackRuleText = svc.FallbackReason ?? (IsGlassActive ? "None (blur active)" : "Flat mode active");
    }
}
