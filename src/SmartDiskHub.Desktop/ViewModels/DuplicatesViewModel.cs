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
    [ObservableProperty] private string _estimatedScanTime = "Estimated: ~10–30 sec depending on drive size";

    public ObservableCollection<DuplicateGroupViewModel> FilteredGroups { get; } = [];

    public IRelayCommand<string> SetTabCommand { get; }
    public IRelayCommand<string> SetModeCommand { get; }
    public IAsyncRelayCommand RescanCommand { get; }
    public IAsyncRelayCommand VerifyGroupCommand { get; }
    public IRelayCommand KeepNewestCommand { get; }
    public IRelayCommand KeepOldestCommand { get; }
    public IRelayCommand KeepShortestCommand { get; }
    public IAsyncRelayCommand MoveSelectedToBinCommand { get; }
    public IRelayCommand OpenCompareCommand { get; }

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

        TopBarActions.Add(new("Compare folders", "IconCompare", OpenCompareCommand));
        TopBarActions.Add(new("Rescan", "IconRefresh", RescanCommand, IsPrimary: true));

        _ws.Duplicates.Groups.CollectionChanged += OnGroupsChanged;
        _ws.Messenger.Register<DuplicatesViewModel, DriveScopeChangedMessage>(this, (r, msg) =>
        {
            foreach (var d in r._ws.Duplicates.DuplicateDrives)
                d.Selected = msg.DriveId is null || d.Id == msg.DriveId;
        });
        _ws.Messenger.Register<DuplicatesViewModel, DuplicatesUpdatedMessage>(this, (r, _) => r.RebuildGroups());
        _ws.Duplicates.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DuplicateScanCoordinator.SelectedDuplicateGroup) or nameof(DuplicateScanCoordinator.DuplicateBusy))
                UpdateSelectionTotals();
            else if (e.PropertyName == nameof(DuplicateScanCoordinator.SelectedDuplicateMode))
                UpdateModeEstimate();
        };

        UpdateModeEstimate();
        RebuildGroups();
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

    private void OnGroupsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => RebuildGroups();

    public override void OnNavigatedTo(string? parameter = null) => RebuildGroups();

    public override void OnEvictedFromCache()
    {
        _ws.Duplicates.Groups.CollectionChanged -= OnGroupsChanged;
        _ws.Duplicates.SelectedDuplicateGroup?.ReleaseFiles();
        FilteredGroups.Clear();
        base.OnEvictedFromCache();
    }

    private void RebuildGroups()
    {
        var all = _ws.Duplicates.Groups;
        long wasted = all.Sum(g => g.ReclaimableBytes);
        int files = all.Sum(g => Math.Max(0, g.FileCount - 1));
        (WastedValue, WastedUnit) = SizeFormatter.Split(wasted);
        DupFilesCount = files.ToString("N0");
        SetsCount = all.Count.ToString("N0");

        FilteredGroups.Clear();
        foreach (var g in all)
        {
            if (RuleOnlyOver100Mb && g.Size < 100L * 1024 * 1024) continue;
            var ext = System.IO.Path.GetExtension(g.Name).ToLowerInvariant();
            var keep = SelectedTab switch
            {
                "Images" => ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".heic" or ".bmp",
                "Videos" => ext is ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm",
                "Documents" => ext is ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt",
                "Large files" => g.Size >= 100L * 1024 * 1024,
                _ => true
            };
            if (keep) FilteredGroups.Add(g);
        }
        UpdateSelectionTotals();
    }

    partial void OnRuleOnlyOver100MbChanged(bool value) => RebuildGroups();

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
