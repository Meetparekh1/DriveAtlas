using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Desktop.Controls;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;
using SmartDiskHub.Desktop.ViewModels;

namespace SmartDiskHub.Desktop;

public partial class MainWindow : Window
{
    private readonly AppWorkspace _ws;
    private readonly ShellViewModel _shell;
    private readonly LockViewModel _lockVm;

    private readonly List<(string Label, Action Run)> _paletteActions;

    public MainWindow(AppWorkspace ws, ShellViewModel shell, LockViewModel lockVm, bool startLocked = false)
    {
        _ws = ws;
        _shell = shell;
        _lockVm = lockVm;

        InitializeComponent();
        DataContext = shell;
        LockOverlayView.DataContext = lockVm;

        _paletteActions =
        [
            ("Go to Overview", () => ws.Navigation.Navigate(AppPage.Overview)),
            ("Go to Drives & Storage", () => ws.Navigation.Navigate(AppPage.Drives)),
            ("Go to Deep Search", () => ws.Navigation.Navigate(AppPage.Search)),
            ("Go to Duplicates", () => ws.Navigation.Navigate(AppPage.Duplicates)),
            ("Go to Compare Folders", () => ws.Navigation.Navigate(AppPage.Compare)),
            ("Go to Storage Analyzer", () => ws.Navigation.Navigate(AppPage.Analyzer)),
            ("Go to Transfers", () => ws.Navigation.Navigate(AppPage.Transfers)),
            ("Go to Sync & Backup", () => ws.Navigation.Navigate(AppPage.Sync)),
            ("Go to Drive Health", () => ws.Navigation.Navigate(AppPage.Health)),
            ("Go to Cleaner", () => ws.Navigation.Navigate(AppPage.Cleaner)),
            ("Go to Settings", () => ws.Navigation.Navigate(AppPage.Settings)),
            ("Refresh drives", () => { if (ws.Catalogue.RefreshCommand.CanExecute(null)) ws.Catalogue.RefreshCommand.Execute(null); }),
            ("Toggle sidebar (Ctrl+B)", () => shell.ToggleSidebarCommand.Execute(null)),
            ("Lock app (Ctrl+L)", RequestLock)
        ];

        _ws.PromptCallback = ShowPrompt;
        _ws.Catalogue.PromptCallback = ShowPrompt;
        _ws.Catalogue.OnAllowLargeDbChanged = allow =>
            _ws.SaveSettings(_ws.Settings with { AllowLargeCatalogueDb = allow }, this);
        _ws.DeletePreviewCallback = req => Controls.DeletePreviewDialog.ShowModal(this, req);
        _ws.ManageDriveCallback = ManageDriveDialog;
        _ws.AssociateDriveCallback = row => AssociateDriveDialogAsync(row).SafeFireAndForget(context: "AssociateDriveDialog");
        _ws.IndexDriveCallback = row => IndexDriveDialogAsync(row).SafeFireAndForget(context: "IndexDriveDialog");
        _ws.SaveFileCallback = SaveFileDialog;
        _ws.ConnectCloudCallback = ConnectCloudDialogAsync;
        _ws.Progress.ShowErrorDetailsCallback = (title, details) => ShowPrompt(title, details, "Close", "OK");
        _ws.Transfers.ResolveCopyConflict = dst => ShowPrompt("Copy conflict", $"{dst} already exists.", "Cancel queue", "Replace", "Skip");

        _lockVm.Unlocked += () => _shell.IsLocked = false;
        _ws.Messenger.Register<MainWindow, LockRequestedMessage>(this, (r, _) => r.RequestLock());
        _shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ShellViewModel.SidebarCollapsed) or nameof(ShellViewModel.IsGlassActive))
            {
                ApplySidebarChrome();
                UpdateNavIndicator();
            }
            else if (e.PropertyName == nameof(ShellViewModel.CurrentPageVm))
                UpdateNavIndicator();
            else if (e.PropertyName == nameof(ShellViewModel.IsPaletteOpen) && _shell.IsPaletteOpen)
            {
                PaletteInput.Text = "";
                FilterPalette("");
                Dispatcher.BeginInvoke(() => PaletteInput.Focus(), System.Windows.Threading.DispatcherPriority.Input);
            }
        };

        SidebarNavHost.SizeChanged += (_, _) => UpdateNavIndicator();
        SidebarNavScroll.ScrollChanged += (_, _) => UpdateNavIndicator();
        _shell.HubNav.CollectionChanged += (_, _) => UpdateNavIndicator();
        _shell.UtilitiesNav.CollectionChanged += (_, _) => UpdateNavIndicator();
        _shell.MaintenanceNav.CollectionChanged += (_, _) => UpdateNavIndicator();
        StateChanged += (_, _) => UpdateMaximizeButtonState();

        ApplySidebarChrome(animate: false);
        SizeChanged += (_, _) =>
        {
            if (_shell.IsGlassActive && ActualWidth > 0 && ActualHeight > 0)
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                GlassBackdropService.Instance.ScheduleRebuild(ActualWidth, ActualHeight, dpi.DpiScaleX, dpi.DpiScaleY);
            }
        };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
            var perf = PerformanceProfile.Parse(_ws.Settings.PerformanceMode);
            ThemeService.Apply(_ws.Settings.ThemeMode, _ws.Settings.AccentTheme, _ws.Settings.StyleMode, this,
                allowGlassBlur: perf.AllowGlassBlur, animationsMode: _ws.Settings.AnimationsMode, performanceMode: _ws.Settings.PerformanceMode, appearance: _ws.Settings);
            SyncBackdropLayer();
        };

        GlassBackdropService.Instance.BackdropUpdated += () => Dispatcher.BeginInvoke(SyncBackdropLayer);
        ThemeService.ThemeChanged += (_, _) => Dispatcher.BeginInvoke(SyncBackdropLayer);

        Loaded += async (_, _) =>
        {
            UpdateNavIndicator();
            if (startLocked && _ws.Settings.LockEnabled) RequestLock();
            await _ws.Catalogue.RefreshAsync();
            _ws.SyncDriveScopeOptions();
            _ws.Catalogue.ReadHealthCommand.ExecuteAsync(null).SafeFireAndForget(context: "ReadHealth");
            // On first install (no indexed volumes yet), automatically index all connected internal drives sequentially.
            if (_ws.Catalogue.IndexedVolumes.Count == 0 && !_ws.Catalogue.Indexing)
            {
                var targets = _ws.Catalogue.Rows
                    .Where(r => r.CanIndex && r.Source.Online && r.Source.Disk.Connection == Domain.ConnectionKind.Internal)
                    .ToList();
                if (targets.Count == 0)
                {
                    var fallback = _ws.Catalogue.Rows.FirstOrDefault(r => r.CanIndex && r.Source.Online);
                    if (fallback is not null) targets.Add(fallback);
                }
                if (targets.Count > 0)
                {
                    _ws.Toasts.Show("Auto-indexing started", $"Building initial catalogue for {targets.Count} drive{(targets.Count == 1 ? "" : "s")}…", "info");
                    _ = Task.Run(async () =>
                    {
                        foreach (var row in targets)
                        {
                            if (_ws.Catalogue.LifetimeToken.IsCancellationRequested) break;
                            await Dispatcher.InvokeAsync(async () =>
                            {
                                try { await _ws.Catalogue.IndexAsync(row); }
                                catch { }
                            }).Task.Unwrap();
                        }
                    });
                }
            }
        };
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (_shell.IsGlassActive && ActualWidth > 0 && ActualHeight > 0)
            GlassBackdropService.Instance.ScheduleRebuild(ActualWidth, ActualHeight, newDpi.DpiScaleX, newDpi.DpiScaleY, immediate: true);
    }

    private void UpdateNavIndicator()
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, () =>
        {
            if (_shell.SidebarCollapsed)
            {
                SidebarNavIndicator.Visibility = Visibility.Collapsed;
                return;
            }
            SidebarNavHost.UpdateLayout();
            Button? activeBtn = FindActiveNavButton(SidebarNavHost);
            Motion.SlideNavIndicator(SidebarNavIndicator, activeBtn, SidebarNavHost);
        });
    }

    private static Button? FindActiveNavButton(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button btn && Equals(btn.Tag, "Active")) return btn;
            if (FindActiveNavButton(child) is { } found) return found;
        }
        return null;
    }

    internal void ApplySidebarChrome(bool animate = true)
    {
        double targetWidth = _shell.IsGlassActive
            ? (_shell.SidebarCollapsed ? 76 : 252)
            : (_shell.SidebarCollapsed ? 64 : 240);

        if (animate && Motion.CurrentMode != MotionMode.Off && SidebarBorder.Width > 0)
        {
            var anim = new DoubleAnimation(targetWidth, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            SidebarBorder.BeginAnimation(WidthProperty, anim);
        }
        else
        {
            SidebarBorder.BeginAnimation(WidthProperty, null);
            SidebarBorder.Width = targetWidth;
        }

        if (_shell.IsGlassActive)
        {
            SidebarBorder.Margin = new Thickness(12, 10, 0, 14);
            SidebarBorder.CornerRadius = new CornerRadius(24);
            SidebarBorder.BorderThickness = new Thickness(1);
            SidebarBorder.SetResourceReference(Border.BorderBrushProperty, "GlassBorderBrush");
            GlassBehavior.ApplyFrost(SidebarBorder, force: true);
        }
        else
        {
            SidebarBorder.Margin = new Thickness(0);
            SidebarBorder.CornerRadius = new CornerRadius(0);
            SidebarBorder.BorderThickness = new Thickness(0, 0, 1, 0);
            SidebarBorder.ClearValue(Border.BackgroundProperty);
            SidebarBorder.SetResourceReference(Border.BorderBrushProperty, "ChromeDividerBrush");
            SidebarBorder.SetResourceReference(Border.BackgroundProperty, "SidebarBrush");
        }
    }

    private void UpdateMaximizeButtonState()
    {
        var isMax = WindowState == WindowState.Maximized;
        MaximizeGlyph.Data = (Geometry)FindResource(isMax ? "IconWindowRestore" : "IconMaximize");
        MaximizeBtn.ToolTip = isMax ? "Restore Down" : "Maximize";
        RootGrid.Margin = new Thickness(0);
    }

    private static readonly SolidColorBrush ScrimDarkBrush = CreateFrozenBrush(Color.FromArgb(0xD8, 0x10, 0x13, 0x1A));
    private static readonly SolidColorBrush ScrimLightBrush = CreateFrozenBrush(Color.FromArgb(0xE0, 0xF8, 0xFA, 0xFC));
    private static readonly SolidColorBrush AdaptiveLightText = CreateFrozenBrush(Color.FromRgb(0xF4, 0xF7, 0xFC));
    private static readonly SolidColorBrush AdaptiveLightDim = CreateFrozenBrush(Color.FromRgb(0xC2, 0xCB, 0xDC));
    private static readonly SolidColorBrush AdaptiveLightMute = CreateFrozenBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
    private static readonly SolidColorBrush AdaptiveDarkText = CreateFrozenBrush(Color.FromRgb(0x0F, 0x17, 0x2A));
    private static readonly SolidColorBrush AdaptiveDarkDim = CreateFrozenBrush(Color.FromRgb(0x33, 0x41, 0x55));
    private static readonly SolidColorBrush AdaptiveDarkMute = CreateFrozenBrush(Color.FromRgb(0x64, 0x74, 0x8B));

    private static SolidColorBrush CreateFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private void ApplyAdaptiveChromeContrast()
    {
        var svc = GlassBackdropService.Instance;
        var app = System.Windows.Application.Current;
        var themeText = app?.TryFindResource("TextBrush") as Brush;
        var themeDim = app?.TryFindResource("TextDimBrush") as Brush;

        if (!svc.HasCustomBackground)
        {
            SidebarBorder.Resources.Remove("TextBrush");
            SidebarBorder.Resources.Remove("TextDimBrush");
            SidebarBorder.Resources.Remove("TextMuteBrush");
            Resources.Remove("TitleBarTextBrush");
            if (themeText is not null) Resources["PageHeaderTextBrush"] = themeText;
            if (themeDim is not null) Resources["PageHeaderDimBrush"] = themeDim;
            MainContentBorder.SetResourceReference(Border.BackgroundProperty, "MainBgBrush");
            if (!_shell.IsGlassActive)
                SidebarBorder.SetResourceReference(Border.BackgroundProperty, "SidebarBrush");
            return;
        }

        // Let the custom background image/solid show through behind cards in both Flat & Glass modes.
        MainContentBorder.Background = Brushes.Transparent;

        // Page header & title bar sit directly over the wallpaper in both Flat & Glass modes.
        bool bgDark = svc.IsBackdropDark;
        Resources["TitleBarTextBrush"] = bgDark ? AdaptiveLightText : AdaptiveDarkText;
        Resources["PageHeaderTextBrush"] = bgDark ? AdaptiveLightText : AdaptiveDarkText;
        Resources["PageHeaderDimBrush"] = bgDark ? AdaptiveLightDim : AdaptiveDarkDim;

        if (_shell.IsGlassActive)
        {
            // Glass sidebar is a frosted card tinted by the theme (light frost in Glass Light,
            // dark frost in Glass Dark). Keep the theme's own text brushes so text stays legible.
            SidebarBorder.Resources.Remove("TextBrush");
            SidebarBorder.Resources.Remove("TextDimBrush");
            SidebarBorder.Resources.Remove("TextMuteBrush");
        }
        else
        {
            // Flat + custom background: apply matching adaptive scrim and text brushes to the sidebar.
            bool sidebarDark = svc.IsSidebarBackdropDark;
            SidebarBorder.Resources["TextBrush"] = sidebarDark ? AdaptiveLightText : AdaptiveDarkText;
            SidebarBorder.Resources["TextDimBrush"] = sidebarDark ? AdaptiveLightDim : AdaptiveDarkDim;
            SidebarBorder.Resources["TextMuteBrush"] = sidebarDark ? AdaptiveLightMute : AdaptiveDarkMute;
            SidebarBorder.Background = sidebarDark ? ScrimDarkBrush : ScrimLightBrush;
        }
    }

    private void SyncBackdropLayer()
    {
        var svc = GlassBackdropService.Instance;
        GlassBackdrop.IsDark = svc.IsGlassDark || !ThemeService.ResolveIsLight(_ws.Settings.ThemeMode);
        GlassBackdrop.BackgroundType = svc.BackgroundType;
        GlassBackdrop.SolidColor = svc.SolidColor;
        GlassBackdrop.CustomImage = svc.CustomImage;
        GlassBackdrop.ImageFit = svc.ImageFit;
        GlassBackdrop.ImagePosition = svc.ImagePosition;
        GlassBackdrop.DimAlpha = svc.BackgroundType == "Default" ? 0.0 : svc.EffectiveDim;
        GlassBackdrop.Visibility = (_shell.IsGlassActive || svc.HasCustomBackground) ? Visibility.Visible : Visibility.Collapsed;
        ApplyAdaptiveChromeContrast();
    }

    private bool _maxButtonPressed;
    private System.Windows.Threading.DispatcherTimer? _settingChangeDebounce;
    private bool _lastHighContrast = SystemParameters.HighContrast;

    private static bool IsImmersiveColorSet(IntPtr lParam)
    {
        if (lParam == IntPtr.Zero) return false;
        try
        {
            var s = Marshal.PtrToStringAuto(lParam);
            return string.Equals(s, "ImmersiveColorSet", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private void ScheduleThemeReload()
    {
        _settingChangeDebounce ??= new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _settingChangeDebounce.Stop();
        _settingChangeDebounce.Tick -= OnSettingChangeDebounceTick;
        _settingChangeDebounce.Tick += OnSettingChangeDebounceTick;
        _settingChangeDebounce.Start();
    }

    private void OnSettingChangeDebounceTick(object? sender, EventArgs e)
    {
        _settingChangeDebounce?.Stop();
        if (!ThemeService.HasResolvedThemeChanged(_ws.Settings.ThemeMode, _ws.Settings.AccentTheme, _ws.Settings.StyleMode, _ws.Settings))
            return;

        var perf = PerformanceProfile.Parse(_ws.Settings.PerformanceMode);
        ThemeService.Apply(_ws.Settings.ThemeMode, _ws.Settings.AccentTheme, _ws.Settings.StyleMode, this,
            allowGlassBlur: perf.AllowGlassBlur, animationsMode: _ws.Settings.AnimationsMode, performanceMode: _ws.Settings.PerformanceMode, appearance: _ws.Settings);
        SyncBackdropLayer();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        const int WM_NCHITTEST = 0x0084;
        const int WM_NCMOUSEMOVE = 0x00A0;
        const int WM_NCLBUTTONDOWN = 0x00A1;
        const int WM_NCLBUTTONUP = 0x00A2;
        const int WM_NCMOUSELEAVE = 0x02A2;
        const int HTMAXBUTTON = 9;

        switch (msg)
        {
            case WM_GETMINMAXINFO:
                WmGetMinMaxInfo(hwnd, lParam);
                handled = true;
                return IntPtr.Zero;

            case 0x001A: // WM_SETTINGCHANGE — only ImmersiveColorSet or HighContrast change (7.3)
                var hcNow = SystemParameters.HighContrast;
                var hcChanged = hcNow != _lastHighContrast;
                _lastHighContrast = hcNow;
                if (hcChanged || IsImmersiveColorSet(lParam))
                    Dispatcher.BeginInvoke(ScheduleThemeReload);
                break;

            case WM_NCHITTEST:
                if (IsOverMaximizeButton(lParam))
                {
                    handled = true;
                    return (IntPtr)HTMAXBUTTON;
                }
                break;

            case WM_NCMOUSEMOVE:
                if (wParam.ToInt32() == HTMAXBUTTON)
                {
                    MaximizeBtn.Background = (Brush)FindResource("HoverBrush");
                    handled = true;
                }
                else
                {
                    MaximizeBtn.ClearValue(BackgroundProperty);
                }
                break;

            case WM_NCMOUSELEAVE:
                _maxButtonPressed = false;
                MaximizeBtn.ClearValue(BackgroundProperty);
                break;

            case WM_NCLBUTTONDOWN:
                if (wParam.ToInt32() == HTMAXBUTTON)
                {
                    _maxButtonPressed = true;
                    handled = true;
                }
                break;

            case WM_NCLBUTTONUP:
                if (wParam.ToInt32() == HTMAXBUTTON && _maxButtonPressed)
                {
                    _maxButtonPressed = false;
                    Maximize_Click(this, new RoutedEventArgs());
                    handled = true;
                }
                break;
        }
        return IntPtr.Zero;
    }

    private bool IsOverMaximizeButton(IntPtr lParam)
    {
        try
        {
            if (!MaximizeBtn.IsVisible || MaximizeBtn.ActualWidth <= 0) return false;
            int raw = unchecked((int)lParam.ToInt64());
            int x = (short)(raw & 0xFFFF);
            int y = (short)((raw >> 16) & 0xFFFF);
            var tl = MaximizeBtn.PointToScreen(new Point(0, 0));
            var br = MaximizeBtn.PointToScreen(new Point(MaximizeBtn.ActualWidth, MaximizeBtn.ActualHeight));
            return x >= tl.X && x <= br.X && y >= tl.Y && y <= br.Y;
        }
        catch { return false; }
    }

    private void WmGetMinMaxInfo(IntPtr hwnd, IntPtr lParam)
    {
        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        var monitor = MonitorFromWindow(hwnd, 0x00000002 /* MONITOR_DEFAULTTONEAREST */);
        if (monitor != IntPtr.Zero)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref mi))
            {
                mmi.ptMaxPosition.x = Math.Abs(mi.rcWork.left - mi.rcMonitor.left);
                mmi.ptMaxPosition.y = Math.Abs(mi.rcWork.top - mi.rcMonitor.top);
                mmi.ptMaxSize.x = Math.Abs(mi.rcWork.right - mi.rcWork.left);
                mmi.ptMaxSize.y = Math.Abs(mi.rcWork.bottom - mi.rcWork.top);
            }
        }
        var dpi = VisualTreeHelper.GetDpi(this);
        mmi.ptMinTrackSize.x = (int)Math.Ceiling(MinWidth * dpi.DpiScaleX);
        mmi.ptMinTrackSize.y = (int)Math.Ceiling(MinHeight * dpi.DpiScaleY);
        Marshal.StructureToPtr(mmi, lParam, true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO { public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    private async Task<bool> ConnectCloudDialogAsync(DetectedCloudClient client)
    {
        var dlg = new ThemedDialog(this, $"Connect {client.DisplayName}")
        {
            Width = 500,
            SizeToContent = SizeToContent.Height
        };

        var sp = new StackPanel { Margin = new Thickness(24) };
        sp.Children.Add(new TextBlock { Text = client.DisplayName, FontSize = 18, FontWeight = FontWeights.SemiBold });
        var body = new TextBlock
        {
            Text = client.IsConnected
                ? $"Connected to:\n{client.LocalFolder}"
                : client.Provider == "Rclone"
                    ? "Select rclone.exe (or install rclone) to enable S3 / WebDAV remote backups."
                    : $"Choose your local {client.DisplayName} sync folder. Files mirrored here are uploaded automatically by the {client.DisplayName} desktop app.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 16)
        };
        body.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
        sp.Children.Add(body);

        var changed = false;
        var row = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };

        if (!string.IsNullOrWhiteSpace(client.DownloadUrl))
        {
            var dl = new Button { Content = $"Get {client.DisplayName}", Margin = new Thickness(0, 0, 8, 4) };
            dl.SetResourceReference(StyleProperty, "GhostButton");
            dl.Click += (_, _) =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(client.DownloadUrl) { UseShellExecute = true }); }
                catch { }
            };
            row.Children.Add(dl);
        }

        if (client.IsManual)
        {
            var disc = new Button { Content = "Disconnect", Margin = new Thickness(0, 0, 8, 4) };
            disc.SetResourceReference(StyleProperty, "DangerButton");
            disc.Click += (_, _) => DisconnectCloudAsync().SafeFireAndForget(context: "DisconnectCloud");
            row.Children.Add(disc);

            async Task DisconnectCloudAsync()
            {
                try
                {
                    await _ws.StateStore.DeleteCloudLinkAsync(client.Provider);
                    _ws.Toasts.Show("Disconnected", $"{client.DisplayName} link removed.", "ok");
                    changed = true;
                    dlg.Close();
                }
                catch (Exception ex) { _ws.Toasts.Show("Disconnect failed", ex.Message, "error"); }
            }
        }

        var browse = new Button
        {
            Content = client.Provider == "Rclone" ? "Locate rclone.exe…" : "Choose folder…",
            IsDefault = true,
            Margin = new Thickness(0, 0, 0, 4)
        };
        browse.SetResourceReference(StyleProperty, "PrimaryButton");
        browse.Click += (_, _) => BrowseCloudAsync().SafeFireAndForget(context: "BrowseCloud");
        async Task BrowseCloudAsync()
        {
            try
            {
                if (client.Provider == "Rclone")
                {
                    var fd = new Microsoft.Win32.OpenFileDialog { Title = "Locate rclone.exe", Filter = "rclone executable (rclone.exe)|rclone.exe|All executables (*.exe)|*.exe" };
                    if (fd.ShowDialog(dlg) == true)
                    {
                        await _ws.StateStore.SaveCloudLinkAsync(client.Provider, fd.FileName);
                        _ws.Toasts.Show("Connected", $"rclone linked: {fd.FileName}", "ok");
                        changed = true;
                        dlg.Close();
                    }
                }
                else
                {
                    var fd = new Microsoft.Win32.OpenFolderDialog { Title = $"Select {client.DisplayName} sync folder" };
                    if (fd.ShowDialog(dlg) == true)
                    {
                        await _ws.StateStore.SaveCloudLinkAsync(client.Provider, fd.FolderName);
                        _ws.Toasts.Show("Connected", $"{client.DisplayName} → {fd.FolderName}", "ok");
                        changed = true;
                        dlg.Close();
                    }
                }
            }
            catch (Exception ex) { _ws.Toasts.Show("Connect failed", ex.Message, "error"); }
        }
        row.Children.Add(browse);

        sp.Children.Add(row);
        dlg.Content = sp;
        dlg.ShowDialog();
        await Task.CompletedTask;
        return changed;
    }

    private void RequestLock()
    {
        if (!_ws.Settings.LockEnabled)
        {
            _ws.Navigation.Navigate(AppPage.Settings);
            _ws.Messenger.Send(new SettingsTabMessage("Security"));
            _ws.Toasts.Show("Set a PIN first", "Add a PIN or password in Security to lock the app.", "warn");
            return;
        }
        _lockVm.RefreshAvailability();
        _shell.IsLocked = true;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_shell.IsLocked) return;

        if (e.Key == Key.Escape && _shell.IsPaletteOpen)
        {
            _shell.IsPaletteOpen = false;
            e.Handled = true;
            return;
        }

        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
