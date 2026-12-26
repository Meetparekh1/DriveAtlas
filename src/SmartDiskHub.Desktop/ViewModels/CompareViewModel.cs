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
    private readonly FolderComparisonService _comparisonService = new();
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
        var total = selected.Sum(x => (fromB ? x.Source.SizeB : x.Source.SizeA) ?? 0);
        var confirm = _ws.PromptCallback?.Invoke(
            $"Move checked files in Folder {side}?",
            $"Move {selected.Count:N0} file(s) ({SizeFormatter.Format(total)}) to the Recycle Bin?",
            "Cancel", "Move to Recycle Bin", null) ?? "Cancel";
        if (confirm != "Move to Recycle Bin") return;

        var targets = selected.Select(x => (fromB ? x.FullPathB : x.FullPathA)!).ToArray();
        CompareBusy = true;
        try
        {
            var res = await _comparisonService.DeleteFilesAsync(targets, permanent: false, _ws.Catalogue.LifetimeToken);
            foreach (var item in _allCompareItems.ToArray())
            {
                var p = fromB ? item.FullPathB : item.FullPathA;
                if (!string.IsNullOrWhiteSpace(p) && !File.Exists(p)) _allCompareItems.Remove(item);
            }
            _compareDuplicateBytes = _allCompareItems.Where(x => x.Kind == FolderCompareMatchKind.Duplicate).Sum(x => x.Source.SizeB ?? x.Source.SizeA ?? 0);
            ApplyCompareFilter();

            foreach (var item in selected)
            {
                var path = fromB ? item.FullPathB : item.FullPathA;
                var sz = (fromB ? item.Source.SizeB : item.Source.SizeA) ?? 0;
                if (!string.IsNullOrWhiteSpace(path))
                    await _ws.StateStore.LogDeletedAsync(path, sz, "Compare");
            }
            _ws.Messenger.Send(new DeletedItemsChangedMessage());
            _ws.Toasts.Show("Moved to Recycle Bin", $"{res.Deleted:N0} file(s) from Folder {side}.", res.Failed > 0 ? "warn" : "ok");
        }
        finally { CompareBusy = false; }
    }
}
