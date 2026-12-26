using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using SmartDiskHub.Application;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.ViewModels;
using SmartDiskHub.Infrastructure;

namespace SmartDiskHub.Desktop;

public partial class App : System.Windows.Application
{
    private ServiceProvider? _services;
    private AppLogService? _log;
    private TrayService? _tray;
    private EventWaitHandle? _openSignal;
    private RegisteredWaitHandle? _listener;
    private string? _logPath;
    private string? _stateDir;
    private readonly object _logLock = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;

        AppDomain.CurrentDomain.UnhandledException += (_, ua) =>
        {
            if (ua.ExceptionObject is Exception ex)
            {
                LogError(ex, "AppDomain");
                _log?.Error("AppDomain", ex);
            }
        };
        DispatcherUnhandledException += (_, ua) =>
        {
            LogError(ua.Exception, "Dispatcher");
            _log?.Error("Dispatcher", ua.Exception);
            ua.Handled = true;
            ShowCrashDialog(ua.Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, ua) =>
        {
            LogError(ua.Exception, "TaskScheduler");
            _log?.Error("TaskScheduler", ua.Exception);
            ua.SetObserved();
        };

        var dataIndex = Array.IndexOf(args, "--data-dir");
        var isolated = dataIndex >= 0 && args.Length > dataIndex + 1;
        var dbPath = isolated ? Path.Combine(args[dataIndex + 1], "catalogue.db") : CatalogueRepository.DefaultPath;
        var settingsPath = LocalAppSettings.FileForCatalogue(dbPath);
        _stateDir = Path.GetDirectoryName(Path.GetFullPath(dbPath))!;
        _logPath = Path.Combine(_stateDir, "errors.log");

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var settings = LocalAppSettings.Load(settingsPath);
        if (!File.Exists(settingsPath) || !settings.HasCompletedFirstRun)
        {
            var recommended = PerformanceProfile.RecommendedForSystem().ToString();
            if (!string.Equals(settings.PerformanceMode, recommended, StringComparison.OrdinalIgnoreCase))
            {
                settings = settings with { PerformanceMode = recommended };
                settings.Save(settingsPath);
            }
        }
        if (!isolated)
        {
            try { StartupRegistration.Apply(settings.StartWithWindows); }
            catch (Exception ex) { LogError(ex, "Startup registration"); }
        }

        var startup = args.Contains("--startup");
        if (startup && !settings.StartWithWindows) { Shutdown(); return; }

        var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(dbPath).ToUpperInvariant())));
        _openSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\SmartDiskHub.Open." + id, out var first);
        if (!first)
        {
            if (!startup) _openSignal.Set();
            Shutdown();
            return;
        }

        // Plain lightweight ServiceCollection (no Host.CreateApplicationBuilder watchers or UserSecrets)
        var logDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dbPath))!, "logs");
        _log = new AppLogService(logDir);
        var services = new ServiceCollection();
        services.AddSingleton(_log);
        services.AddSingleton<IMessenger>(WeakReferenceMessenger.Default);
        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<IDriveScope, DriveScopeService>();
        services.AddSingleton<ToastService>();
        services.AddSingleton<OperationProgressService>();
        services.AddSingleton(_ => new LocalStateStore(dbPath));
        services.AddSingleton<ICatalogueRepository>(sp =>
        {
            var perf = PerformanceProfile.Parse(settings.PerformanceMode);
            var log = sp.GetRequiredService<AppLogService>();
            return new CatalogueRepository(dbPath, perf.ToSqliteBudget(), msg => log.Info("SQLite", msg));
        });
        services.AddSingleton<IDriveDiscovery>(_ => new WindowsDriveDiscovery { SkipSleeping = settings.SkipSleeping });
        services.AddSingleton<IFileCatalogueScanner>(_ =>
        {
            var sc = new FileCatalogueScanner();
            sc.SetExcludedFolders(settings.ExcludedFolders ?? FileCatalogueScanner.DefaultExcludedFolders);
            return sc;
        });
        services.AddSingleton(sp =>
            new DriveCatalogueService(
                sp.GetRequiredService<ICatalogueRepository>(),
                sp.GetRequiredService<IDriveDiscovery>(),
                sp.GetRequiredService<IFileCatalogueScanner>(),
                dbPath,
                sp.GetRequiredService<IMessenger>(),
                sp.GetRequiredService<AppLogService>(),
                sp.GetRequiredService<OperationProgressService>()));
        services.AddSingleton<DuplicateScanCoordinator>();
        services.AddSingleton<TransferCoordinator>();
        services.AddSingleton(sp => new AppWorkspace(
            sp.GetRequiredService<DriveCatalogueService>(),
            sp.GetRequiredService<DuplicateScanCoordinator>(),
            sp.GetRequiredService<TransferCoordinator>(),
            sp.GetRequiredService<OperationProgressService>(),
            sp.GetRequiredService<LocalStateStore>(),
            sp.GetRequiredService<IDriveScope>(),
            sp.GetRequiredService<INavigationService>(),
            sp.GetRequiredService<IMessenger>(),
            sp.GetRequiredService<ToastService>(),
            settings,
            settingsPath,
            dbPath,
            manageWindowsStartup: !isolated));

        var initPerf = PerformanceProfile.Parse(settings.PerformanceMode);
        ShellPreviewService.ConfigureLimits(initPerf.PreviewCacheItems, initPerf.PreviewCacheMb, initPerf.ThumbnailsEnabled);

        // Page VMs are transient so ShellViewModel's LRU cache evicts inactive VMs for GC
        services.AddTransient<OverviewViewModel>();
        services.AddTransient<DrivesViewModel>();
        services.AddTransient<SearchViewModel>();
        services.AddTransient<DuplicatesViewModel>();
        services.AddTransient<CompareViewModel>();
        services.AddTransient<AnalyzerViewModel>();
        services.AddTransient<TransfersViewModel>();
        services.AddTransient<SyncViewModel>();
        services.AddTransient<HealthViewModel>();
        services.AddTransient<CleanerViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<ThemeLabViewModel>();
        services.AddSingleton<LockViewModel>();
        services.AddSingleton<Func<Stores.AppPage, PageViewModelBase>>(sp => page => page switch
        {
            Stores.AppPage.Overview => sp.GetRequiredService<OverviewViewModel>(),
            Stores.AppPage.Drives => sp.GetRequiredService<DrivesViewModel>(),
            Stores.AppPage.Search => sp.GetRequiredService<SearchViewModel>(),
            Stores.AppPage.Duplicates => sp.GetRequiredService<DuplicatesViewModel>(),
            Stores.AppPage.Compare => sp.GetRequiredService<CompareViewModel>(),
            Stores.AppPage.Analyzer => sp.GetRequiredService<AnalyzerViewModel>(),
            Stores.AppPage.Transfers => sp.GetRequiredService<TransfersViewModel>(),
            Stores.AppPage.Sync => sp.GetRequiredService<SyncViewModel>(),
            Stores.AppPage.Health => sp.GetRequiredService<HealthViewModel>(),
            Stores.AppPage.Cleaner => sp.GetRequiredService<CleanerViewModel>(),
            Stores.AppPage.Settings => sp.GetRequiredService<SettingsViewModel>(),
            Stores.AppPage.Lock => sp.GetRequiredService<LockViewModel>(),
            Stores.AppPage.ThemeLab => sp.GetRequiredService<ThemeLabViewModel>(),
            _ => sp.GetRequiredService<OverviewViewModel>()
        });
        services.AddSingleton<ShellViewModel>();

        _services = services.BuildServiceProvider();

        var stateStore = _services.GetRequiredService<LocalStateStore>();
        var progressSvc = _services.GetRequiredService<OperationProgressService>();
        var hubStatePath = Path.Combine(_stateDir!, "hub-state.db");
        _ = StartupRecoveryService.RunStartupChecksAsync(dbPath, hubStatePath, _stateDir!, stateStore, progressSvc, _log)
            .ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully)
                {
                    var rep = t.Result;
                    if (rep.HubStateCorrupt)
                    {
                        Dispatcher.InvokeAsync(() =>
                            _services?.GetRequiredService<ToastService>().Show(
                                "State database recovered",
                                "hub-state.db was corrupted; a backup was saved and defaults were restored.",
                                "warn"));
                    }
                    else if (rep.CatalogueRebuilt)
                    {
                        Dispatcher.InvokeAsync(() =>
                            _services?.GetRequiredService<ToastService>().Show(
                                "Catalogue reset",
                                "The drive index was corrupted after an unexpected shutdown and needs to be re-indexed.",
                                "warn"));
                    }
                }
            });

        _tray = new TrayService();
        _tray.Initialize(() => Dispatcher.InvokeAsync(OpenMainWindow), () => Dispatcher.InvokeAsync(Shutdown),
            settingsPath, stateStore);
        progressSvc.OperationsChanged += () => Dispatcher.InvokeAsync(() => _tray?.UpdateTooltip(progressSvc.TraySummary));

        _listener = ThreadPool.RegisterWaitForSingleObject(_openSignal, (_, _) => Dispatcher.InvokeAsync(OpenMainWindow),
            null, Timeout.Infinite, false);

