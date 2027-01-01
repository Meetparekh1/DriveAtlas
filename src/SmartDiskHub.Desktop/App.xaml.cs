using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using SmartDiskHub.Application;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.ViewModels;
using SmartDiskHub.Domain;
using SmartDiskHub.Domain.Safety;
using SmartDiskHub.Infrastructure;
using SmartDiskHub.Infrastructure.SafeDelete;

namespace SmartDiskHub.Desktop;

public partial class App : System.Windows.Application
{
    private ServiceProvider? _services;
    private AppLogService? _log;
    private TrayService? _tray;
    private EventWaitHandle? _openSignal;
    private Mutex? _instanceMutex;
    private RegisteredWaitHandle? _listener;
    private string? _stateDir;
    private bool _ownsMutex;
    private bool _ownsSession;
    private bool _exitApproved;
    private bool _shutdownInProgress;
    private readonly UnhandledExceptionGuard _exceptionGuard = new();

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;

        AppDomain.CurrentDomain.UnhandledException += (_, ua) =>
        {
            if (ua.ExceptionObject is Exception ex)
                HandleException(ex, "AppDomain", showDialogIfAllowed: false, triggerCardIfAllowed: false);
        };
        DispatcherUnhandledException += (_, ua) =>
        {
            ua.Handled = true;
            HandleException(ua.Exception, "Dispatcher", showDialogIfAllowed: true, triggerCardIfAllowed: true);
        };
        TaskScheduler.UnobservedTaskException += (_, ua) =>
        {
            HandleException(ua.Exception, "TaskScheduler", showDialogIfAllowed: false, triggerCardIfAllowed: false);
            ua.SetObserved();
        };

        var dataIndex = Array.IndexOf(args, "--data-dir");
        var isolated = dataIndex >= 0 && args.Length > dataIndex + 1;
        var dbPath = isolated ? Path.Combine(args[dataIndex + 1], "catalogue.db") : CatalogueRepository.DefaultPath;
        var settingsPath = LocalAppSettings.FileForCatalogue(dbPath);
        _stateDir = Path.GetDirectoryName(Path.GetFullPath(dbPath))!;
        var hubStatePath = Path.Combine(_stateDir, "hub-state.db");
        var logDir = Path.Combine(_stateDir, "logs");

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        RotateLegacyErrorsLog(_stateDir);
        _log = new AppLogService(logDir);

        var settingsStore = SettingsStore.Load(settingsPath, onSaveError: ex =>
        {
            _log?.Error("SettingsSave", ex);
        });
        var settings = settingsStore.Current;
        if (!File.Exists(settingsPath) || !settings.HasCompletedFirstRun)
        {
            var recommended = PerformanceProfile.RecommendedForSystem().ToString();
            if (!string.Equals(settings.PerformanceMode, recommended, StringComparison.OrdinalIgnoreCase))
            {
                settings = settings with { PerformanceMode = recommended };
                settingsStore.Update(settings, saveImmediately: true);
            }
        }
        var startup = args.Contains("--startup");
        if (startup && !settings.StartWithWindows) { Shutdown(); return; }

