namespace SmartDiskHub.Desktop.Stores;

public enum AppPage
{
    Overview,
    Drives,
    Search,
    Duplicates,
    Compare,
    Analyzer,
    Transfers,
    Sync,
    Health,
    Cleaner,
    Settings,
    Lock,
    ThemeLab
}

public sealed record NavigationChangedMessage(AppPage Page, string? Parameter = null);
public sealed record DriveScopeChangedMessage(Guid? DriveId, string? MountPoint, string Label);
public sealed record DrivesUpdatedMessage;
public sealed record ToastMessage(string Title, string Detail, string Tone = "info");
public sealed record OpenCommandPaletteMessage;
public sealed record ToggleSidebarMessage;
public sealed record LockRequestedMessage;
public sealed record SettingsChangedMessage(LocalAppSettings Settings);
public sealed record DeletedItemsChangedMessage;
public sealed record DuplicatesUpdatedMessage;
public sealed record TransfersUpdatedMessage;
public sealed record CleanerTotalsUpdatedMessage;
public sealed record ActivityLoggedMessage;
public sealed record HealthUpdatedMessage;
public sealed record SearchJumpMessage(string Query);
public sealed record AnalyzerJumpMessage(Guid? DriveId, string? FolderPath);
public sealed record DuplicatesJumpMessage(string? FolderPath);
public sealed record CleanerJumpMessage(string? FolderPath);
public sealed record SettingsTabMessage(string Section);