#if DEBUG
        if (ctrl && shift && e.Key == Key.T)
        {
            if (_ws.Navigation.CurrentPage == AppPage.ThemeLab)
                _ws.Navigation.GoBack();
            else
                _ws.Navigation.Navigate(AppPage.ThemeLab);
            e.Handled = true;
            return;
        }
#endif
        if (ctrl && e.Key == Key.K) { _shell.IsPaletteOpen = !_shell.IsPaletteOpen; e.Handled = true; }
        else if (ctrl && e.Key == Key.B) { _shell.ToggleSidebarCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.Key == Key.L) { RequestLock(); e.Handled = true; }
        else if (ctrl && e.Key == Key.OemComma) { _ws.Navigation.Navigate(AppPage.Settings); e.Handled = true; }
        else if (ctrl && e.Key == Key.D1) { _ws.Navigation.Navigate(AppPage.Overview); e.Handled = true; }
        else if (ctrl && e.Key == Key.D2) { _ws.Navigation.Navigate(AppPage.Drives); e.Handled = true; }
        else if (ctrl && e.Key == Key.R || e.Key == Key.F5)
        {
            if (_ws.Catalogue.RefreshCommand.CanExecute(null)) _ws.Catalogue.RefreshCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void FilterPalette(string query)
    {
        var matches = _paletteActions
            .Where(a => string.IsNullOrWhiteSpace(query) || a.Label.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(a => a.Label)
            .ToList();
        if (!string.IsNullOrWhiteSpace(query))
            matches.Insert(0, $"Search catalogue for \"{query}\"");
        PaletteList.ItemsSource = matches;
        if (matches.Count > 0) PaletteList.SelectedIndex = 0;
    }

    private void PaletteInput_TextChanged(object sender, TextChangedEventArgs e) => FilterPalette(PaletteInput.Text);
    private void PaletteScrim_MouseDown(object sender, MouseButtonEventArgs e) => _shell.IsPaletteOpen = false;

    private void ExecutePaletteSelection()
    {
        if (PaletteList.SelectedItem is not string label) return;
        _shell.IsPaletteOpen = false;
        if (label.StartsWith("Search catalogue for ", StringComparison.Ordinal))
        {
            var q = PaletteInput.Text.Trim();
            _ws.Navigation.Navigate(AppPage.Search, q);
            _ws.Messenger.Send(new SearchJumpMessage(q));
            return;
        }
        _paletteActions.FirstOrDefault(a => a.Label == label).Run?.Invoke();
    }

    private void PaletteInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { ExecutePaletteSelection(); e.Handled = true; }
        else if (e.Key == Key.Down && PaletteList.Items.Count > 0) { PaletteList.Focus(); e.Handled = true; }
    }

    private void PaletteList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { ExecutePaletteSelection(); e.Handled = true; }
    }

    private void PaletteList_Activate(object sender, MouseButtonEventArgs e) => ExecutePaletteSelection();

    private string? SaveFileDialog(string defaultName)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = defaultName,
            Filter = "CSV (*.csv)|*.csv|JSON (*.json)|*.json|SQLite (*.db)|*.db|All files (*.*)|*.*"
        };
        return dlg.ShowDialog(this) == true ? dlg.FileName : null;
    }

    private string ShowPrompt(string title, string message, string cancel, string accept, string? alternate = null)
    {
        var dlg = new ThemedDialog(this, title)
        {
            MinWidth = 460,
            MaxWidth = 600,
            SizeToContent = SizeToContent.WidthAndHeight
        };
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold });
        var msg = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 20) };
        msg.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
        panel.Children.Add(msg);
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var result = cancel;
        foreach (var label in new[] { cancel, alternate, accept })
        {
            if (label is null) continue;
            var btn = new Button
            {
                Content = label,
                Margin = new Thickness(8, 0, 0, 0),
                IsCancel = label == cancel,
                IsDefault = label == accept
            };
            if (label == accept) btn.SetResourceReference(StyleProperty, "PrimaryButton");
            if (label != cancel) btn.Click += (_, _) => { result = label; dlg.DialogResult = true; };
            row.Children.Add(btn);
        }
        panel.Children.Add(row);
        dlg.Content = panel;
        dlg.ShowDialog();
        return result;
    }

    private async Task IndexDriveDialogAsync(DriveRowViewModel row)
    {
        try
        {
            var res = ShowPrompt("Update offline catalogue",
                $"Update the saved folder and file catalogue for {row.Title}?\n\nOnly names, paths, sizes, and modified dates are read.",
                "Cancel", "Update index");
            if (res == "Update index")
            {
                var ok = await _ws.Catalogue.IndexAsync(row);
                if (ok)
                    await _ws.RecordActivityAsync("index", "Index updated", $"{row.Title} · catalogue refreshed");
            }
        }
        catch (Exception ex) { _ws.Toasts.Show("Index failed", ex.Message, "error"); }
    }

    private async Task AssociateDriveDialogAsync(DriveRowViewModel row)
    {
        try
        {
            var saved = await _ws.Catalogue.GetSavedAsync();
            var list = new ListBox { ItemsSource = saved.Select(s => s.Name).ToList(), Height = 160, Margin = new Thickness(0, 12, 0, 16) };
            var dlg = new ThemedDialog(this, "Associate drive")
            {
                Width = 460,
                SizeToContent = SizeToContent.Height
            };
            var sp = new StackPanel { Margin = new Thickness(24) };
            sp.Children.Add(new TextBlock { Text = $"Associate {row.Title} with a saved catalogue (or register new):", TextWrapping = TextWrapping.Wrap });
            sp.Children.Add(list);
            var ok = new Button { Content = "Confirm", IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right };
            ok.SetResourceReference(StyleProperty, "PrimaryButton");
            ok.Click += (_, _) => dlg.DialogResult = true;
            sp.Children.Add(ok);
            dlg.Content = sp;
            if (dlg.ShowDialog() == true)
            {
                Guid? id = list.SelectedIndex >= 0 ? saved[list.SelectedIndex].Id : null;
                await _ws.Catalogue.AssociateAsync(row, id);
            }
        }
        catch (Exception ex) { _ws.Toasts.Show("Associate failed", ex.Message, "error"); }
    }

    private void ManageDriveDialog(DriveRowViewModel row)
    {
        if (row.Source.Saved is not { } drive) return;
        var nameBox = new TextBox { Text = drive.Name, Margin = new Thickness(0, 8, 0, 16) };
        var dlg = new ThemedDialog(this, "Manage drive")
        {
            Width = 440,
            SizeToContent = SizeToContent.Height
        };
        var sp = new StackPanel { Margin = new Thickness(24) };
        sp.Children.Add(new TextBlock { Text = "Drive nickname", FontWeight = FontWeights.SemiBold });
        sp.Children.Add(nameBox);
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var forget = new Button { Content = "Forget catalogue", Margin = new Thickness(0, 0, 8, 0) };
        forget.SetResourceReference(StyleProperty, "DangerButton");
        var save = new Button { Content = "Save", IsDefault = true };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        forget.Click += (_, _) => ForgetDriveAsync().SafeFireAndForget(context: "ForgetDrive");
        save.Click += (_, _) => SaveDriveNameAsync().SafeFireAndForget(context: "SaveDriveName");
        async Task ForgetDriveAsync()
        {
            try
            {
                if (ShowPrompt("Forget catalogue", $"Remove saved catalogue for {drive.Name}? Files stay intact.", "Cancel", "Forget") == "Forget")
                {
                    await _ws.Catalogue.ManageDriveAsync(drive.Id, null, true);
                    dlg.Close();
                }
            }
            catch (Exception ex) { _ws.Toasts.Show("Forget failed", ex.Message, "error"); }
        }
        async Task SaveDriveNameAsync()
        {
            try
            {
                await _ws.Catalogue.ManageDriveAsync(drive.Id, nameBox.Text.Trim(), false);
                dlg.Close();
            }
            catch (Exception ex) { _ws.Toasts.Show("Save failed", ex.Message, "error"); }
        }
        btns.Children.Add(forget);
        btns.Children.Add(save);
        sp.Children.Add(btns);
        dlg.Content = sp;
        dlg.ShowDialog();
    }
}
