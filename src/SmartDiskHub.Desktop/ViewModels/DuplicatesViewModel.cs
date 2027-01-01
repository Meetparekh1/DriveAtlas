using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Desktop.Converters;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;

namespace SmartDiskHub.Desktop.ViewModels;

public sealed partial class DuplicatesViewModel : PageViewModelBase
{
    private readonly AppWorkspace _ws;
    private long _runningWastedBytes;
    private long _runningDupFiles;
    private int _runningSets;
    private bool _handlingRangeBatch;

    public override AppPage Page => AppPage.Duplicates;
    public override string PageTitle => "Duplicates";

    public DuplicateScanCoordinator Duplicates => _ws.Duplicates;

    [ObservableProperty] private string _selectedTab = "All sets";
    [ObservableProperty] private string _wastedValue = "0";
    [ObservableProperty] private string _wastedUnit = "B";
    [ObservableProperty] private string _dupFilesCount = "0";
    [ObservableProperty] private string _setsCount = "0";
    [ObservableProperty] private string _selectedReclaimValue = "0";
    [ObservableProperty] private string _selectedReclaimUnit = "B";
    [ObservableProperty] private string _selectedReclaimSub = "Select sets to clean";

    [ObservableProperty] private bool _ruleKeepNewest = true;
    [ObservableProperty] private bool _ruleSkipSystem = true;
    [ObservableProperty] private bool _ruleOnlyOver100Mb;
    [ObservableProperty] private bool _canDeleteSelectedGroup;
    [ObservableProperty] private bool _needsVerification;
    [ObservableProperty] private bool _needsIndexing;
    [ObservableProperty] private string _estimatedScanTime = "Estimated: ~10–30 sec depending on drive size";

    public RangeObservableCollection<DuplicateGroupViewModel> FilteredGroups { get; } = [];

    public IRelayCommand<string> SetTabCommand { get; }
    public IRelayCommand<string> SetModeCommand { get; }
    public IAsyncRelayCommand RescanCommand { get; }
    public IAsyncRelayCommand VerifyGroupCommand { get; }
    public IRelayCommand KeepNewestCommand { get; }
    public IRelayCommand KeepOldestCommand { get; }
    public IRelayCommand KeepShortestCommand { get; }
    public IAsyncRelayCommand MoveSelectedToBinCommand { get; }
    public IRelayCommand OpenCompareCommand { get; }
    public IAsyncRelayCommand IndexNowCommand { get; }
    public IRelayCommand<DuplicateFileRow> OpenFileFolderCommand { get; }
    public IRelayCommand OpenSelectedGroupFolderCommand { get; }
    public IRelayCommand ToggleFileSelectionCommand { get; }