#if DEBUG
        var motionDirIndex = Array.IndexOf(args, "--record-motion");
        if (motionDirIndex >= 0 && args.Length > motionDirIndex + 1)
        {
            OpenMainWindow();
            _ = RecordMotionFramesAsync(args[motionDirIndex + 1]);
            return;
        }
        var shotDirIndex = Array.IndexOf(args, "--capture-v2");
        if (shotDirIndex >= 0 && args.Length > shotDirIndex + 1)
        {
            OpenMainWindow();
            _ = CaptureV2ScreenshotsAsync(args[shotDirIndex + 1]);
            return;
        }
        var layoutDirIndex = Array.IndexOf(args, "--capture-layout");
        if (layoutDirIndex >= 0 && args.Length > layoutDirIndex + 1)
        {
            OpenMainWindow();
            _ = CaptureLayoutMatrixAsync(args[layoutDirIndex + 1]);
            return;
        }
#endif

        if (!startup) OpenMainWindow();
    }

    private void OpenMainWindow()
    {
        if (_services is null || Dispatcher.HasShutdownStarted) return;
        if (MainWindow is MainWindow existing)
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Show();
            existing.Activate();
            return;
        }

        var ws = _services.GetRequiredService<AppWorkspace>();
        var perf = PerformanceProfile.Parse(ws.Settings.PerformanceMode);
        ThemeService.Apply(ws.Settings.ThemeMode, ws.Settings.AccentTheme, ws.Settings.StyleMode, allowGlassBlur: perf.AllowGlassBlur, animationsMode: ws.Settings.AnimationsMode, performanceMode: ws.Settings.PerformanceMode);

        var win = new MainWindow(ws,
            _services.GetRequiredService<ShellViewModel>(),
            _services.GetRequiredService<LockViewModel>(),
            startLocked: ws.Settings.LockEnabled);
        MainWindow = win;
        win.Closed += async (_, _) => await CloseGracefullyAsync();
        win.Show();
    }

    private async Task CloseGracefullyAsync()
    {
        try
        {
            if (_services is not null)
            {
                var repo = _services.GetRequiredService<ICatalogueRepository>();
                await repo.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
            }
        }
        catch (Exception ex) { LogError(ex, "Close catalogue"); }
        finally { Shutdown(); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (!string.IsNullOrEmpty(_stateDir))
            StartupRecoveryService.MarkSessionCleanExit(_stateDir);
        _listener?.Unregister(null);
        _openSignal?.Dispose();
        _tray?.Dispose();
        _services?.Dispose();
        base.OnExit(e);
    }

    private bool _showingCrashDialog;

    private void ShowCrashDialog(Exception ex)
    {
        if (_showingCrashDialog) return;
        _showingCrashDialog = true;
        try
        {
            var details = AppLogService.Redact(ex.ToString());
            var result = MessageBox.Show(
                $"Something went wrong, but your data is safe.\n\n{ex.Message}\n\n" +
                "Click Yes to copy redacted error details, No to open the log folder, or Cancel to continue.",
                "Smart Disk HUB Beta — Something went wrong",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning);

            if (result == MessageBoxResult.Yes)
            {
                try { Clipboard.SetText(details); } catch { }
            }
            else if (result == MessageBoxResult.No && _log is not null)
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", _log.LogDirectory) { UseShellExecute = true }); } catch { }
            }
        }
        finally
        {
            _showingCrashDialog = false;
        }
    }

    internal void LogError(Exception error, string context = "Unexpected error")
    {
        _log?.Error(context, error);
        try
        {
            if (_logPath is null) return;
            lock (_logLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_logPath)!);
                File.AppendAllText(_logPath, $"{DateTimeOffset.Now:O} [{context}] {AppLogService.Redact(error.ToString())}{Environment.NewLine}{Environment.NewLine}");
            }
        }
        catch (Exception ex) { Trace.TraceWarning("Log failed: {0}", ex.Message); }
    }

