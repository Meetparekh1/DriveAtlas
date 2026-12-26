using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Desktop.Controls;
using SmartDiskHub.Desktop.Converters;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;
using SmartDiskHub.Infrastructure;

namespace SmartDiskHub.Desktop.ViewModels;

public sealed partial class CleanerCategoryVm : ObservableObject
{
    public string Name { get; init; } = "";
    public string Description { get; set; } = "";
    public string Badge { get; init; } = "Safe";
    public string BadgeTone { get; init; } = "ok";
    public List<CleanerCandidate> Items { get; } = [];
    [ObservableProperty] private bool _isChecked = true;
    [ObservableProperty] private long _totalBytes;
    [ObservableProperty] private string _sizeText = "0 B";
    public Action? OnChanged { get; set; }
    partial void OnIsCheckedChanged(bool value) => OnChanged?.Invoke();
}

public sealed partial class DeletedHistoryRow : ObservableObject
{
    public DeletedLogEntry Entry { get; init; } = null!;
    public string Name => Entry.Name;
    public string Folder => Entry.Folder;
    public string SizeText => SizeFormatter.Format(Entry.Size);
    public string DeletedText { get; init; } = "";
    [ObservableProperty] private bool _canRestore;
    public string StatusLabel => CanRestore ? "Restore" : "Bin emptied";
}

public sealed partial class CleanerViewModel : PageViewModelBase
{
    private readonly AppWorkspace _ws;
    private readonly StorageCleanerService _cleaner = new();
    private CancellationTokenSource? _cts;
    private string _targetFolder = "";
    private bool _showAllDeleted;

    public override AppPage Page => AppPage.Cleaner;
    public override string PageTitle => "Cleaner";
    public override bool RequiresSingleDrive => true;

    [ObservableProperty] private string _selectedTab = "Scan";
    [ObservableProperty] private string _targetDisplay = "C:\\ (whole drive)";
    [ObservableProperty] private string _kpiReadyValue = "0";
    [ObservableProperty] private string _kpiReadyUnit = "B";
    [ObservableProperty] private string _kpiFreedYearValue = "0";
    [ObservableProperty] private string _kpiFreedYearUnit = "B";
    [ObservableProperty] private string _readySubText = "0 files · 0 empty folders";
    [ObservableProperty] private string _cleanButtonText = "Clean 0 B";
    [ObservableProperty] private int _deletedCount;
    [ObservableProperty] private string _deletedHeaderText = "Showing 0 of 0";
    [ObservableProperty] private string _toggleAllText = "Show all";
    [ObservableProperty] private bool _hasAnyDeleted;
    [ObservableProperty] private bool _isScanning;

    public ObservableCollection<CleanerCategoryVm> Categories { get; } = [];
    public ObservableCollection<SegmentedBarItem> ReadySegments { get; } = [];
    public ObservableCollection<DeletedHistoryRow> RecentlyDeleted { get; } = [];

    public IRelayCommand<string> SetTabCommand { get; }
    public IRelayCommand PickTargetCommand { get; }
    public IAsyncRelayCommand RescanCommand { get; }
    public IAsyncRelayCommand CleanSelectedCommand { get; }
    public IAsyncRelayCommand<DeletedHistoryRow> RestoreDeletedCommand { get; }
    public IRelayCommand ToggleShowAllCommand { get; }

    public CleanerViewModel(AppWorkspace ws)
    {
        _ws = ws;
        SetTabCommand = new RelayCommand<string>(t => { if (!string.IsNullOrWhiteSpace(t)) SelectedTab = t; });
        PickTargetCommand = new RelayCommand(() =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose folder or drive to clean" };
            if (dlg.ShowDialog() == true)
            {
                _targetFolder = dlg.FolderName;
                TargetDisplay = dlg.FolderName;
                _ = ScanAllAsync();
            }
        });
        RescanCommand = new AsyncRelayCommand(ScanAllAsync);
        CleanSelectedCommand = new AsyncRelayCommand(CleanSelectedAsync);
        RestoreDeletedCommand = new AsyncRelayCommand<DeletedHistoryRow>(RestoreItemAsync);
        ToggleShowAllCommand = new RelayCommand(() => { _showAllDeleted = !_showAllDeleted; _ = LoadDeletedAsync(); });