    public DuplicatesViewModel(AppWorkspace ws)
    {
        _ws = ws;
        SetTabCommand = new RelayCommand<string>(t => { if (!string.IsNullOrWhiteSpace(t)) { SelectedTab = t; RebuildGroups(); } });
        SetModeCommand = new RelayCommand<string>(m =>
        {
            if (Enum.TryParse<SmartDiskHub.Application.DuplicateMode>(m, true, out var parsed))
            {
                _ws.Duplicates.SelectedDuplicateMode = parsed;
                UpdateModeEstimate();
            }
        });
        RescanCommand = new AsyncRelayCommand(async () =>
        {
            await _ws.Duplicates.FindDuplicatesCommand.ExecuteAsync(null);
            RebuildGroups();
        });
        VerifyGroupCommand = new AsyncRelayCommand(async () =>
        {
            await _ws.Duplicates.VerifySelectedGroupCommand.ExecuteAsync(null);
            UpdateSelectionTotals();
        });
        KeepNewestCommand = new RelayCommand(() =>
        {
            _ws.Duplicates.SelectKeepRule(DuplicateScanCoordinator.KeepRule.Newest);
            UpdateSelectionTotals();
        });
        KeepOldestCommand = new RelayCommand(() =>
        {
            _ws.Duplicates.SelectKeepRule(DuplicateScanCoordinator.KeepRule.Oldest);
            UpdateSelectionTotals();
        });
        KeepShortestCommand = new RelayCommand(() =>
        {
            _ws.Duplicates.SelectKeepRule(DuplicateScanCoordinator.KeepRule.ShortestPath);
            UpdateSelectionTotals();
        });
        MoveSelectedToBinCommand = new AsyncRelayCommand(MoveToBinAsync, () => CanDeleteSelectedGroup);
        OpenCompareCommand = new RelayCommand(() => _ws.Navigation.Navigate(AppPage.Compare));
        IndexNowCommand = new AsyncRelayCommand(IndexConnectedDrivesAsync);
        OpenFileFolderCommand = new RelayCommand<DuplicateFileRow>(OpenFileFolder);
        OpenSelectedGroupFolderCommand = new RelayCommand(() =>
        {
            var g = _ws.Duplicates.SelectedDuplicateGroup;
            if (g is null) return;
            g.EnsureFilesLoaded();
            var target = g.Files.FirstOrDefault(f => f.Selected) ?? g.Files.FirstOrDefault();
            if (target is not null) OpenFileFolder(target);
        });
        ToggleFileSelectionCommand = new RelayCommand(UpdateSelectionTotals);

        TopBarActions.Add(new("Compare folders", "IconCompare", OpenCompareCommand));
        TopBarActions.Add(new("Rescan", "IconRefresh", RescanCommand, IsPrimary: true));

        _ws.Duplicates.Groups.RangeAdded += OnGroupsRangeAdded;
        _ws.Duplicates.Groups.CollectionChanged += OnGroupsChanged;
        _ws.Messenger.Register<DuplicatesViewModel, DriveScopeChangedMessage>(this, (r, msg) =>
        {
            foreach (var d in r._ws.Duplicates.DuplicateDrives)
                d.Selected = msg.DriveId is null || d.Id == msg.DriveId;
        });
        _ws.Messenger.Register<DuplicatesViewModel, DuplicatesUpdatedMessage>(this, (r, _) => r.RebuildGroups());
        _ws.Messenger.Register<DuplicatesViewModel, DrivesUpdatedMessage>(this, (r, _) => r.NeedsIndexing = r._ws.Duplicates.DuplicateDrives.Count == 0);
        _ws.Duplicates.PropertyChanged += OnDuplicatesPropertyChanged;

        UpdateModeEstimate();
        _ws.Duplicates.SkipSystemAndHidden = RuleSkipSystem;
        _ws.Duplicates.AutoKeepNewest = RuleKeepNewest;
        NeedsIndexing = _ws.Duplicates.DuplicateDrives.Count == 0;
        RebuildGroups();
    }