#if DEBUG
    private async Task CaptureV2ScreenshotsAsync(string outDir)
    {
        Directory.CreateDirectory(outDir);
        await Task.Delay(1800);
        if (_services is null || MainWindow is not MainWindow win) { Shutdown(1); return; }
        var nav = _services.GetRequiredService<INavigationService>();
        var ws = _services.GetRequiredService<AppWorkspace>();

        var shellVm = _services.GetRequiredService<ShellViewModel>();
        var modes = new[]
        {
            ("FlatDark", "Dark", "Flat", false, new[] { Stores.AppPage.Overview, Stores.AppPage.Drives, Stores.AppPage.Analyzer, Stores.AppPage.Settings, Stores.AppPage.ThemeLab }),
            ("FlatLight", "Light", "Flat", false, new[] { Stores.AppPage.Overview, Stores.AppPage.Drives, Stores.AppPage.Analyzer }),
            ("GlassLight", "Light", "Glass", true, new[] { Stores.AppPage.ThemeLab, Stores.AppPage.Overview, Stores.AppPage.Drives, Stores.AppPage.Analyzer, Stores.AppPage.Settings }),
            ("GlassDark", "Dark", "Glass", true, new[] { Stores.AppPage.ThemeLab, Stores.AppPage.Overview, Stores.AppPage.Drives, Stores.AppPage.Analyzer, Stores.AppPage.Settings })
        };

        foreach (var (label, mode, style, forceBlur, pages) in modes)
        {
            var isGlass = style == "Glass";
            var isDarkGlass = isGlass && mode == "Dark";
            Services.GlassBackdropService.Instance.ForcePreviewInDebug = forceBlur;
            ThemeService.Apply(mode, ws.Settings.AccentTheme, style, win, allowGlassBlur: true, animationsMode: "Full", performanceMode: "Balanced");
            shellVm.IsGlassActive = isGlass;
            shellVm.IsGlassDark = isDarkGlass;
            win.ApplySidebarChrome();
            if (shellVm.CurrentPageVm is ThemeLabViewModel lab0) lab0.RefreshDiagnostics();
            await Task.Delay(380);
            foreach (var page in pages)
            {
                nav.Navigate(page);
                if (shellVm.CurrentPageVm is ThemeLabViewModel lab) lab.RefreshDiagnostics();
                if (shellVm.CurrentPageVm is AnalyzerViewModel analyzerVm)
                {
                    var waitSw = Stopwatch.StartNew();
                    while (analyzerVm.IsLoading && waitSw.ElapsedMilliseconds < 15000)
                        await Task.Delay(150);
                    await Task.Delay(400);
                }
                else
                {
                    await Task.Delay(620);
                }
                win.UpdateLayout();
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                    (int)Math.Max(1, win.ActualWidth), (int)Math.Max(1, win.ActualHeight), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                rtb.Render(win);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                using var fs = File.Create(Path.Combine(outDir, $"{page}-{label.ToLowerInvariant()}.png"));
                enc.Save(fs);
            }
        }
        Services.GlassBackdropService.Instance.ForcePreviewInDebug = false;
        Shutdown(0);
    }

    private async Task CaptureLayoutMatrixAsync(string outDir)
    {
        Directory.CreateDirectory(outDir);
        await Task.Delay(1200);
        if (_services is null || MainWindow is not MainWindow win) { Shutdown(1); return; }
        var nav = _services.GetRequiredService<INavigationService>();
        var ws = _services.GetRequiredService<AppWorkspace>();
        var shellVm = _services.GetRequiredService<ShellViewModel>();

        var pages = new[]
        {
            Stores.AppPage.Overview, Stores.AppPage.Drives, Stores.AppPage.Search,
            Stores.AppPage.Duplicates, Stores.AppPage.Compare, Stores.AppPage.Analyzer,
            Stores.AppPage.Transfers, Stores.AppPage.Sync, Stores.AppPage.Health,
            Stores.AppPage.Cleaner, Stores.AppPage.Settings
        };
        var themes = new[]
        {
            ("FlatDark", "Dark", "Flat", false),
            ("FlatLight", "Light", "Flat", false),
            ("GlassLight", "Light", "Glass", true),
            ("GlassDark", "Dark", "Glass", true)
        };
        var widths = new[] { 960, 1280, 1440, 1920 };

        foreach (var (tLabel, mode, style, forceBlur) in themes)
        {
            var isGlass = style == "Glass";
            var isDarkGlass = isGlass && mode == "Dark";
            Services.GlassBackdropService.Instance.ForcePreviewInDebug = forceBlur;
            ThemeService.Apply(mode, ws.Settings.AccentTheme, style, win, allowGlassBlur: true, animationsMode: "Off", performanceMode: "Balanced");
            shellVm.IsGlassActive = isGlass;
            shellVm.IsGlassDark = isDarkGlass;
            win.ApplySidebarChrome(animate: false);

            foreach (var w in widths)
            {
                win.Width = w;
                win.Height = Math.Max(600, (int)Math.Round(w * 0.625));
                win.UpdateLayout();
                await Task.Delay(60);
                foreach (var page in pages)
                {
                    nav.Navigate(page);
                    await Task.Delay(60);
                    win.UpdateLayout();
                    var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                        (int)Math.Max(1, win.ActualWidth), (int)Math.Max(1, win.ActualHeight), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    rtb.Render(win);
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                    using var fs = File.Create(Path.Combine(outDir, $"{page}-{tLabel}-{w}.png"));
                    enc.Save(fs);
                }
            }
        }
        Services.GlassBackdropService.Instance.ForcePreviewInDebug = false;
        Shutdown(0);
    }

    private async Task RecordMotionFramesAsync(string framesDir)
    {
        Directory.CreateDirectory(framesDir);
        await Task.Delay(1500);
        if (_services is null || MainWindow is not MainWindow win) { Shutdown(1); return; }
        var nav = _services.GetRequiredService<INavigationService>();
        var ws = _services.GetRequiredService<AppWorkspace>();
        var shellVm = _services.GetRequiredService<ShellViewModel>();

        Services.GlassBackdropService.Instance.ForcePreviewInDebug = true;
        ThemeService.Apply("Dark", ws.Settings.AccentTheme, "Glass", win, allowGlassBlur: true, animationsMode: "Full", performanceMode: "Balanced");
        shellVm.IsGlassActive = true;
        shellVm.IsGlassDark = true;
        win.ApplySidebarChrome();

        int frameIdx = 0;
        var sw = Stopwatch.StartNew();
        async Task CaptureSpan(int count, int intervalMs)
        {
            for (int i = 0; i < count; i++)
            {
                win.UpdateLayout();
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                    (int)Math.Max(1, win.ActualWidth), (int)Math.Max(1, win.ActualHeight), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                rtb.Render(win);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                using (var fs = File.Create(Path.Combine(framesDir, $"frame_{frameIdx:D4}.png")))
                    enc.Save(fs);
                frameIdx++;
                await Task.Delay(intervalMs);
            }
        }

        // 1. Navigate to ThemeLab -> capture page fade/slide, stagger, count-up, bar growth
        nav.Navigate(Stores.AppPage.ThemeLab);
        if (shellVm.CurrentPageVm is ThemeLabViewModel lab1) lab1.RefreshDiagnostics();
        await CaptureSpan(36, 16);

        // 2. Replay motion in ThemeLab
        if (shellVm.CurrentPageVm is ThemeLabViewModel lab2) lab2.ReplayMotionCommand.Execute(null);
        await CaptureSpan(36, 16);

        // 3. Navigate to Overview (nav indicator slide + page transition)
        nav.Navigate(Stores.AppPage.Overview);
        await CaptureSpan(36, 16);

        // 4. Navigate to Analyzer (treemap 0.96 -> 1.0 zoom-in)
        nav.Navigate(Stores.AppPage.Analyzer);
        await CaptureSpan(36, 20);
        var waitSw = Stopwatch.StartNew();
        while (shellVm.CurrentPageVm is AnalyzerViewModel avm && avm.IsLoading && waitSw.ElapsedMilliseconds < 20000)
            await Task.Delay(100);

        // 5. Measure idle CPU after scan & animations settle
        await Task.Delay(1500);
        using var proc = Process.GetCurrentProcess();
        var cpuStart = proc.TotalProcessorTime;
        var wallStart = DateTime.UtcNow;
        await Task.Delay(2000);
        var cpuEnd = proc.TotalProcessorTime;
        var wallEnd = DateTime.UtcNow;
        var idleCpuPct = (cpuEnd - cpuStart).TotalMilliseconds / ((wallEnd - wallStart).TotalMilliseconds * Environment.ProcessorCount) * 100.0;
        File.WriteAllText(Path.Combine(framesDir, "metrics.txt"),
            $"TotalFrames={frameIdx}\nElapsedMs={sw.ElapsedMilliseconds}\nIdleCpuPercent={idleCpuPct:F2}\n");

        Services.GlassBackdropService.Instance.ForcePreviewInDebug = false;
        Shutdown(0);
    }
#endif
}
