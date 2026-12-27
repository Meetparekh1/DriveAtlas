using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Application;
using SmartDiskHub.Desktop.Stores;
using SmartDiskHub.Domain;

namespace SmartDiskHub.Desktop.Services;

/// <summary>
/// Singleton runtime workspace holding focused domain coordinators (DriveCatalogueService,
/// DuplicateScanCoordinator, TransferCoordinator), local UI state store, settings persistence,
/// and drive scope synchronization.
/// </summary>
public sealed class AppWorkspace : IDisposable
{
    public DriveCatalogueService Catalogue { get; }
    public DuplicateScanCoordinator Duplicates { get; }
    public TransferCoordinator Transfers { get; }
    public OperationProgressService Progress { get; }
    public LocalStateStore StateStore { get; }
    public IDriveScope DriveScope { get; }
    public INavigationService Navigation { get; }
    public IMessenger Messenger { get; }
    public ToastService Toasts { get; }
    public string SettingsPath { get; }
    public string DatabasePath { get; }
    public bool ManageWindowsStartup { get; }
    public FeatureFlags FeatureFlags { get; }
    public ISafeDeleteService? SafeDelete { get; }

    public SettingsStore SettingsStore { get; }
    public LocalAppSettings Settings => SettingsStore.Current;

    public long LastCleanerReclaimableBytes { get; private set; }
    public string? PendingCleanerTargetFolder { get; set; }

    // Host UI callbacks injected by MainWindow for modal dialogs (folder pickers, confirmations, drive manage/associate)
    public Func<string, string, string, string, string?, string>? PromptCallback { get; set; }
    public Func<SmartDiskHub.Desktop.Controls.DeletePreviewRequest, SmartDiskHub.Desktop.Controls.DeletePreviewResult>? DeletePreviewCallback { get; set; }
    public Action<DriveRowViewModel>? ManageDriveCallback { get; set; }
    public Action<DriveRowViewModel>? AssociateDriveCallback { get; set; }
    public Action<DriveRowViewModel>? IndexDriveCallback { get; set; }
    public Action? OpenNotificationsCallback { get; set; }
    public Func<string, string?>? SaveFileCallback { get; set; }
    public Func<DetectedCloudClient, Task<bool>>? ConnectCloudCallback { get; set; }

    public AppWorkspace(
        DriveCatalogueService catalogue,
        DuplicateScanCoordinator duplicates,
        TransferCoordinator transfers,
        OperationProgressService progress,
        LocalStateStore stateStore,
        IDriveScope driveScope,
        INavigationService navigation,
        IMessenger messenger,
        ToastService toasts,
        LocalAppSettings settings,
        string settingsPath,
        string databasePath,
        bool manageWindowsStartup,
        FeatureFlags? featureFlags = null,
        ISafeDeleteService? safeDelete = null,
        SettingsStore? settingsStore = null)
    {
        Catalogue = catalogue;
        Duplicates = duplicates;
        Transfers = transfers;
        Progress = progress;
        StateStore = stateStore;
        DriveScope = driveScope;
        Navigation = navigation;
        Messenger = messenger;
        Toasts = toasts;
        SettingsStore = settingsStore ?? new SettingsStore(settingsPath, settings);
        SettingsPath = settingsPath;
        DatabasePath = databasePath;
        ManageWindowsStartup = manageWindowsStartup;
        FeatureFlags = featureFlags ?? FeatureFlags.Default;
        SafeDelete = safeDelete;
        Catalogue.Policy = SettingsStore.Current;
        Progress.ConfigureModeProvider(() => string.Equals(Settings.PerformanceMode, "Low", StringComparison.OrdinalIgnoreCase));

        Catalogue.Rows.CollectionChanged += (_, _) => SyncDriveScopeOptions();
        Catalogue.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DriveCatalogueService.Status) or nameof(DriveCatalogueService.HasDrives))
                Messenger.Send(new DrivesUpdatedMessage());
            else if (e.PropertyName is nameof(DriveCatalogueService.HealthStatus))
                Messenger.Send(new HealthUpdatedMessage());
        };
    }

    public void UpdateCleanerTotals(long reclaimableBytes)
    {
        LastCleanerReclaimableBytes = reclaimableBytes;
        Messenger.Send(new CleanerTotalsUpdatedMessage());
    }

    public void SyncDriveScopeOptions()
    {
        var opts = new List<DriveScopeOption>();
        foreach (var row in Catalogue.Rows)
        {
            var vol = row.Source.Disk.Volumes.FirstOrDefault();
            var mount = vol?.MountPoint;
            var label = !string.IsNullOrWhiteSpace(mount)
                ? $"Drive {mount.TrimEnd('\\')}"
                : row.Title;
            var volKey = vol is not null ? SmartDiskHub.Domain.CatalogueVolumeIdentity.From(vol) : null;
            opts.Add(new(row.Source.Saved?.Id, volKey, mount, label, row.Online));
        }
        DriveScope.SetOptions(opts);
        Messenger.Send(new DrivesUpdatedMessage());
    }

    public bool SaveSettings(LocalAppSettings next, System.Windows.Window? window = null)
    {
        try
        {
            var previous = Settings;
            var changeStartup = ManageWindowsStartup && next.StartWithWindows != previous.StartWithWindows;
            if (changeStartup) StartupRegistration.Apply(next.StartWithWindows);
            SettingsStore.Update(next);
            Catalogue.Policy = next;
            var perf = PerformanceProfile.Parse(next.PerformanceMode);
            Catalogue.SetSqliteBudget(perf.ToSqliteBudget());
            ShellPreviewService.ConfigureLimits(perf.PreviewCacheItems, perf.PreviewCacheMb, perf.ThumbnailsEnabled);
            ThemeService.Apply(next.ThemeMode, next.AccentTheme, next.StyleMode, window, allowGlassBlur: perf.AllowGlassBlur, animationsMode: next.AnimationsMode, performanceMode: next.PerformanceMode, appearance: next);
            Messenger.Send(new SettingsChangedMessage(next));
            return true;
        }
        catch (Exception ex)
        {
            Toasts.Show("Settings could not be saved", ex.Message, "error");
            return false;
        }
    }

    public async Task RecordActivityAsync(string kind, string title, string detail)
    {
        try
        {
            await StateStore.LogActivityAsync(kind, title, detail);
            Messenger.Send(new ActivityLoggedMessage());
        }
        catch { }
    }

    public void Dispose()
    {
        Catalogue.Dispose();
        SettingsStore.Dispose();
        StateStore.Dispose();
    }
}
