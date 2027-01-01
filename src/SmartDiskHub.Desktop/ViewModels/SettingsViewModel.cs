using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;
using SmartDiskHub.Infrastructure;

namespace SmartDiskHub.Desktop.ViewModels;

public sealed record SettingsNavItem(string Name, string ActiveTag);

public sealed partial class SettingsViewModel : PageViewModelBase
{
    private readonly AppWorkspace _ws;
    private DispatcherTimer? _ramTimer;
    private bool _isLoading;

    public override AppPage Page => AppPage.Settings;
    public override string PageTitle => "Settings";
    public override bool ShowDriveSwitcher => false;

    [ObservableProperty] private string _selectedSection = "General";
    [ObservableProperty] private string _styleMode = "Flat";
    [ObservableProperty] private string _themeMode = "Dark";
    [ObservableProperty] private string _accentTheme = "Lime";
    [ObservableProperty] private string _performanceMode = "Balanced";
    [ObservableProperty] private string _animationsMode = "Full";
    [ObservableProperty] private string _ramEstimateText = "Estimated: ~160 MB idle · up to ~260 MB while scanning";
    [ObservableProperty] private string _ramNowText = "Memory (Task Manager): —";
    [ObservableProperty] private string _ramCommitTooltip = "";
    [ObservableProperty] private string _performanceNote = "";
    [ObservableProperty] private bool _sidebarCollapsed;
    [ObservableProperty] private bool _compactMode;
    [ObservableProperty] private bool _animationsEnabled = true;
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private string _closeWindowAction = "Tray";

    public bool RunInBackground
    {
        get => string.Equals(CloseWindowAction, "Tray", StringComparison.OrdinalIgnoreCase);
        set
        {
            var nextAction = value ? "Tray" : "Exit";
            if (string.Equals(CloseWindowAction, nextAction, StringComparison.OrdinalIgnoreCase))
                return;
            CloseWindowAction = nextAction;
            OnPropertyChanged();
            ApplyBackgroundSetting();
        }
    }

    partial void OnCloseWindowActionChanged(string value) => OnPropertyChanged(nameof(RunInBackground));
    [ObservableProperty] private bool _trayHealthAlerts;
    [ObservableProperty] private bool _skipSleeping = true;
    [ObservableProperty] private int _pauseTemperature = 60;
    [ObservableProperty] private int _scanLimit;
    [ObservableProperty] private int _cleanerMinimumAgeHours = 24;
    [ObservableProperty] private bool _limitHashingReadSpeed;
    [ObservableProperty] private int _hashingMaxReadMiBpsSsd = 150;
    [ObservableProperty] private int _hashingMaxReadMiBpsHdd = 50;
    [ObservableProperty] private DriveProfile _profile = DriveProfile.Balanced;
    [ObservableProperty] private string _excludedFoldersText = "";
    [ObservableProperty] private int _idleMinutes;
    [ObservableProperty] private bool _lockEnabled;
    [ObservableProperty] private string _newPin = "";
    [ObservableProperty] private bool _helloAvailable;

    // v4.4 Part 3 Appearance & Accessibility properties
    [ObservableProperty] private string _backgroundType = "Default";
    [ObservableProperty] private string _backgroundSolidHex = "#5B8CF0";
    [ObservableProperty] private string? _backgroundImagePath;
    [ObservableProperty] private string _backgroundImageFit = "Fill";
    [ObservableProperty] private string _backgroundImagePosition = "Centre";
    [ObservableProperty] private int _backgroundDimPercent = 35;
    [ObservableProperty] private int _glassBlurRadius = 24;
    [ObservableProperty] private int _cardOpacityPercent = 65;
    [ObservableProperty] private string _reduceTransparencyMode = "FollowWindows";
    [ObservableProperty] private string _effectiveOpacityNote = "Effective: 65%";
    [ObservableProperty] private bool _isHighContrastActive = System.Windows.SystemParameters.HighContrast;

    public bool IsBlurSliderEnabled => !string.Equals(PerformanceMode, "Low", StringComparison.OrdinalIgnoreCase);
    public string BlurSliderTooltip => IsBlurSliderEnabled ? "Adjust backdrop blur (0–40 px)" : "Disabled in Low performance mode";
    public bool IsAccentPickerEnabled => !string.Equals(StyleMode, "Glass", StringComparison.OrdinalIgnoreCase);
    public string AccentPickerNote => IsAccentPickerEnabled ? "Buttons and highlights" : "Glass uses its own blue accent";

