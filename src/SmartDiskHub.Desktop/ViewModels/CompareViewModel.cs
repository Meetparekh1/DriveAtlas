using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Desktop.Converters;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;
using SmartDiskHub.Infrastructure;

namespace SmartDiskHub.Desktop.ViewModels;

public sealed partial class CompareViewModel : PageViewModelBase
{
    private readonly AppWorkspace _ws;
    private readonly FolderComparisonService _comparisonService;
    private readonly List<FolderCompareItemViewModel> _allCompareItems = [];
    private CancellationTokenSource? _compareCts;
    private long _compareDuplicateBytes;

    public override AppPage Page => AppPage.Compare;
    public override string PageTitle => "Compare Folders";
    public override bool ShowDriveSwitcher => false;

    [ObservableProperty] private string _compareFolderA = "";
    [ObservableProperty] private string _compareFolderB = "";
    [ObservableProperty] private FolderCompareMode _selectedCompareMode = FolderCompareMode.ExactContent;
    [ObservableProperty] private bool _compareIncludeSubfolders = true;
    [ObservableProperty] private bool _compareMatchRenamed = true;
    [ObservableProperty] private bool _compareBusy;
    [ObservableProperty] private string _compareFilter = "Duplicates";
    [ObservableProperty] private string _compareStatus = "Choose two folders to compare and find duplicate files.";

    public IReadOnlyList<FolderCompareModeOption> CompareModes { get; } =
    [
        new(FolderCompareMode.ExactContent, "Exact content", "Compares files using size, sampling, and SHA-256 to guarantee true duplicates (finds renamed/moved copies too)."),
        new(FolderCompareMode.NameAndSize, "Name & size", "Instant metadata comparison of relative paths and sizes without reading file contents.")
    ];

    public ObservableCollection<FolderCompareItemViewModel> CompareResults { get; } = [];

    public IRelayCommand BackToDuplicatesCommand { get; }
    public IRelayCommand BrowseFolderACommand { get; }
    public IRelayCommand BrowseFolderBCommand { get; }
    public IAsyncRelayCommand CompareFoldersCommand { get; }
    public IRelayCommand SwapCompareFoldersCommand { get; }
    public IRelayCommand<string> SetCompareFilterCommand { get; }
    public IAsyncRelayCommand DeleteCheckedACommand { get; }
    public IAsyncRelayCommand DeleteCheckedBCommand { get; }