        TopBarActions.Add(new("Rescan", "IconRefresh", RescanCommand, IsPrimary: true));

        _ws.Messenger.Register<CleanerViewModel, DeletedItemsChangedMessage>(this, (r, _) => r.TriggerReloadDeleted());
        _ws.Messenger.Register<CleanerViewModel, DriveScopeChangedMessage>(this, (r, msg) =>
        {
            if (!string.IsNullOrWhiteSpace(msg.MountPoint))
            {
                r._targetFolder = msg.MountPoint;
                r.TargetDisplay = $"{msg.MountPoint} (whole drive)";
            }
        });

        SeedCategories();
        _ = LoadDeletedAsync();
    }

    private void SeedCategories()
    {
        Categories.Clear();
        Categories.Add(new() { Name = "Temp & junk files", Description = ".tmp, .bak, Thumbs.db", Badge = "Safe", BadgeTone = "ok", IsChecked = true, OnChanged = UpdateSummary });
        Categories.Add(new() { Name = "Empty folders", Description = "0 empty folders", Badge = "Safe", BadgeTone = "ok", IsChecked = true, OnChanged = UpdateSummary });
        Categories.Add(new() { Name = "Windows temp", Description = @"%TEMP%, Windows\Temp", Badge = "Safe", BadgeTone = "ok", IsChecked = true, OnChanged = UpdateSummary });
        Categories.Add(new() { Name = "Browser caches", Description = "Edge, Chrome, Brave", Badge = "Review", BadgeTone = "warn", IsChecked = false, OnChanged = UpdateSummary });
    }

    public override void OnNavigatedTo(string? parameter = null)
    {
        if (!string.IsNullOrWhiteSpace(parameter))
        {
            _targetFolder = parameter;
            TargetDisplay = parameter;
        }
        else if (!string.IsNullOrWhiteSpace(_ws.PendingCleanerTargetFolder))
        {
            _targetFolder = _ws.PendingCleanerTargetFolder;
            _ws.PendingCleanerTargetFolder = null;
            TargetDisplay = _targetFolder;
        }
        else if (string.IsNullOrWhiteSpace(_targetFolder))
        {
            _ws.DriveScope.EnsureSingleDriveSelected();
            var m = _ws.DriveScope.Current.MountPoint ?? @"C:\";
            _targetFolder = m;
            TargetDisplay = $"{m} (whole drive)";
        }
        else TargetDisplay = _targetFolder;
        _ = LoadDeletedAsync();
    }

    public override void OnEvictedFromCache()
    {
        _cts?.Cancel();
        foreach (var c in Categories) c.Items.Clear();
        RecentlyDeleted.Clear();
        base.OnEvictedFromCache();
    }

    private async Task ScanAllAsync()
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        IsLoading = IsScanning = true;
        ErrorMessage = null;
        foreach (var c in Categories) { c.Items.Clear(); c.TotalBytes = 0; c.SizeText = "0 B"; }

        try
        {
            _ws.Progress.Report(new OperationProgress("cleaner", AppPage.Cleaner, "Scanning temp & cache files…", CancelAction: () => _cts?.Cancel()), force: true);
            var root = _targetFolder;
            if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
            {
                // Run existing StorageCleanerService (bounded to target folder)
                var baseItems = await _cleaner.ScanAsync(root, new(true, false, true), null, ct);
                foreach (var item in baseItems)
                {
                    if (item.IsFolder) Categories[1].Items.Add(item);
                    else Categories[0].Items.Add(item);
                }
            }

            var winTemp = await BrowserCacheScanner.ScanWindowsTempAsync(ct);
            Categories[2].Items.AddRange(winTemp);

            var browser = await BrowserCacheScanner.ScanBrowserCachesAsync(ct);
            Categories[3].Items.AddRange(browser);

            Categories[1].Description = $"{Categories[1].Items.Count:N0} empty folders";
            foreach (var c in Categories)
            {
                c.TotalBytes = c.Items.Sum(i => i.Size);
                c.SizeText = SizeFormatter.Format(c.TotalBytes);
            }
            UpdateSummary();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ErrorMessage = ex.Message; _ws.Progress.ReportError("cleaner", AppPage.Cleaner, "Cleaner scan error", ex.Message, ex.ToString()); }
        finally { _ws.Progress.Complete("cleaner"); IsLoading = IsScanning = false; }
    }

    private void UpdateSummary()
    {
        var selected = Categories.Where(c => c.IsChecked).ToList();
        var bytes = selected.Sum(c => c.TotalBytes);
        var files = selected.Sum(c => c.Items.Count(i => !i.IsFolder));
        var folders = selected.Sum(c => c.Items.Count(i => i.IsFolder));

        (KpiReadyValue, KpiReadyUnit) = SizeFormatter.Split(bytes);
        ReadySubText = $"{files:N0} files · {folders:N0} empty folders";
        CleanButtonText = $"Clean {SizeFormatter.Format(bytes)}";
        _ws.UpdateCleanerTotals(bytes);

        var app = System.Windows.Application.Current;
        Brush Res(string k, Brush fb) => app?.TryFindResource(k) as Brush ?? fb;
        var brushes = new[]
        {
            Res("SystemAppsBrush", Brushes.CornflowerBlue),
            Res("AccentBrush", Brushes.LimeGreen),
            Res("UserDataBrush", Brushes.SandyBrown),
            Res("UncategorizedBrush", Brushes.Gray)
        };

        ReadySegments.Clear();
        var denom = Math.Max(1L, bytes);
        for (int i = 0; i < Categories.Count; i++)
        {
            if (Categories[i].IsChecked && Categories[i].TotalBytes > 0)
                ReadySegments.Add(new(Categories[i].Name, Categories[i].TotalBytes / (double)denom, brushes[i]));
        }
    }

    private async Task CleanSelectedAsync()
    {
        var toDelete = Categories.Where(c => c.IsChecked).SelectMany(c => c.Items).ToList();
        if (toDelete.Count == 0) { _ws.Toasts.Show("Nothing selected", "Run a scan or check a category first.", "warn"); return; }
        var total = toDelete.Sum(i => i.Size);
        var confirm = _ws.PromptCallback?.Invoke(
            "Move selected items to Recycle Bin?",
            $"Clean {toDelete.Count:N0} items ({SizeFormatter.Format(total)})?\nFiles go to the Recycle Bin first so you can restore them.",
            "Cancel", "Clean now", null) ?? "Cancel";
        if (confirm != "Clean now") return;

        IsLoading = true;
        _ws.Progress.Report(new OperationProgress("cleaner-del", AppPage.Cleaner, $"Moving {toDelete.Count:N0} items to Recycle Bin…"), force: true);
        try
        {
            var res = await _cleaner.DeleteAsync(toDelete, permanent: false, CancellationToken.None);
            foreach (var item in toDelete.Take(200))
                await _ws.StateStore.LogDeletedAsync(item.FullPath, item.Size, "Cleaner");
            await _ws.RecordActivityAsync("cleaner", "Cleaner ran", $"Freed {SizeFormatter.Format(res.ReclaimedBytes)} · {res.Deleted:N0} items");
            _ws.Toasts.Show("Cleaned", $"Moved {res.Deleted:N0} items ({SizeFormatter.Format(res.ReclaimedBytes)}) to Recycle Bin.", res.Failed > 0 ? "warn" : "ok");
            await ScanAllAsync();
            await LoadDeletedAsync();
        }
        finally
        {
            _ws.Progress.Complete("cleaner-del");
            IsLoading = false;
        }
    }

    private void TriggerReloadDeleted() => _ = LoadDeletedAsync();

    private async Task LoadDeletedAsync()
    {
        var all = await _ws.StateStore.LoadDeletedAsync(200);
        var binPaths = await RecycleBinService.GetRecycleBinOriginalPathsAsync();
        var freedYear = await _ws.StateStore.LoadTotalFreedThisYearAsync();
        (KpiFreedYearValue, KpiFreedYearUnit) = SizeFormatter.Split(freedYear);

        DeletedCount = all.Count;
        HasAnyDeleted = all.Count > 0;
        var limit = _showAllDeleted ? all.Count : Math.Min(5, all.Count);
        DeletedHeaderText = $"Showing {limit} of {all.Count}";
        ToggleAllText = _showAllDeleted ? "Show less" : "Show all";

        RecentlyDeleted.Clear();
        foreach (var e in all.Take(limit))
        {
            var age = DateTimeOffset.UtcNow - e.DeletedAt;
            var rel = age.TotalMinutes < 1 ? "just now"
                : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} min ago"
                : age.TotalDays < 1 ? $"{(int)age.TotalHours} h ago"
                : e.DeletedAt.ToLocalTime().ToString("MMM d");
            RecentlyDeleted.Add(new()
            {
                Entry = e,
                DeletedText = rel,
                CanRestore = binPaths.Contains(e.FullPath)
            });
        }
    }

    private async Task RestoreItemAsync(DeletedHistoryRow? row)
    {
        if (row is null) return;
        var result = await RecycleBinService.RestoreAsync(row.Entry.FullPath, row.Entry.DeletedAt);

        if (result.Status == RecycleBinRestoreStatus.NotInBin)
        {
            await _ws.StateStore.MarkDeletedNotInBinAsync(row.Entry.Id);
            _ws.Toasts.Show("Not in Recycle Bin", result.Message, "warn");
            await LoadDeletedAsync();
            return;
        }

        if (result.Status == RecycleBinRestoreStatus.TargetExists)
        {
            var choice = _ws.PromptCallback?.Invoke(
                "File already exists",
                $"A file already exists at:\n{row.Entry.FullPath}\n\nRestore alongside with a new name?",
                "Cancel", "Restore alongside", null) ?? "Cancel";
            if (choice != "Restore alongside") return;
            result = await RecycleBinService.RestoreAsync(row.Entry.FullPath, row.Entry.DeletedAt, restoreAlongsideIfExists: true);
        }
        else if (result.Status == RecycleBinRestoreStatus.Ambiguous && result.AmbiguousCandidates is { Count: > 1 } candidates)
        {
            var first = candidates[0];
            var second = candidates[1];
            var choice = _ws.PromptCallback?.Invoke(
                "Multiple Recycle Bin matches",
                $"Multiple items named {row.Entry.Name} matched in Recycle Bin.\n" +
                $"1: Deleted {first.DateDeletedUtc.ToLocalTime():g}\n" +
                $"2: Deleted {second.DateDeletedUtc.ToLocalTime():g}",
                "Cancel", "Restore #1", "Restore #2") ?? "Cancel";
            if (choice == "Restore #1")
                result = await RecycleBinService.RestoreAsync(row.Entry.FullPath, row.Entry.DeletedAt, chosenMatchIndex: 0);
            else if (choice == "Restore #2")
                result = await RecycleBinService.RestoreAsync(row.Entry.FullPath, row.Entry.DeletedAt, chosenMatchIndex: 1);
            else return;
        }

        var ok = result.Status == RecycleBinRestoreStatus.Restored;
        _ws.Toasts.Show(ok ? "Restored" : "Could not restore", result.Message, ok ? "ok" : "warn");
        if (ok)
        {
            await _ws.StateStore.DeleteLogEntryAsync(row.Entry.Id);
            await LoadDeletedAsync();
        }
    }
}