    public IReadOnlyList<string> SolidPresets { get; } =
        ["#5B8CF0", "#1E293B", "#0F172A", "#312E81", "#065F46", "#7C2D12", "#831843", "#3F3F46"];
    public IReadOnlyList<string> FitChoices { get; } = ["Fill", "Fit", "Centre", "Tile"];
    public IReadOnlyList<string> PositionChoices { get; } = ["Centre", "Top", "Bottom", "Left", "Right"];
    public IReadOnlyList<string> ReduceTransparencyChoices { get; } = ["FollowWindows", "On", "Off"];

    public IReadOnlyList<string> Sections { get; } =
        ["General", "Appearance", "Scanning & index", "Backup accounts", "Notifications", "Security", "Shortcuts", "About"];

    public ObservableCollection<SettingsNavItem> SectionItems { get; } = [];
    public string DataFolderPath => System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_ws.DatabasePath)) ?? "";
    public string AppVersion => DiagnosticReportService.GetAppVersion();
    public string RuntimeInfo => $".NET {Environment.Version} · WPF · SQLite · CommunityToolkit.Mvvm";
    public string HelloStatusText => HelloAvailable ? "Available on this device" : "Not configured or unavailable";
    [ObservableProperty] private bool _checkForUpdates = true;

    public IRelayCommand OpenDataFolderCommand { get; }
    public IRelayCommand SaveDiagnosticReportCommand { get; }
    public IRelayCommand SendFeedbackCommand { get; }

    public IReadOnlyList<AccentOption> Accents => ThemeService.Accents;
    public IReadOnlyList<DriveProfile> Profiles { get; } = [DriveProfile.Balanced, DriveProfile.Performance, DriveProfile.Eco, DriveProfile.Preservation];
    public IReadOnlyList<int> IdleChoices { get; } = [0, 5, 10, 15, 30, 60];
    public ObservableCollection<DetectedCloudClient> CloudAccounts { get; } = [];

    public IRelayCommand<string> SelectSectionCommand { get; }
    public IRelayCommand<string> SetStyleCommand { get; }
    public IRelayCommand<string> SetCloseWindowActionCommand { get; }
    public IRelayCommand<string> SetThemeCommand { get; }
    public IRelayCommand<string> SetAccentCommand { get; }
    public IRelayCommand<string> SetPerformanceModeCommand { get; }
    public IRelayCommand<string> SetAnimationsModeCommand { get; }
    public IRelayCommand<string> SetBackgroundTypeCommand { get; }
    public IRelayCommand<string> SetSolidColorCommand { get; }
    public IRelayCommand ChooseBackgroundImageCommand { get; }
    public IRelayCommand ResetAppearanceCommand { get; }
    public IRelayCommand<string> SetReduceTransparencyCommand { get; }
    public IRelayCommand SaveCommand { get; }
    public IRelayCommand ResetCommand { get; }
    public IRelayCommand SetPinCommand { get; }
    public IRelayCommand RemovePinCommand { get; }
    public IAsyncRelayCommand CompactCatalogueCommand { get; }
    public IAsyncRelayCommand BackupCatalogueCommand { get; }
    public IAsyncRelayCommand<DetectedCloudClient> ConnectCloudCommand { get; }

    public SettingsViewModel(AppWorkspace ws)
    {
        _ws = ws;
        SelectSectionCommand = new RelayCommand<string>(s =>
        {
            if (!string.IsNullOrWhiteSpace(s))
            {
                SelectedSection = s;
                RebuildSectionItems();
            }
        });
        OpenDataFolderCommand = new RelayCommand(() =>
        {
            try
            {
                if (System.IO.Directory.Exists(DataFolderPath))
                {
                    var explorer = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(explorer, $"\"{DataFolderPath}\"") { UseShellExecute = false });
                }
            }
            catch (Exception ex) { _ws.Toasts.Show("Could not open folder", ex.Message, "warn"); }
        });
        SaveDiagnosticReportCommand = new RelayCommand(() =>
        {
            try
            {
                var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                var logDir = System.IO.Path.Combine(DataFolderPath, "logs");
                var zipPath = DiagnosticReportService.SaveDiagnosticReport(desktop, logDir, _ws.Settings);
                _ws.Toasts.Show("Diagnostic report saved", $"Saved to Desktop: {System.IO.Path.GetFileName(zipPath)}", "ok");
            }
            catch (Exception ex) { _ws.Toasts.Show("Could not save report", ex.Message, "error"); }
        });
        SendFeedbackCommand = new RelayCommand(() =>
        {
            try
            {
                var url = DiagnosticReportService.BuildGitHubIssueUrl("", "", null);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex) { _ws.Toasts.Show("Could not open browser", ex.Message, "warn"); }
        });
        SetStyleCommand = new RelayCommand<string>(s =>
        {
            if (s is "Flat" or "Glass")
            {
                StyleMode = s;
                OnPropertyChanged(nameof(IsAccentPickerEnabled));
                OnPropertyChanged(nameof(AccentPickerNote));
                ApplyLivePreview();
                UpdateRamEstimate();
            }
        });
        SetCloseWindowActionCommand = new RelayCommand<string>(a =>
        {
            if (a is "Tray" or "Exit")
            {
                CloseWindowAction = a;
                ApplyBackgroundSetting();
            }
        });
        SetThemeCommand = new RelayCommand<string>(t => { if (t is "Light" or "Dark" or "System") { ThemeMode = t; ApplyLivePreview(); } });
        SetAccentCommand = new RelayCommand<string>(a => { if (!string.IsNullOrWhiteSpace(a)) { AccentTheme = a; ApplyLivePreview(); } });
        SetPerformanceModeCommand = new RelayCommand<string>(p =>
        {
            if (p is "Low" or "Balanced" or "High")
            {
                PerformanceMode = p;
                if (p == "Low") AnimationsMode = "Reduced";
                OnPropertyChanged(nameof(IsBlurSliderEnabled));
                OnPropertyChanged(nameof(BlurSliderTooltip));
                ApplyLivePreview();
                UpdateRamEstimate();
            }
        });
        SetAnimationsModeCommand = new RelayCommand<string>(m => { if (m is "Full" or "Reduced" or "Off") { AnimationsMode = m; ApplyLivePreview(); } });
        SetBackgroundTypeCommand = new RelayCommand<string>(t => { if (t is "Default" or "Solid" or "Image") { BackgroundType = t; ApplyLivePreview(); } });
        SetSolidColorCommand = new RelayCommand<string>(hex =>
        {
            if (!string.IsNullOrWhiteSpace(hex))
            {
                BackgroundSolidHex = hex;
                BackgroundType = "Solid";
                ApplyLivePreview();
            }
        });
        ChooseBackgroundImageCommand = new RelayCommand(ChooseBackgroundImage);
        ResetAppearanceCommand = new RelayCommand(ResetAppearance);
        SetReduceTransparencyCommand = new RelayCommand<string>(m =>
        {
            if (m is "FollowWindows" or "On" or "Off")
            {
                ReduceTransparencyMode = m;
                ApplyLivePreview();
            }
        });
        SaveCommand = new RelayCommand(Save);
        ResetCommand = new RelayCommand(LoadFromWorkspace);
        SetPinCommand = new RelayCommand(SavePin);
        RemovePinCommand = new RelayCommand(RemovePin);
        CompactCatalogueCommand = new AsyncRelayCommand(async () =>
        {
            await _ws.Catalogue.CompactCatalogueAsync();
            _ws.Toasts.Show("Catalogue compacted", "SQLite database optimized.", "ok");
        });
        BackupCatalogueCommand = new AsyncRelayCommand(async () =>
        {
            var path = _ws.SaveFileCallback?.Invoke($"smart-disk-hub-backup-{DateTime.Now:yyyyMMdd}.db");
            if (string.IsNullOrWhiteSpace(path)) return;
            await _ws.Catalogue.ManageCatalogueBackupAsync(path, restore: false);
            _ws.Toasts.Show("Backup saved", path, "ok");
        });
        ConnectCloudCommand = new AsyncRelayCommand<DetectedCloudClient>(async client =>
        {
            if (client is null || _ws.ConnectCloudCallback is null) return;
            var changed = await _ws.ConnectCloudCallback(client);
            if (changed) await ReloadCloudAccountsAsync();
        });

        TopBarActions.Add(new("Reset", "IconRestore", ResetCommand));
        TopBarActions.Add(new("Save", "IconCheck", SaveCommand, IsPrimary: true));

        _ws.Messenger.Register<SettingsViewModel, SettingsTabMessage>(this, (r, msg) =>
        {
            var match = r.Sections.FirstOrDefault(s => s.StartsWith(msg.Section, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                r.SelectedSection = match;
                r.RebuildSectionItems();
            }
        });

        RebuildSectionItems();
        LoadFromWorkspace();
    }

    private void RebuildSectionItems()
    {
        SectionItems.Clear();
        foreach (var s in Sections)
            SectionItems.Add(new(s, string.Equals(s, SelectedSection, StringComparison.OrdinalIgnoreCase) ? "Active" : ""));
    }

    public override void OnNavigatedTo(string? parameter = null)
    {
        SelectedSection = "General";
        RebuildSectionItems();
        LoadFromWorkspace();
        UpdateRamEstimate();
        StartRamTimer();
        ReloadCloudAccountsAsync().SafeFireAndForget(context: "ReloadCloudAccounts");
        CheckHelloAsync().SafeFireAndForget(context: "CheckHello");
    }

    public override void OnNavigatedFrom()
    {
        StopRamTimer();
        base.OnNavigatedFrom();
    }

    public override void OnEvictedFromCache()
    {
        if (_ramTimer is not null)
        {
            _ramTimer.Stop();
            _ramTimer.Tick -= OnRamTimerTick;
            _ramTimer = null;
        }
        _ws.Messenger.UnregisterAll(this);
        base.OnEvictedFromCache();
    }

    private void StartRamTimer()
    {
        if (_ramTimer is not null)
        {
            _ramTimer.Start();
            return;
        }
        _ramTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _ramTimer.Tick += OnRamTimerTick;
        _ramTimer.Start();
    }

    private void OnRamTimerTick(object? sender, EventArgs e) => UpdateRamEstimate();

    private void StopRamTimer()
    {
        _ramTimer?.Stop();
    }

    private void UpdateRamEstimate()
    {
        var profile = PerformanceProfile.Parse(PerformanceMode);
        var win = System.Windows.Application.Current?.MainWindow;
        var winW = win is { ActualWidth: > 0 } ? win.ActualWidth : 1440.0;
        var winH = win is { ActualHeight: > 0 } ? win.ActualHeight : 900.0;
        var dpiScale = win is not null
            ? System.Windows.Media.VisualTreeHelper.GetDpi(win).DpiScaleX
            : 1.0;
        if (dpiScale <= 0) dpiScale = 1.0;

        var (idle, scan) = profile.EstimateRamMb(winW, winH, dpiScale, glassActive: StyleMode == "Glass");
        var pwsMb = PerformanceProfile.GetPrivateWorkingSetMb();
        var commitMb = PerformanceProfile.GetPrivateCommitMb();
        RamEstimateText = $"Estimated: ~{idle} MB idle · up to ~{scan} MB while scanning";
        RamNowText = $"Memory (Task Manager): {pwsMb} MB";
        RamCommitTooltip = $"Private Working Set: {pwsMb} MB · Private Commit: {commitMb} MB · Window {winW:F0}×{winH:F0} @ {dpiScale:F2}x";
        PerformanceNote = profile.TradeoffSummary;
    }

    private async Task ReloadCloudAccountsAsync()
    {
        var manual = await _ws.StateStore.LoadCloudLinksAsync();
        CloudAccounts.Clear();
        foreach (var c in CloudClientDetector.DetectAll(manual)) CloudAccounts.Add(c);
    }

    private async Task CheckHelloAsync()
    {
        HelloAvailable = await WindowsHelloService.IsAvailableAsync();
        OnPropertyChanged(nameof(HelloStatusText));
    }

    private void LoadFromWorkspace()
    {
        _isLoading = true;
        try
        {
            var s = _ws.Settings;
            StyleMode = s.StyleMode;
            ThemeMode = s.ThemeMode;
            AccentTheme = s.AccentTheme;
            PerformanceMode = s.PerformanceMode;
            AnimationsMode = s.AnimationsMode;
            SidebarCollapsed = s.SidebarCollapsed;
            CompactMode = s.CompactMode;
            AnimationsEnabled = s.AnimationsEnabled;
            StartWithWindows = s.StartWithWindows;
            CloseWindowAction = s.CloseWindowAction is "Tray" or "Exit" ? s.CloseWindowAction : "Tray";
            TrayHealthAlerts = s.TrayHealthAlerts;
            SkipSleeping = s.SkipSleeping;
            PauseTemperature = s.PauseTemperature;
            ScanLimit = s.ScanLimit;
            CleanerMinimumAgeHours = s.CleanerMinimumAgeHours;
            LimitHashingReadSpeed = s.LimitHashingReadSpeed;
            HashingMaxReadMiBpsSsd = s.HashingMaxReadMiBpsSsd;
            HashingMaxReadMiBpsHdd = s.HashingMaxReadMiBpsHdd;
            Profile = s.Profile;
            IdleMinutes = s.IdleMinutes;
            LockEnabled = s.LockEnabled;
            ExcludedFoldersText = string.Join(Environment.NewLine, s.ExcludedFolders ?? FileCatalogueScanner.DefaultExcludedFolders);
            BackgroundType = s.BackgroundType;
            BackgroundSolidHex = s.BackgroundSolidHex;
            BackgroundImagePath = s.BackgroundImage;
            BackgroundImageFit = s.BackgroundImageFit;
            BackgroundImagePosition = s.BackgroundImagePosition;
            BackgroundDimPercent = s.BackgroundDimPercent;
            GlassBlurRadius = s.GlassBlurRadius;
            CardOpacityPercent = s.CardOpacityPercent;
            CheckForUpdates = s.CheckForUpdates;
            ReduceTransparencyMode = s.ReduceTransparencyMode;
            IsHighContrastActive = System.Windows.SystemParameters.HighContrast;
            UpdateEffectiveOpacityNote();
        }
        finally
        {
            _isLoading = false;
        }
    }

    partial void OnBackgroundDimPercentChanged(int value) { ApplyLivePreview(); }
    partial void OnGlassBlurRadiusChanged(int value) { ApplyLivePreview(); }
    partial void OnCardOpacityPercentChanged(int value) { ApplyLivePreview(); }
    partial void OnBackgroundImageFitChanged(string value) { ApplyLivePreview(); }
    partial void OnBackgroundImagePositionChanged(string value) { ApplyLivePreview(); }

    private void UpdateEffectiveOpacityNote()
    {
        var eff = (int)Math.Round(GlassBackdropService.Instance.EffectiveCardOpacity * 100);
        EffectiveOpacityNote = eff > CardOpacityPercent
            ? $"Requested {CardOpacityPercent}% · Effective {eff}% (contrast >= 4.5:1)"
            : $"Effective {eff}%";
    }

    private void ChooseBackgroundImage()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose background image",
            Filter = "Images (*.jpg;*.jpeg;*.png;*.webp;*.bmp)|*.jpg;*.jpeg;*.png;*.webp;*.bmp"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var saved = BackgroundImageService.CopyToAppData(dlg.FileName, DataFolderPath);
            BackgroundImagePath = saved;
            BackgroundType = "Image";
            ApplyLivePreview();
            _ws.Toasts.Show("Background updated", System.IO.Path.GetFileName(dlg.FileName), "ok");
        }
        catch (Exception ex)
        {
            _ws.Toasts.Show("Image rejected", ex.Message, "warn");
        }
    }

    public string ProfileDescription => Profile switch
    {
        DriveProfile.Performance => "Performance — Uses higher parallelism on SSDs/NVMe for fastest indexing & duplicate checks. Best when plugged into AC power with good cooling.",
        DriveProfile.Eco => "Eco — Lower concurrency and gentler disk reads to keep laptops cool, quiet, and battery-friendly during background scans.",
        DriveProfile.Preservation => "Preservation — Single-threaded sequential reads, strict sleeping-drive skipping, and thermal pauses to protect older or fragile HDDs.",
        _ => "Balanced — Recommended default. Adaptive workers per drive type, smart USN journal sync, thermal protection, and smooth responsiveness."
    };

    partial void OnProfileChanged(DriveProfile value) => OnPropertyChanged(nameof(ProfileDescription));

    private void ResetAppearance()
    {
        BackgroundImageService.ClearAppDataBackgrounds(DataFolderPath);
        StyleMode = "Glass";
        ThemeMode = "Light";
        BackgroundType = "Image";
        BackgroundSolidHex = "#5B8CF0";
        BackgroundImagePath = BackgroundImageService.DefaultWallpaperKey;
        BackgroundImageFit = "Fill";
        BackgroundImagePosition = "Top";
        BackgroundDimPercent = 35;
        GlassBlurRadius = 40;
        CardOpacityPercent = 40;
        ReduceTransparencyMode = "FollowWindows";
        AnimationsMode = "Reduced";
        ApplyLivePreview();
        _ws.Toasts.Show("Appearance reset", "Restored default Glass Light theme and wallpaper.", "ok");
    }

    private void ApplyBackgroundSetting()
    {
        if (_isLoading) return;
        var next = _ws.Settings with { CloseWindowAction = CloseWindowAction };
        _ws.SaveSettings(next, System.Windows.Application.Current?.MainWindow);
    }

    private void ApplyLivePreview()
    {
        var win = System.Windows.Application.Current?.MainWindow;
        var isLight = ThemeService.ResolveIsLight(ThemeMode);
        var next = _ws.Settings with
        {
            StyleMode = StyleMode,
            ThemeMode = ThemeMode,
            LightTheme = isLight,
            AccentTheme = AccentTheme,
            PerformanceMode = PerformanceMode,
            AnimationsMode = AnimationsMode,
            BackgroundType = BackgroundType,
            BackgroundSolidHex = BackgroundSolidHex,
            BackgroundImage = BackgroundImagePath,
            BackgroundImageFit = BackgroundImageFit,
            BackgroundImagePosition = BackgroundImagePosition,
            BackgroundDimPercent = Math.Clamp(BackgroundDimPercent, 0, 80),
            GlassBlurRadius = Math.Clamp(GlassBlurRadius, 0, 40),
            CardOpacityPercent = Math.Clamp(CardOpacityPercent, 40, 90),
            ReduceTransparencyMode = ReduceTransparencyMode
        };
        _ws.SaveSettings(next, win);
        UpdateEffectiveOpacityNote();
    }

    private void Save()
    {
        var excluded = ExcludedFoldersText
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var isLight = ThemeService.ResolveIsLight(ThemeMode);
        var next = _ws.Settings with
        {
            StyleMode = StyleMode,
            ThemeMode = ThemeMode,
            LightTheme = isLight,
            AccentTheme = AccentTheme,
            PerformanceMode = PerformanceMode,
            AnimationsMode = AnimationsMode,
            SidebarCollapsed = SidebarCollapsed,
            CompactMode = CompactMode,
            AnimationsEnabled = AnimationsEnabled,
            StartWithWindows = StartWithWindows,
            CloseWindowAction = CloseWindowAction,
            TrayHealthAlerts = TrayHealthAlerts,
            SkipSleeping = SkipSleeping,
            PauseTemperature = Math.Clamp(PauseTemperature, 35, 85),
            ScanLimit = Math.Clamp(ScanLimit, 0, 4096),
            CleanerMinimumAgeHours = Math.Clamp(CleanerMinimumAgeHours, 0, 720),
            LimitHashingReadSpeed = LimitHashingReadSpeed,
            HashingMaxReadMiBpsSsd = Math.Clamp(HashingMaxReadMiBpsSsd, 1, 10_000),
            HashingMaxReadMiBpsHdd = Math.Clamp(HashingMaxReadMiBpsHdd, 1, 10_000),
            Profile = Profile,
            IdleMinutes = IdleMinutes,
            ExcludedFolders = excluded,
            BackgroundType = BackgroundType,
            BackgroundSolidHex = BackgroundSolidHex,
            BackgroundImage = BackgroundImagePath,
            BackgroundImageFit = BackgroundImageFit,
            BackgroundImagePosition = BackgroundImagePosition,
            BackgroundDimPercent = Math.Clamp(BackgroundDimPercent, 0, 80),
            GlassBlurRadius = Math.Clamp(GlassBlurRadius, 0, 40),
            CardOpacityPercent = Math.Clamp(CardOpacityPercent, 40, 90),
            ReduceTransparencyMode = ReduceTransparencyMode
        };

        var win = System.Windows.Application.Current?.MainWindow;
        if (_ws.SaveSettings(next, win))
        {
            _ws.Catalogue.SetExcludedFolders(excluded);
            _ws.Toasts.Show("Settings saved", "Appearance and preferences updated.", "ok");
        }
    }

    private void SavePin()
    {
        try
        {
            var next = _ws.Settings.SetPassword(NewPin);
            NewPin = "";
            if (_ws.SaveSettings(next))
            {
                LockEnabled = true;
                _ws.Toasts.Show("App lock enabled", "Your PIN or password is saved.", "ok");
            }
        }
        catch (Exception ex) { _ws.Toasts.Show("Invalid PIN / password", ex.Message, "warn"); }
    }

    private void RemovePin()
    {
        var next = _ws.Settings with { Salt = null, PasswordHash = null, IdleMinutes = 0 };
        if (_ws.SaveSettings(next))
        {
            LockEnabled = false;
            IdleMinutes = 0;
            _ws.Toasts.Show("App lock disabled", "PIN removed.", "ok");
        }
    }
}