    private void OpenFileFolder(DuplicateFileRow? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.Location)) return;
        try
        {
            var explorer = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var path = row.Location;
            if (System.IO.File.Exists(path))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(explorer, $"/select,\"{path}\"") { UseShellExecute = false });
                return;
            }
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir) && System.IO.Directory.Exists(dir))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(explorer, $"\"{dir}\"") { UseShellExecute = false });
                return;
            }
            _ws.Toasts.Show("File not found", $"Could not locate {path}. The drive may be disconnected.", "warn");
        }
        catch (Exception ex)
        {
            _ws.Toasts.Show("Explorer error", ex.Message, "error");
        }
    }

    private async Task IndexConnectedDrivesAsync()
    {
        var targets = _ws.Catalogue.Rows.Where(r => r.CanIndex && r.Source.Online).ToList();
        if (targets.Count == 0)
        {
            _ws.Navigation.Navigate(AppPage.Drives);
            return;
        }
        foreach (var row in targets)
            await _ws.Catalogue.IndexAsync(row);
        _ws.Duplicates.RefreshDuplicateDrives();
        NeedsIndexing = _ws.Duplicates.DuplicateDrives.Count == 0;
    }

    private void OnDuplicatesPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DuplicateScanCoordinator.SelectedDuplicateGroup) or nameof(DuplicateScanCoordinator.DuplicateBusy))
            UpdateSelectionTotals();
        else if (e.PropertyName == nameof(DuplicateScanCoordinator.SelectedDuplicateMode))
            UpdateModeEstimate();
    }

    private void UpdateModeEstimate()
    {
        EstimatedScanTime = _ws.Duplicates.SelectedDuplicateMode switch
        {
            SmartDiskHub.Application.DuplicateMode.Instant => "Estimated: < 1 sec (saved fingerprints only)",
            SmartDiskHub.Application.DuplicateMode.Quick => "Estimated: ~5–15 sec (first 4 KB + last 4 KB)",
            SmartDiskHub.Application.DuplicateMode.Balanced => "Estimated: ~15–45 sec (16 x 64 KB samples)",
            _ => "Estimated: ~1–5 min (full SHA-256 of candidates)"
        };
    }

    private bool MatchesCurrentFilter(DuplicateGroupViewModel g)
    {
        if (RuleOnlyOver100Mb && g.Size < 100L * 1024 * 1024) return false;
        var ext = System.IO.Path.GetExtension(g.Name).ToLowerInvariant();
        return SelectedTab switch
        {
            "Images" => ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".heic" or ".bmp",
            "Videos" => ext is ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm",
            "Documents" => ext is ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt",
            "Large files" => g.Size >= 100L * 1024 * 1024,
            _ => true
        };
    }

    private void ApplyRunningTotalsToUi()
    {
        (WastedValue, WastedUnit) = SizeFormatter.Split(_runningWastedBytes);
        DupFilesCount = _runningDupFiles.ToString("N0");
        SetsCount = _runningSets.ToString("N0");
    }

    private void OnGroupsRangeAdded(IReadOnlyList<DuplicateGroupViewModel> added)
    {
        _handlingRangeBatch = true;
        try
        {
            var matched = new List<DuplicateGroupViewModel>(added.Count);
            foreach (var g in added)
            {
                _runningWastedBytes += g.ReclaimableBytes;
                _runningDupFiles += Math.Max(0, g.FileCount - 1);
                _runningSets++;
                if (MatchesCurrentFilter(g))
                    matched.Add(g);
            }
            if (matched.Count > 0)
                FilteredGroups.AddRange(matched);
            ApplyRunningTotalsToUi();
        }
        finally
        {
            _handlingRangeBatch = false;
        }
    }

    private void OnGroupsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_handlingRangeBatch) return;
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add && e.NewItems is not null)
        {
            var added = e.NewItems.OfType<DuplicateGroupViewModel>().ToList();
            OnGroupsRangeAdded(added);
            return;
        }
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset && _ws.Duplicates.Groups.Count > 0)
        {
            // Reset from AddRange is handled by OnGroupsRangeAdded right after this event.
            return;
        }
        RebuildGroups();
    }

    public override void OnNavigatedTo(string? parameter = null) => RebuildGroups();

    public override void OnEvictedFromCache()
    {
        _ws.Duplicates.Groups.RangeAdded -= OnGroupsRangeAdded;
        _ws.Duplicates.Groups.CollectionChanged -= OnGroupsChanged;
        _ws.Duplicates.PropertyChanged -= OnDuplicatesPropertyChanged;
        _ws.Messenger.UnregisterAll(this);
        _ws.Duplicates.SelectedDuplicateGroup?.ReleaseFiles();
        FilteredGroups.Clear();
        base.OnEvictedFromCache();
    }

    private void RebuildGroups()
    {
        var all = _ws.Duplicates.Groups;
        _runningWastedBytes = 0;
        _runningDupFiles = 0;
        _runningSets = all.Count;

        var matched = new List<DuplicateGroupViewModel>(all.Count);
        foreach (var g in all)
        {
            _runningWastedBytes += g.ReclaimableBytes;
            _runningDupFiles += Math.Max(0, g.FileCount - 1);
            if (MatchesCurrentFilter(g))
                matched.Add(g);
        }
        ApplyRunningTotalsToUi();

        FilteredGroups.Clear();
        if (matched.Count > 0)
            FilteredGroups.AddRange(matched);

        if (RuleKeepNewest && _ws.Duplicates.SelectedDuplicateGroup is { } active && active.Files.Count > 1 && active.Files.All(f => !f.Selected))
            _ws.Duplicates.SelectKeepRule(DuplicateScanCoordinator.KeepRule.Newest);
        UpdateSelectionTotals();
    }

    partial void OnRuleOnlyOver100MbChanged(bool value) => RebuildGroups();

    partial void OnRuleSkipSystemChanged(bool value)
    {
        _ws.Duplicates.SkipSystemAndHidden = value;
        if (_ws.Duplicates.DuplicateHasScanned && !_ws.Duplicates.DuplicateBusy && _ws.Duplicates.FindDuplicatesCommand.CanExecute(null))
            _ = _ws.Duplicates.FindDuplicatesCommand.ExecuteAsync(null);
        else
            RebuildGroups();
    }

    partial void OnRuleKeepNewestChanged(bool value)
    {
        _ws.Duplicates.AutoKeepNewest = value;
        if (value && _ws.Duplicates.SelectedDuplicateGroup is not null)
            _ws.Duplicates.SelectKeepRule(DuplicateScanCoordinator.KeepRule.Newest);
        UpdateSelectionTotals();
    }

    public void UpdateSelectionTotals()
    {
        var g = _ws.Duplicates.SelectedDuplicateGroup;
        if (g is null)
        {
            (SelectedReclaimValue, SelectedReclaimUnit) = SizeFormatter.Split(0);
            SelectedReclaimSub = "Select a duplicate set";
            CanDeleteSelectedGroup = false;
            NeedsVerification = false;
            MoveSelectedToBinCommand.NotifyCanExecuteChanged();
            return;
        }
        g.EnsureFilesLoaded();
        var count = g.Files.Count(f => f.Selected);
        var bytes = g.Size * count;
        (SelectedReclaimValue, SelectedReclaimUnit) = SizeFormatter.Split(bytes);
        NeedsVerification = !g.Verified;
        CanDeleteSelectedGroup = g.Verified && !_ws.Duplicates.DuplicateBusy;
        SelectedReclaimSub = g.Verified
            ? $"{count:N0} extra cop{(count == 1 ? "y" : "ies")} selected"
            : "Verify group (full SHA-256) before deleting";
        MoveSelectedToBinCommand.NotifyCanExecuteChanged();
    }

    private async Task MoveToBinAsync()
    {
        if (_ws.Duplicates.SelectedDuplicateGroup is not { } group) return;
        if (!group.Verified)
        {
            _ws.Toasts.Show("Verification required", "Click Verify group to confirm with full SHA-256 before deleting.", "warn");
            return;
        }
        group.EnsureFilesLoaded();
        var selected = group.Files.Where(f => f.Selected).ToList();
        if (selected.Count == 0) { _ws.Toasts.Show("Nothing selected", "Check extra copies to move to Recycle Bin.", "warn"); return; }
        if (selected.Count >= group.Files.Count) { _ws.Toasts.Show("Keep one copy", "Uncheck at least one file before deleting.", "warn"); return; }

        if (_ws.FeatureFlags.SafeDeleteService)
        {
            var confirm = _ws.PromptCallback?.Invoke(
                "Move duplicates to Recycle Bin?",
                $"Move {selected.Count:N0} file(s) ({SizeFormatter.Format(group.Size * selected.Count)}) to the Recycle Bin?\nFiles remain recoverable.",
                "Cancel", "Move to Recycle Bin", null) ?? "Cancel";
            if (confirm != "Move to Recycle Bin") return;

            var safeRes = await _ws.Duplicates.DeleteSelectedDuplicatesSafeAsync(permanent: false, _ws.StateStore);
            var succeededCount = safeRes.SucceededPaths.Count;
            var reclaimed = safeRes.ReclaimedBytes;
            var permanentUsed = false;

            if (safeRes.RequiresPermanentConfirmation)
            {
                var permConfirm = _ws.PromptCallback?.Invoke(
                    "No Recycle Bin on volume — Delete permanently?",
                    "One or more selected files are on a drive or network share without a Recycle Bin.\n\n" +
                    "Permanently delete remaining eligible file(s)? This cannot be undone.",
                    "Cancel", "Delete permanently", null) ?? "Cancel";
                if (permConfirm == "Delete permanently")
                {
                    permanentUsed = true;
                    var permRes = await _ws.Duplicates.DeleteSelectedDuplicatesSafeAsync(permanent: true, _ws.StateStore);
                    succeededCount += permRes.SucceededPaths.Count;
                    reclaimed += permRes.ReclaimedBytes;
                    safeRes = new SmartDiskHub.Application.SafeDeleteResult(
                        safeRes.SucceededPaths.Concat(permRes.SucceededPaths).ToList(),
                        safeRes.FailedItems.Concat(permRes.FailedItems).ToList(),
                        safeRes.BlockedItems.Concat(permRes.BlockedItems).ToList(),
                        permRes.RequiresPermanentConfirmation,
                        reclaimed);
                }
            }

            _ws.Messenger.Send(new DeletedItemsChangedMessage());
            if (succeededCount > 0)
                await _ws.RecordActivityAsync("cleaner", "Duplicates cleaned", $"{(permanentUsed ? "Deleted" : "Moved")} {succeededCount:N0} files · {SizeFormatter.Format(reclaimed)}");
            var firstErr = safeRes.FailedItems.FirstOrDefault()?.Error ?? safeRes.BlockedItems.FirstOrDefault()?.Message;
            var hasIssues = safeRes.FailedItems.Count > 0 || safeRes.BlockedItems.Count > 0 || safeRes.RequiresPermanentConfirmation;
            _ws.Toasts.Show(
                succeededCount == 0 ? "Delete aborted" : (permanentUsed ? "Deleted permanently" : "Moved to Recycle Bin"),
                succeededCount == 0 ? (firstErr ?? "No duplicate files were deleted.") : $"{succeededCount:N0} duplicate file(s) removed.",
                hasIssues ? "warn" : "ok");
            RebuildGroups();
            return;
        }

        bool anyNoRecycleBin = selected.Any(f => !RecycleBinService.SupportsRecycleBin(f.Location));
        bool permanent = false;
        if (anyNoRecycleBin)
        {
            var permConfirm = _ws.PromptCallback?.Invoke(
                "No Recycle Bin on volume — Delete permanently?",
                $"One or more selected files are on a drive or network share without a Recycle Bin.\n\n" +
                $"Permanently delete {selected.Count:N0} file(s) ({SizeFormatter.Format(group.Size * selected.Count)})? This cannot be undone.",
                "Cancel", "Delete permanently", null) ?? "Cancel";
            if (permConfirm != "Delete permanently") return;
            permanent = true;
        }
        else
        {
            var confirm = _ws.PromptCallback?.Invoke(
                "Move duplicates to Recycle Bin?",
                $"Move {selected.Count:N0} file(s) ({SizeFormatter.Format(group.Size * selected.Count)}) to the Recycle Bin?\nFiles remain recoverable.",
                "Cancel", "Move to Recycle Bin", null) ?? "Cancel";
            if (confirm != "Move to Recycle Bin") return;
        }

        var res = await _ws.Duplicates.DeleteSelectedDuplicatesAsync(permanent, _ws.StateStore);
        _ws.Messenger.Send(new DeletedItemsChangedMessage());
        if (res.Deleted > 0)
            await _ws.RecordActivityAsync("cleaner", "Duplicates cleaned", $"{(permanent ? "Deleted" : "Moved")} {res.Deleted:N0} files · {SizeFormatter.Format(group.Size * res.Deleted)}");
        _ws.Toasts.Show(
            res.Failed > 0 && res.Deleted == 0 ? "Delete aborted" : (permanent ? "Deleted permanently" : "Moved to Recycle Bin"),
            res.Error ?? $"{res.Deleted:N0} duplicate file(s) removed.",
            res.Failed > 0 ? "warn" : "ok");
        RebuildGroups();
    }
}
