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
    private readonly StorageCleanerService _cleaner;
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
        _cleaner = new StorageCleanerService(ws.SafeDelete, ws.FeatureFlags);
        SetTabCommand = new RelayCommand<string>(t => { if (!string.IsNullOrWhiteSpace(t)) SelectedTab = t; });
        PickTargetCommand = new RelayCommand(() =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose folder or drive to clean" };
            if (dlg.ShowDialog() == true)
            {
                _targetFolder = dlg.FolderName;
                TargetDisplay = dlg.FolderName;
                ScanAllAsync().SafeFireAndForget(context: "CleanerScan");
            }
        });
        RescanCommand = new AsyncRelayCommand(ScanAllAsync);
        CleanSelectedCommand = new AsyncRelayCommand(CleanSelectedAsync);
        RestoreDeletedCommand = new AsyncRelayCommand<DeletedHistoryRow>(RestoreItemAsync);
        ToggleShowAllCommand = new RelayCommand(() => { _showAllDeleted = !_showAllDeleted; LoadDeletedAsync().SafeFireAndForget(context: "LoadDeleted"); });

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
        LoadDeletedAsync().SafeFireAndForget(context: "LoadDeleted");
    }

    private void SeedCategories()
    {
        Categories.Clear();
        Categories.Add(new() { Name = "Temp & junk files", Description = ".tmp, .temp, .chk, .gid, Thumbs.db", Badge = "Safe", BadgeTone = "ok", IsChecked = true, OnChanged = UpdateSummary });
        Categories.Add(new() { Name = "Backup & old files (review)", Description = ".bak, .old", Badge = "Review", BadgeTone = "warn", IsChecked = false, OnChanged = UpdateSummary });
        Categories.Add(new() { Name = "Empty folders", Description = "0 empty folders", Badge = "Review", BadgeTone = "warn", IsChecked = false, OnChanged = UpdateSummary });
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
        LoadDeletedAsync().SafeFireAndForget(context: "LoadDeleted");
    }

    public override void OnEvictedFromCache()
    {
        _ws.Messenger.UnregisterAll(this);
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
            var minAge = TimeSpan.FromHours(Math.Max(0, _ws.Settings.CleanerMinimumAgeHours));
            var root = _targetFolder;
            var perf = PerformanceProfile.Parse(_ws.Settings.PerformanceMode).Mode;
            var maxParallel = perf switch
            {
                PerformanceMode.Low => 2,
                PerformanceMode.High => 4,
                _ => 3
            };
            using var gate = new SemaphoreSlim(maxParallel, maxParallel);

            void RefreshCategory(CleanerCategoryVm cat)
            {
                cat.TotalBytes = cat.Items.Sum(i => i.Size);
                cat.SizeText = SizeFormatter.Format(cat.TotalBytes);
            }

            async Task RunCategoryAsync(Func<Task> work)
            {
                await gate.WaitAsync(ct);
                try { await work(); }
                finally { gate.Release(); }
            }

            var tasks = new List<Task>(3);

            if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
            {
                tasks.Add(RunCategoryAsync(async () =>
                {
                    var baseItems = await _cleaner.ScanAsync(root, new CleanerScanOptions(true, false, true, true, minAge), null, ct);
                    foreach (var item in baseItems)
                    {
                        if (item.IsFolder) Categories[2].Items.Add(item);
                        else if (string.Equals(item.Category, StorageCleanerService.CategoryBackupAndOld, StringComparison.Ordinal)) Categories[1].Items.Add(item);
                        else Categories[0].Items.Add(item);
                    }
                    Categories[2].Description = $"{Categories[2].Items.Count:N0} empty folders";
                    RefreshCategory(Categories[0]);
                    RefreshCategory(Categories[1]);
                    RefreshCategory(Categories[2]);
                    UpdateSummary();
                }));
            }

            tasks.Add(RunCategoryAsync(async () =>
            {
                var winTemp = await BrowserCacheScanner.ScanWindowsTempAsync(ct, minAge);
                Categories[3].Items.AddRange(winTemp);
                RefreshCategory(Categories[3]);
                UpdateSummary();
            }));

            tasks.Add(RunCategoryAsync(async () =>
            {
                var browser = await BrowserCacheScanner.ScanBrowserCachesAsync(ct, minAge);
                Categories[4].Items.AddRange(browser);
                RefreshCategory(Categories[4]);
                UpdateSummary();
            }));

            await Task.WhenAll(tasks);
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
            Res("WarnBrush", Brushes.Goldenrod),
            Res("AccentBrush", Brushes.LimeGreen),
            Res("UserDataBrush", Brushes.SandyBrown),
            Res("UncategorizedBrush", Brushes.Gray)
        };

        ReadySegments.Clear();
        var denom = Math.Max(1L, bytes);
        for (int i = 0; i < Categories.Count; i++)
        {
            if (Categories[i].IsChecked && Categories[i].TotalBytes > 0)
                ReadySegments.Add(new(Categories[i].Name, Categories[i].TotalBytes / (double)denom, brushes[i % brushes.Length]));
        }
    }

    private async Task CleanSelectedAsync()
    {
        var candidates = Categories.Where(c => c.IsChecked).SelectMany(c => c.Items).ToList();
        if (candidates.Count == 0) { _ws.Toasts.Show("Nothing selected", "Run a scan or check a category first.", "warn"); return; }

        var previewItems = candidates.Select(i =>
        {
            string reason = "Available";
            var hasBin = _ws.SafeDelete is not null
                ? _ws.SafeDelete.IsRecycleBinAvailable(i.FullPath, out reason)
                : RecycleBinService.SupportsRecycleBin(i.FullPath);
            return new DeletePreviewItem(i.Name, i.FullPath, i.Size, i.IsFolder, i.Category, hasBin, reason, InitialSelected: true);
        }).ToList();

        var anyNoBin = previewItems.Any(p => !p.RecycleBinAvailable);
        var previewRequest = new DeletePreviewRequest(
            "Preview files to clean",
            "Uncheck any items you want to keep before deleting. Recoverable items are moved to the Recycle Bin first.",
            previewItems,
            AllowItemSelection: true,
            RequiresPermanentConfirmation: anyNoBin,
            RecycleBinWarning: anyNoBin ? "One or more selected items are on a volume without a Recycle Bin and would be permanently deleted." : null);

        var previewResult = _ws.DeletePreviewCallback?.Invoke(previewRequest) ?? DeletePreviewResult.Cancelled;
        if (!previewResult.Confirmed || previewResult.SelectedPaths.Count == 0) return;

        var approvedPaths = previewResult.SelectedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var toDelete = candidates.Where(i => approvedPaths.Contains(i.FullPath)).ToList();
        if (toDelete.Count == 0) return;

        IsLoading = true;
        var permanentUsed = previewResult.PermanentConfirmed;
        using var delCts = CancellationTokenSource.CreateLinkedTokenSource(_ws.Catalogue.LifetimeToken);
        _ws.Progress.Report(new OperationProgress("cleaner-del", AppPage.Cleaner, $"Cleaning {toDelete.Count:N0} items…", CancelAction: () => delCts.Cancel()), force: true);
        var succeededPaths = new List<string>();
        var cancelled = false;
        CleanerDeleteResult? res = null;
        try
        {
            res = await _cleaner.DeleteAsync(toDelete, permanent: permanentUsed, delCts.Token);
            succeededPaths.AddRange(res.SucceededPaths ?? []);

            if (!delCts.IsCancellationRequested && res.RequiresPermanentConfirmation && !permanentUsed)
            {
                var remainingSet = succeededPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var remaining = toDelete.Where(i => !remainingSet.Contains(i.FullPath)).ToList();
                var permPreview = _ws.DeletePreviewCallback?.Invoke(new DeletePreviewRequest(
                    "Recycle Bin unavailable — Confirm permanent deletion",
                    "One or more remaining items are on a volume without a Recycle Bin. Permanently delete them? This cannot be undone.",
                    remaining.Select(i => new DeletePreviewItem(i.Name, i.FullPath, i.Size, i.IsFolder, i.Category, false, "Recycle Bin unavailable", true)).ToList(),
                    AllowItemSelection: true,
                    RequiresPermanentConfirmation: true)) ?? DeletePreviewResult.Cancelled;

                if (permPreview.Confirmed && permPreview.PermanentConfirmed && permPreview.SelectedPaths.Count > 0)
                {
                    permanentUsed = true;
                    var permSet = permPreview.SelectedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var permRes = await _cleaner.DeleteAsync(remaining.Where(i => permSet.Contains(i.FullPath)).ToList(), permanent: true, delCts.Token);
                    succeededPaths.AddRange(permRes.SucceededPaths ?? []);
                    res = new CleanerDeleteResult(
                        succeededPaths.Count,
                        res.Failed + permRes.Failed,
                        res.ReclaimedBytes + permRes.ReclaimedBytes,
                        permRes.Error ?? res.Error,
                        succeededPaths,
                        (res.FailedItems ?? []).Concat(permRes.FailedItems ?? []).ToList(),
                        (res.BlockedItems ?? []).Concat(permRes.BlockedItems ?? []).ToList(),
                        permRes.RequiresPermanentConfirmation);
                }
            }
        }
        catch (OperationCanceledException) when (delCts.IsCancellationRequested)
        {
            cancelled = true;
        }
        try
        {
            var sizeByPath = toDelete
                .GroupBy(i => i.FullPath, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Size, StringComparer.OrdinalIgnoreCase);
            if (_ws.FeatureFlags.BatchedDeleteLog)
            {
                var logEntries = succeededPaths
                    .Select(path => new DeletionLogEntry(path, sizeByPath.GetValueOrDefault(path), "Cleaner"));
                await _ws.StateStore.LogDeletedBatchAsync(logEntries);
            }
            else
            {
                foreach (var path in succeededPaths.Take(200))
                    await _ws.StateStore.LogDeletedAsync(path, sizeByPath.GetValueOrDefault(path), "Cleaner");
            }

            if (succeededPaths.Count > 0)
            {
                var succeededSet = succeededPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var category in Categories)
                {
                    category.Items.RemoveAll(item => succeededSet.Contains(item.FullPath));
                    category.TotalBytes = category.Items.Sum(i => i.Size);
                    category.SizeText = SizeFormatter.Format(category.TotalBytes);
                }
                Categories[2].Description = $"{Categories[2].Items.Count:N0} empty folders";
                UpdateSummary();
            }

            var blockedCount = res?.BlockedItems?.Count ?? 0;
            var failedCount = res?.Failed ?? 0;
            var reclaimedBytes = res?.ReclaimedBytes ?? succeededPaths.Sum(p => sizeByPath.GetValueOrDefault(p));
            var verb = permanentUsed ? "Deleted" : "Moved";
            var summary = $"{verb} {succeededPaths.Count:N0} of {toDelete.Count:N0} items ({SizeFormatter.Format(reclaimedBytes)})" +
                (cancelled ? " · cancelled" : "") +
                (blockedCount > 0 ? $" · {blockedCount:N0} blocked by safety rules" : "") +
                (failedCount > 0 ? $" · {failedCount:N0} failed" : "");
            if (succeededPaths.Count > 0)
                await _ws.RecordActivityAsync("cleaner", cancelled ? "Cleaner cancelled (partial)" : "Cleaner ran", summary);
            _ws.Toasts.Show(
                cancelled ? "Cleaning cancelled" : (succeededPaths.Count > 0 ? "Cleaned" : "Nothing deleted"),
                summary,
                (cancelled || failedCount > 0 || blockedCount > 0 || (res?.RequiresPermanentConfirmation ?? false)) ? "warn" : "ok");
            await LoadDeletedAsync();
        }
        finally
        {
            _ws.Progress.Complete("cleaner-del");
            IsLoading = false;
        }
    }

    private void TriggerReloadDeleted() => LoadDeletedAsync().SafeFireAndForget(context: "ReloadDeleted");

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