        var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(dbPath).ToUpperInvariant())));
        _instanceMutex = new Mutex(true, @"Local\SmartDiskHub.Mutex." + id, out var mutexCreatedNew);
        _ownsMutex = mutexCreatedNew;
        _openSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\SmartDiskHub.Open." + id, out var first);
        if (!mutexCreatedNew || !first)
        {
            if (!startup) _openSignal.Set();
            Shutdown();
            return;
        }

        // 6.3 Single-instance safety: only mark _ownsSession after both mutex creation and session marker write succeed
        var hadUncleanShutdown = StartupRecoveryService.HasUncleanShutdownMarker(_stateDir);
        if (StartupRecoveryService.MarkSessionStarted(_stateDir))
            _ownsSession = true;

        var featureFlags = FeatureFlags.Load(logWarning: msg => _log.Warn("FeatureFlags", msg));
        var safetyGuard = PathSafetyGuard.LoadFromFile(logWarning: msg => _log.Warn("Safety", msg));
        SystemFileFilter.Configure(safetyGuard);
        var safeDeleteService = new WindowsSafeDeleteService(safetyGuard);

        // 6.1 Startup order: behind StartupRecoveryFirst, run integrity checks BEFORE opening repository or LocalStateStore
        StartupRecoveryReport? preOpenReport = null;
        var deferredToasts = new List<(string Title, string Detail, string Tone)>();
        Controls.StartupSplashWindow? splash = null;
        if (featureFlags.StartupRecoveryFirst)
        {
            if (!startup)
            {
                splash = new Controls.StartupSplashWindow();
                splash.SetStatus(hadUncleanShutdown ? "Checking catalogue after unclean shutdown…" : "Checking catalogue integrity…");
                splash.Show();
            }

            try
            {
                preOpenReport = await StartupRecoveryService.RunPreOpenChecksAsync(
                    dbPath,
                    hubStatePath,
                    _stateDir,
                    _log,
                    hadUncleanShutdown,
                    onToastError: (title, detail) => deferredToasts.Add((title, detail, "error")));
            }
            catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                _log.Error("StartupRecovery", ex);
                deferredToasts.Add(("Startup check failed", ex.Message, "error"));
            }
            finally
            {
                splash?.Close();
            }
        }
        var services = new ServiceCollection();
        services.AddSingleton(_log);
        services.AddSingleton(settingsStore);
        services.AddSingleton(featureFlags);
        services.AddSingleton<IPathSafetyGuard>(safetyGuard);
        services.AddSingleton<ISafeDeleteService>(safeDeleteService);
        services.AddSingleton<IMessenger>(WeakReferenceMessenger.Default);
        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<IDriveScope, DriveScopeService>();
        services.AddSingleton<ToastService>();
        services.AddSingleton<OperationProgressService>();
        services.AddSingleton<HealthMonitor>();
        services.AddSingleton(_ => new LocalStateStore(dbPath));
        services.AddSingleton<ITempFileJournal>(sp => sp.GetRequiredService<LocalStateStore>());
        services.AddSingleton(sp => new WindowsCopyService(sp.GetRequiredService<FeatureFlags>(), sp.GetRequiredService<ITempFileJournal>()));
        services.AddSingleton<ICopyService>(sp => sp.GetRequiredService<WindowsCopyService>());
        services.AddSingleton<ICatalogueRepository>(sp =>
        {
            var currentSettings = sp.GetRequiredService<SettingsStore>().Current;
            var perf = PerformanceProfile.Parse(currentSettings.PerformanceMode);
            var log = sp.GetRequiredService<AppLogService>();
            var flags = sp.GetRequiredService<FeatureFlags>();
            return new CatalogueRepository(
                dbPath,
                perf.ToSqliteBudget(),
                msg => log.Debug("SQLite", msg),
                flags,
                currentSettings.VacuumMinFreelistMb * 1024L * 1024L,
                currentSettings.VacuumMinFreelistPercent / 100.0);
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
            manageWindowsStartup: !isolated,
            featureFlags: sp.GetRequiredService<FeatureFlags>(),
            safeDelete: sp.GetRequiredService<ISafeDeleteService>(),
            settingsStore: sp.GetRequiredService<SettingsStore>()));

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
        var toastSvc = _services.GetRequiredService<ToastService>();

        foreach (var (title, detail, tone) in deferredToasts)
            toastSvc.Show(title, detail, tone);
        if (preOpenReport is not null)
            NotifyRecoveryOutcome(preOpenReport, toastSvc);

        _listener = ThreadPool.RegisterWaitForSingleObject(_openSignal, (_, _) => Dispatcher.InvokeAsync(OpenMainWindow),
            null, Timeout.Infinite, false);

#if DEBUG
        var motionDirIndex = Array.IndexOf(args, "--record-motion");
        if (motionDirIndex >= 0 && args.Length > motionDirIndex + 1)
        {
            OpenMainWindow();
            RecordMotionFramesAsync(args[motionDirIndex + 1]).SafeFireAndForget(_log, context: "RecordMotion");
            return;
        }
        var shotDirIndex = Array.IndexOf(args, "--capture-v2");
        if (shotDirIndex >= 0 && args.Length > shotDirIndex + 1)
        {
            OpenMainWindow();
            CaptureV2ScreenshotsAsync(args[shotDirIndex + 1]).SafeFireAndForget(_log, context: "CaptureV2");
            return;
        }
        var layoutDirIndex = Array.IndexOf(args, "--capture-layout");
        if (layoutDirIndex >= 0 && args.Length > layoutDirIndex + 1)
        {
            OpenMainWindow();
            CaptureLayoutMatrixAsync(args[layoutDirIndex + 1]).SafeFireAndForget(_log, context: "CaptureLayout");
            return;
        }