    public CompareViewModel(AppWorkspace ws)
    {
        _ws = ws;
        _comparisonService = new FolderComparisonService(ws.SafeDelete, ws.FeatureFlags);
        BackToDuplicatesCommand = new RelayCommand(() => _ws.Navigation.Navigate(AppPage.Duplicates));
        BrowseFolderACommand = new RelayCommand(() =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Select Folder A" };
            if (dlg.ShowDialog() == true) CompareFolderA = dlg.FolderName;
        });
        BrowseFolderBCommand = new RelayCommand(() =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Select Folder B" };
            if (dlg.ShowDialog() == true) CompareFolderB = dlg.FolderName;
        });
        CompareFoldersCommand = new AsyncRelayCommand(CompareFoldersAsync, () => !CompareBusy && !string.IsNullOrWhiteSpace(CompareFolderA) && !string.IsNullOrWhiteSpace(CompareFolderB));
        SwapCompareFoldersCommand = new RelayCommand(() => (CompareFolderA, CompareFolderB) = (CompareFolderB, CompareFolderA), () => !CompareBusy && (!string.IsNullOrWhiteSpace(CompareFolderA) || !string.IsNullOrWhiteSpace(CompareFolderB)));
        SetCompareFilterCommand = new RelayCommand<string>(f => { if (!string.IsNullOrWhiteSpace(f)) CompareFilter = f; });
        DeleteCheckedACommand = new AsyncRelayCommand(() => DeleteSideAsync(false));
        DeleteCheckedBCommand = new AsyncRelayCommand(() => DeleteSideAsync(true));

        TopBarActions.Add(new("Back to Duplicates", "IconChevronLeft", BackToDuplicatesCommand));
    }

    partial void OnCompareFolderAChanged(string value) { CompareFoldersCommand.NotifyCanExecuteChanged(); SwapCompareFoldersCommand.NotifyCanExecuteChanged(); }
    partial void OnCompareFolderBChanged(string value) { CompareFoldersCommand.NotifyCanExecuteChanged(); SwapCompareFoldersCommand.NotifyCanExecuteChanged(); }
    partial void OnCompareFilterChanged(string value) => ApplyCompareFilter();

    public override void OnEvictedFromCache()
    {
        _compareCts?.Cancel();
        _allCompareItems.Clear();
        CompareResults.Clear();
        base.OnEvictedFromCache();
    }

    private async Task CompareFoldersAsync()
    {
        if (CompareBusy) return;
        _compareCts?.Cancel();
        _compareCts = CancellationTokenSource.CreateLinkedTokenSource(_ws.Catalogue.LifetimeToken);
        var token = _compareCts.Token;
        CompareBusy = true;
        CompareFoldersCommand.NotifyCanExecuteChanged();
        SwapCompareFoldersCommand.NotifyCanExecuteChanged();
        _allCompareItems.Clear();
        CompareResults.Clear();
        CompareStatus = "Scanning folders…";

        try
        {
            var options = new FolderCompareOptions(SelectedCompareMode, CompareIncludeSubfolders, CompareMatchRenamed);
            var progress = new Progress<FolderCompareProgress>(p =>
            {
                CompareStatus = p.Phase;
                _ws.Progress.Report(new OperationProgress("compare", AppPage.Compare, p.Phase,
                    p.Total > 0 ? Math.Clamp(100.0 * p.Completed / p.Total, 0, 100) : null, p.CurrentFile,
                    CancelAction: () => _compareCts?.Cancel()));
            });
            var summary = await _comparisonService.CompareAsync(CompareFolderA, CompareFolderB, options, progress, token);
            CompareFolderA = summary.FolderA;
            CompareFolderB = summary.FolderB;
            _compareDuplicateBytes = summary.DuplicateBytes;
            foreach (var item in summary.Items) _allCompareItems.Add(new(item));
            ApplyCompareFilter();

            var warningText = summary.SkippedCount > 0 ? $" · {summary.SkippedCount:N0} skipped" : "";
            CompareStatus = $"{summary.DuplicateCount:N0} duplicate{(summary.DuplicateCount == 1 ? "" : "s")} ({DriveRowViewModel.Format(summary.DuplicateBytes)}) · {summary.DifferentCount:N0} different · {summary.OnlyInACount:N0} only in A · {summary.OnlyInBCount:N0} only in B{warningText}";
            await _ws.RecordActivityAsync("compare", "Compared folders", CompareStatus);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { CompareStatus = "Folder comparison cancelled."; }
        catch (Exception error) { CompareStatus = "Comparison failed: " + error.Message; }
        finally
        {
            _ws.Progress.Complete("compare");
            _compareCts = null;
            CompareBusy = false;
            CompareFoldersCommand.NotifyCanExecuteChanged();
            SwapCompareFoldersCommand.NotifyCanExecuteChanged();
        }
    }

    private void ApplyCompareFilter()
    {
        CompareResults.Clear();
        IEnumerable<FolderCompareItemViewModel> filtered = CompareFilter switch
        {
            "Duplicates" => _allCompareItems.Where(x => x.Kind == FolderCompareMatchKind.Duplicate),
            "Different" => _allCompareItems.Where(x => x.Kind == FolderCompareMatchKind.DifferentContent),
            "OnlyInA" => _allCompareItems.Where(x => x.Kind == FolderCompareMatchKind.OnlyInA),
            "OnlyInB" => _allCompareItems.Where(x => x.Kind == FolderCompareMatchKind.OnlyInB),
            _ => _allCompareItems
        };
        foreach (var item in filtered) CompareResults.Add(item);
    }

    private async Task DeleteSideAsync(bool fromB)
    {
        var side = fromB ? "B" : "A";
        var selected = CompareResults
            .Where(x => x.Selected && !string.IsNullOrWhiteSpace(fromB ? x.FullPathB : x.FullPathA))
            .ToList();
        if (selected.Count == 0)
        {
            _ws.Toasts.Show("No files selected", $"Check items that exist in Folder {side}.", "warn");
            return;
        }

        var previewItems = selected.Select(x =>
        {
            var path = (fromB ? x.FullPathB : x.FullPathA)!;
            var size = (fromB ? x.Source.SizeB : x.Source.SizeA) ?? 0;
            string reason = "Available";
            var hasBin = _ws.SafeDelete is not null
                ? _ws.SafeDelete.IsRecycleBinAvailable(path, out reason)
                : RecycleBinService.SupportsRecycleBin(path);
            return new SmartDiskHub.Desktop.Controls.DeletePreviewItem(
                x.Source.DisplayName,
                path,
                size,
                IsFolder: false,
                Category: $"Folder {side}",
                RecycleBinAvailable: hasBin,
                RecycleBinReason: reason,
                InitialSelected: true);
        }).ToList();

        var anyNoBin = previewItems.Any(p => !p.RecycleBinAvailable);
        var previewRes = _ws.DeletePreviewCallback?.Invoke(new SmartDiskHub.Desktop.Controls.DeletePreviewRequest(
            $"Preview files to delete from Folder {side}",
            "Review the files below before deleting. Recoverable items are moved to the Recycle Bin first.",
            previewItems,
            AllowItemSelection: true,
            RequiresPermanentConfirmation: anyNoBin,
            RecycleBinWarning: anyNoBin ? $"One or more selected files in Folder {side} are on a volume without a Recycle Bin and would be permanently deleted." : null))
            ?? SmartDiskHub.Desktop.Controls.DeletePreviewResult.Cancelled;

        if (!previewRes.Confirmed || previewRes.SelectedPaths.Count == 0) return;

        var targets = previewRes.SelectedPaths.ToArray();
        var permanentUsed = previewRes.PermanentConfirmed;
        CompareBusy = true;
        using var delCts = CancellationTokenSource.CreateLinkedTokenSource(_ws.Catalogue.LifetimeToken);
        var succeededPaths = new List<string>();
        var cancelled = false;
        FolderCompareDeleteResult? res = null;
        try
        {
            res = await _comparisonService.DeleteFilesAsync(targets, permanent: permanentUsed, delCts.Token);
            succeededPaths.AddRange(res.SucceededPaths ?? []);

            if (!delCts.IsCancellationRequested && res.RequiresPermanentConfirmation && !permanentUsed)
            {
                var doneSet = succeededPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var remaining = targets.Where(t => !doneSet.Contains(t)).ToArray();
                var remItems = previewItems
                    .Where(p => !doneSet.Contains(p.FullPath) && remaining.Contains(p.FullPath, StringComparer.OrdinalIgnoreCase))
                    .Select(p => p with { RecycleBinAvailable = false, RecycleBinReason = "Recycle Bin unavailable" })
                    .ToList();

                var permPreview = _ws.DeletePreviewCallback?.Invoke(new SmartDiskHub.Desktop.Controls.DeletePreviewRequest(
                    $"Recycle Bin unavailable — Delete permanently from Folder {side}?",
                    $"One or more remaining files in Folder {side} are on a volume without a Recycle Bin. This cannot be undone.",
                    remItems,
                    AllowItemSelection: true,
                    RequiresPermanentConfirmation: true))
                    ?? SmartDiskHub.Desktop.Controls.DeletePreviewResult.Cancelled;

                if (permPreview.Confirmed && permPreview.PermanentConfirmed && permPreview.SelectedPaths.Count > 0)
                {
                    permanentUsed = true;
                    var permRes = await _comparisonService.DeleteFilesAsync(permPreview.SelectedPaths, permanent: true, delCts.Token);
                    succeededPaths.AddRange(permRes.SucceededPaths ?? []);
                    res = new FolderCompareDeleteResult(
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
            var succeededSet = succeededPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var item in _allCompareItems.ToArray())
            {
                var p = fromB ? item.FullPathB : item.FullPathA;
                if (!string.IsNullOrWhiteSpace(p) && succeededSet.Contains(p)) _allCompareItems.Remove(item);
            }
            _compareDuplicateBytes = _allCompareItems.Where(x => x.Kind == FolderCompareMatchKind.Duplicate).Sum(x => x.Source.SizeB ?? x.Source.SizeA ?? 0);
            ApplyCompareFilter();

            var sizeByPath = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in selected)
            {
                var path = fromB ? item.FullPathB : item.FullPathA;
                var sz = (fromB ? item.Source.SizeB : item.Source.SizeA) ?? 0;
                if (!string.IsNullOrWhiteSpace(path)) sizeByPath[path] = sz;
            }
            if (_ws.FeatureFlags.BatchedDeleteLog)
            {
                var logEntries = succeededPaths
                    .Select(path => new DeletionLogEntry(path, sizeByPath.GetValueOrDefault(path), "Compare"));
                await _ws.StateStore.LogDeletedBatchAsync(logEntries);
            }
            else
            {
                foreach (var path in succeededPaths)
                    await _ws.StateStore.LogDeletedAsync(path, sizeByPath.GetValueOrDefault(path), "Compare");
            }

            var blockedCount = res?.BlockedItems?.Count ?? 0;
            var failedCount = res?.Failed ?? 0;
            _ws.Messenger.Send(new DeletedItemsChangedMessage());
            var summary = $"{succeededPaths.Count:N0} of {targets.Length:N0} file(s) from Folder {side}" +
                (cancelled ? " · cancelled" : "") +
                (blockedCount > 0 ? $" · {blockedCount:N0} blocked" : "") +
                (failedCount > 0 ? $" · {failedCount:N0} failed" : "");
            _ws.Toasts.Show(
                cancelled ? "Delete cancelled" : (succeededPaths.Count > 0 ? (permanentUsed ? "Deleted permanently" : "Moved to Recycle Bin") : "Nothing deleted"),
                summary,
                (cancelled || failedCount > 0 || blockedCount > 0 || (res?.RequiresPermanentConfirmation ?? false)) ? "warn" : "ok");
        }
        finally { CompareBusy = false; }
    }
}