#endif

        // Show main window immediately before non-critical background initialization (tray, health poll, recovery)
        if (!startup) OpenMainWindow();

        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!isolated)
            {
                try { StartupRegistration.Apply(settings.StartWithWindows); }
                catch (Exception ex) { _log?.Error("StartupRegistration", ex); }
            }

            var healthMonitor = _services.GetRequiredService<HealthMonitor>();
            healthMonitor.Start(settingsStore, stateStore, _log);

            _tray = new TrayService();
            _tray.Initialize(
                () => Dispatcher.InvokeAsync(OpenMainWindow),
                () => Dispatcher.InvokeAsync(() => RequestExitAsync(fromTray: true).SafeFireAndForget(_log, context: "TrayExit")),
                settingsStore,
                stateStore,
                _log,
                healthMonitor);
            progressSvc.OperationsChanged += () => Dispatcher.InvokeAsync(() => _tray?.UpdateTooltip(progressSvc.TraySummary));

            StartupRecoveryService.RunStartupChecksAsync(
                dbPath,
                hubStatePath,
                _stateDir!,
                stateStore,
                progressSvc,
                _log,
                runDbIntegrity: !featureFlags.StartupRecoveryFirst,
                priorUncleanShutdown: hadUncleanShutdown,
                onToastError: (title, detail) => Dispatcher.InvokeAsync(() => toastSvc.Show(title, detail, "error")))
                .ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully && !featureFlags.StartupRecoveryFirst)
                        _ = Dispatcher.InvokeAsync(() => NotifyRecoveryOutcome(t.Result, toastSvc));
                }, TaskScheduler.Default)
                .SafeFireAndForget(_log, context: "StartupChecks");
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private static void NotifyRecoveryOutcome(StartupRecoveryReport rep, ToastService toasts)
    {
        if (rep.HubStateCorrupt)
        {
            toasts.Show(
                "State database recovered",
                "hub-state.db was corrupted; a backup was saved in backups/ and defaults were restored.",
                "warn");
        }
        if (rep.CatalogueRebuilt)
        {
            var drivesMsg = rep.DrivesNeedingReindex is { Count: > 0 } drives
                ? $" Re-index these drives when plugged in: {string.Join(", ", drives)}."
                : " Please re-index your drives when plugged in.";
            var method = rep.CatalogueRecoveredViaVacuum ? "VACUUM INTO" : "table-by-table copy";
            toasts.Show(
                "Catalogue recovered",
                $"catalogue.db was backed up and recovered via {method}.{drivesMsg}",
                "warn");
        }
        else if (!string.IsNullOrWhiteSpace(rep.WarningMessage))
        {
            toasts.Show("Startup recovery warning", rep.WarningMessage, "warn");
        }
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
        win.Closing += (_, ce) =>
        {
            if (_exitApproved || _shutdownInProgress) return;
            var progress = _services?.GetRequiredService<OperationProgressService>();
            var activeCount = progress?.ActiveCount ?? 0;
            var closeAction = ws.Settings.CloseWindowAction;

            if (activeCount > 0)
            {
                ce.Cancel = true;
                var choice = ws.PromptCallback?.Invoke(
                    "Tasks are running",
                    $"{activeCount} task{(activeCount == 1 ? " is" : "s are")} running. What would you like to do?",
                    "Cancel",
                    "Keep running in tray",
                    "Stop tasks and exit") ?? "Cancel";

                if (choice == "Keep running in tray")
                {
                    win.Hide();
                    TrimMemoryOnHideToTray();
                }
                else if (choice == "Stop tasks and exit")
                    RequestExitAsync(fromTray: false).SafeFireAndForget(_log, context: "CloseExit");
                return;
            }

            if (string.Equals(closeAction, "Tray", StringComparison.OrdinalIgnoreCase))
            {
                ce.Cancel = true;
                win.Hide();
                TrimMemoryOnHideToTray();
                return;
            }

            ce.Cancel = true;
            RequestExitAsync(fromTray: false).SafeFireAndForget(_log, context: "CloseExit");
        };
        win.Show();
    }

    private async Task RequestExitAsync(bool fromTray)
    {
        if (_shutdownInProgress) return;
        if (_services is null)
        {
            _exitApproved = true;
            Shutdown();
            return;
        }

        var ws = _services.GetRequiredService<AppWorkspace>();
        var progress = _services.GetRequiredService<OperationProgressService>();
        if (fromTray && progress.HasActive)
        {
            var activeCount = progress.ActiveCount;
            var choice = ws.PromptCallback?.Invoke(
                "Tasks are running",
                $"{activeCount} task{(activeCount == 1 ? " is" : "s are")} running. What would you like to do?",
                "Cancel",
                "Keep running in tray",
                "Stop tasks and exit") ?? "Cancel";

            if (choice != "Stop tasks and exit")
                return;
        }

        _shutdownInProgress = true;
        _exitApproved = true;
        try
        {
            // Cancel active operations and wait briefly for them to unwind before closing DB writer
            if (progress.HasActive)
            {
                progress.CancelAllActive();
                var waitStart = Environment.TickCount64;
                while (progress.HasActive && Environment.TickCount64 - waitStart < 6000)
                    await Task.Delay(50);
            }

            await CloseGracefullyAsync();
        }
        finally
        {
            _shutdownInProgress = false;
        }
    }

    private async Task CloseGracefullyAsync()
    {
        try
        {
            if (_services is not null)
            {
                _services.GetRequiredService<SettingsStore>().Flush();
                var repo = _services.GetRequiredService<ICatalogueRepository>();
                await repo.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
            }
        }
        catch (Exception ex) { _log?.Error("CloseCatalogue", ex); }
        finally { Shutdown(); }
    }

    private static void TrimMemoryOnHideToTray()
    {
        try
        {
            ShellPreviewService.ClearCache();
            GC.Collect(1, GCCollectionMode.Optimized, blocking: false);
        }
        catch { }
    }

    private static void RotateLegacyErrorsLog(string stateDir)
    {
        const long maxBytes = 5L * 1024 * 1024; // 5 MB cap for legacy errors.log
        try
        {
            var path = Path.Combine(stateDir, "errors.log");
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= maxBytes) return;
            var backup = path + ".bak";
            if (File.Exists(backup)) File.Delete(backup);
            File.Move(path, backup);
        }
        catch
        {
            // Never block app startup on log rotation
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsSession && !string.IsNullOrEmpty(_stateDir))
            StartupRecoveryService.MarkSessionCleanExit(_stateDir);
        _listener?.Unregister(null);
        _openSignal?.Dispose();
        if (_ownsMutex && _instanceMutex is not null)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Mutex was not owned by this thread/instance.
            }
            _ownsMutex = false;
        }
        _instanceMutex?.Dispose();
        _tray?.Dispose();
        if (_services is not null)
        {
            var sp = _services;
            _services = null;
            try
            {
                // CatalogueRepository implements IAsyncDisposable only — must use DisposeAsync(), never synchronous Dispose().
                Task.Run(async () => await sp.DisposeAsync()).Wait(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                _log?.Error("DisposeServices", ex);
            }
        }
        _log?.Dispose();
        base.OnExit(e);
    }

    private void HandleException(Exception ex, string context, bool showDialogIfAllowed, bool triggerCardIfAllowed)
    {
        var decision = _exceptionGuard.Evaluate(ex);
        if (decision.ShouldLog)
        {
            if (decision.RepeatCount > 1)
                _log?.ErrorWithRepeatCount(context, AppLogService.Redact(ex.Message), decision.RedactedDetails, decision.RepeatCount);
            else
                _log?.Error(context, ex);
        }

        if (decision.ShouldShowPageFailureCard && triggerCardIfAllowed)
        {
            Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    _services?.GetRequiredService<ShellViewModel>().ShowPageLoadFailureCard(decision.RedactedDetails);
                }
                catch { }
            });
            return;
        }

        if (showDialogIfAllowed && decision.ShouldShowDialog)
            ShowCrashDialog(ex, decision.RedactedDetails);
    }

    private bool _showingCrashDialog;

    private void ShowCrashDialog(Exception ex, string redactedDetails)
    {
        if (_showingCrashDialog) return;
        _showingCrashDialog = true;
        try
        {
            var result = MessageBox.Show(
                $"Something went wrong, but your data is safe.\n\n{ex.Message}\n\n" +
                "Click Yes to copy redacted error details, No to open the log folder, or Cancel to continue.",
                "Smart Disk HUB — Something went wrong",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning);

            if (result == MessageBoxResult.Yes)
            {
                try { Clipboard.SetText(redactedDetails); } catch { }
            }
            else if (result == MessageBoxResult.No && _log is not null)
            {
                try
                {
                    var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                    Process.Start(new ProcessStartInfo(explorer, $"\"{_log.LogDirectory}\"") { UseShellExecute = false });
                }
                catch { }
            }
        }
        finally
        {
            _showingCrashDialog = false;
        }
    }

    internal void LogError(Exception error, string context = "Unexpected error") =>
        _log?.Error(context, error);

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
