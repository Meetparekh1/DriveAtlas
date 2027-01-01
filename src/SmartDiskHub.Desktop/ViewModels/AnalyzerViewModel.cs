using System.Collections.ObjectModel;
using System.IO;
using System.IO.Enumeration;
using System.Management;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Desktop.Controls;
using SmartDiskHub.Desktop.Converters;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;
using SmartDiskHub.Domain;
using SmartDiskHub.Infrastructure;

namespace SmartDiskHub.Desktop.ViewModels;

public sealed record BreadcrumbCrumb(string Label, string FullPath, bool IsLast, bool IsSystemCrumb = false);
public sealed record LargestFileItem(string Name, string Folder, string SizeText, string FullPath, string IconKey, string Category, bool IsSystem);
public sealed record TypeBreakdownRow(string Category, string Label, string SizeText, string CountText, string PercentText, double Share, Brush SwatchBrush, bool IsHighlighted);

public sealed partial class AnalyzerViewModel : PageViewModelBase
{
    private readonly AppWorkspace _ws;
    private readonly Stack<string> _backStack = new();

    // Cached scan snapshot so toggling "Show system files" or clicking Types is instantaneous
    private List<TreemapNode> _cachedUserNodes = [];
    private TreemapNode? _cachedSystemNode;
    private List<LargestFileItem> _cachedAllTopFiles = [];
    private TreemapNode? _currentFolderNode;
    private long _driveTotalSize;
    private long _driveUsedSize;
    private long _driveFreeSize;
    private bool _hasAnalyzedOnce;

    public override AppPage Page => AppPage.Analyzer;
    public override string PageTitle => "Storage Analyzer";
    public override bool RequiresSingleDrive => true;

    [ObservableProperty] private string _rightTab = "Details";
    [ObservableProperty] private bool _isTreemapView = true;
    [ObservableProperty] private bool _showSystemFiles;
    [ObservableProperty] private bool _isShowingSystemParts;
    [ObservableProperty] private string _currentPath = "";
    [ObservableProperty] private string _subtitle = "Select a drive to analyze storage.";
    [ObservableProperty] private string _driveUsageSummary = "Used 0 B · Free 0 B";
    [ObservableProperty] private string _systemHiddenText = "";
    [ObservableProperty] private bool _hasHiddenSystemBytes;
    [ObservableProperty] private string _kpiUsedValue = "0";
    [ObservableProperty] private string _kpiUsedUnit = "GB";
    [ObservableProperty] private string _kpiFolderValue = "0";
    [ObservableProperty] private string _kpiFolderUnit = "GB";
    [ObservableProperty] private bool _canGoUp;
    [ObservableProperty] private int _zoomNonce;
    [ObservableProperty] private string? _highlightedCategory;

    [ObservableProperty] private IReadOnlyList<TreemapNode> _treemapNodes = [];
    [ObservableProperty] private TreemapNode? _selectedNode;
    [ObservableProperty] private TreemapNode? _hoveredNode;

    // Right panel: Details bindings
    [ObservableProperty] private string _detailScopeTag = "Current folder";
    [ObservableProperty] private string _detailName = "—";
    [ObservableProperty] private string _detailCategory = "Mixed";
    [ObservableProperty] private string _detailIconKey = "IconFolder";
    [ObservableProperty] private string _detailPath = "—";
    [ObservableProperty] private string _detailSize = "0 B";
    [ObservableProperty] private string _detailDrivePercent = "0.0%";
    [ObservableProperty] private string _detailCounts = "0 files · 0 folders";
    [ObservableProperty] private string _detailLastModified = "—";
    [ObservableProperty] private string _detailWeeklyChange = "No change recorded";
    [ObservableProperty] private string _detailWeeklyTone = "neutral";
    [ObservableProperty] private string _detailDuplicates = "None detected";
    [ObservableProperty] private string _detailOldFiles = "0 files (0 B)";
    [ObservableProperty] private bool _canActOnDetail = true;

    public ObservableCollection<BreadcrumbCrumb> Crumbs { get; } = [];
    public ObservableCollection<LargestFileItem> LargestFiles { get; } = [];
    public ObservableCollection<SegmentedBarItem> FolderTypeSegments { get; } = [];
    public ObservableCollection<TypeBreakdownRow> TypeBreakdownRows { get; } = [];
    public ObservableCollection<SystemPartEntry> SystemParts { get; } = [];

    public IRelayCommand<string> SetRightTabCommand { get; }
    public IRelayCommand<string> SetViewModeCommand { get; }
    public IAsyncRelayCommand RescanCommand { get; }
    public IRelayCommand UpOneLevelCommand { get; }
    public IRelayCommand<BreadcrumbCrumb> NavigateCrumbCommand { get; }
    public IRelayCommand<string> ToggleTypeHighlightCommand { get; }
    public IRelayCommand ClearTypeHighlightCommand { get; }

    // Details panel actions
    public IRelayCommand OpenDetailCommand { get; }
    public IRelayCommand FindDuplicatesDetailCommand { get; }
    public IRelayCommand CleanDetailCommand { get; }
    public IRelayCommand ExcludeDetailCommand { get; }
    public IRelayCommand ExportReportCommand { get; }

    public AnalyzerViewModel(AppWorkspace ws)
    {
        _ws = ws;
        SetRightTabCommand = new RelayCommand<string>(t => { if (!string.IsNullOrWhiteSpace(t)) RightTab = t; });
        SetViewModeCommand = new RelayCommand<string>(tm => IsTreemapView = !string.Equals(tm, "False", StringComparison.OrdinalIgnoreCase));
        RescanCommand = new AsyncRelayCommand(AnalyzeAsync);
        UpOneLevelCommand = new RelayCommand(() => GoBackOrUp());
        NavigateCrumbCommand = new RelayCommand<BreadcrumbCrumb>(c =>
        {
            if (c is null) return;
            if (c.IsSystemCrumb) { EnterSystemParts(); return; }
            IsShowingSystemParts = false;
            if (!string.Equals(c.FullPath, CurrentPath, StringComparison.OrdinalIgnoreCase))
                DrillTo(c.FullPath);
            else
                RebuildCrumbs();
        });
        ToggleTypeHighlightCommand = new RelayCommand<string>(cat =>
        {
            if (string.IsNullOrWhiteSpace(cat)) return;
            HighlightedCategory = string.Equals(HighlightedCategory, cat, StringComparison.OrdinalIgnoreCase) ? null : cat;
            RebuildTypeBreakdown();
        });
        ClearTypeHighlightCommand = new RelayCommand(() =>
        {
            HighlightedCategory = null;
            RebuildTypeBreakdown();
        });

        OpenDetailCommand = new RelayCommand(() => ExecuteActionOnDetail("open"));
        FindDuplicatesDetailCommand = new RelayCommand(() => ExecuteActionOnDetail("duplicates"));
        CleanDetailCommand = new RelayCommand(() => ExecuteActionOnDetail("clean"));
        ExcludeDetailCommand = new RelayCommand(() => ExecuteActionOnDetail("exclude"));
        ExportReportCommand = new RelayCommand(ExportReport);

        TopBarActions.Add(new("Export", "IconDownload", ExportReportCommand));
        TopBarActions.Add(new("Rescan", "IconRefresh", RescanCommand, IsPrimary: true));

        _ws.Messenger.Register<AnalyzerViewModel, DriveScopeChangedMessage>(this, (r, msg) =>
        {
            if (r._ws.DriveScope.Current.IsAll && r._ws.Navigation.CurrentPage == AppPage.Analyzer)
            {
                r._ws.DriveScope.EnsureSingleDriveSelected();
                return;
            }
            if (!string.IsNullOrWhiteSpace(msg.MountPoint))
            {
                r._backStack.Clear();
                r.IsShowingSystemParts = false;
                r.CurrentPath = msg.MountPoint;
                if (r._ws.Navigation.CurrentPage == AppPage.Analyzer) _ = r.AnalyzeAsync();
            }
        });
        _ws.Messenger.Register<AnalyzerViewModel, AnalyzerJumpMessage>(this, (r, msg) =>
        {
            if (!string.IsNullOrWhiteSpace(msg.FolderPath))
            {
                r.IsShowingSystemParts = false;
                r.DrillTo(msg.FolderPath);
            }
        });
    }

    partial void OnShowSystemFilesChanged(bool value)
    {
        if (!value && IsShowingSystemParts)
            IsShowingSystemParts = false;
        ApplyFilterAndUpdateUi(triggerZoom: false);
    }

    partial void OnSelectedNodeChanged(TreemapNode? value) => RefreshDetailsPanel();
    partial void OnHoveredNodeChanged(TreemapNode? value) => RefreshDetailsPanel();

    public override void OnNavigatedTo(string? parameter = null)
    {
        if (_ws.DriveScope.Current.IsAll)
            _ws.DriveScope.EnsureSingleDriveSelected();
        if (string.IsNullOrWhiteSpace(CurrentPath) || (_ws.DriveScope.Current.MountPoint is string mp && !string.Equals(Path.GetPathRoot(CurrentPath), Path.GetPathRoot(mp), StringComparison.OrdinalIgnoreCase) && !Directory.Exists(CurrentPath)))
        {
            CurrentPath = _ws.DriveScope.Current.MountPoint ?? "";
        }
        if (!_hasAnalyzedOnce && !string.IsNullOrWhiteSpace(CurrentPath))
            _ = AnalyzeAsync();
    }

    public void HandleNodeHover(TreemapNode? node) => HoveredNode = node;

    public void HandleNodeClick(TreemapNode node)
    {
        SelectedNode = node;
        if (node.IsSystem)
        {
            EnterSystemParts();
            return;
        }
        if (node.IsFolder && Directory.Exists(node.FullPath))
            DrillTo(node.FullPath);
    }

    public void HandleNodeAction(TreemapNode node, string action)
    {
        switch (action)
        {
            case "open":
                OpenPathInExplorer(node.FullPath, node.IsFolder);
                break;
            case "copy":
                Clipboard.SetText(node.FullPath);
                _ws.Toasts.Show("Copied path", node.FullPath, "ok");
                break;
            case "duplicates":
                _ws.Navigation.Navigate(AppPage.Duplicates);
                _ws.Messenger.Send(new DuplicatesJumpMessage(node.IsFolder ? node.FullPath : Path.GetDirectoryName(node.FullPath)));
                break;
            case "clean":
                var cleanPath = node.IsFolder ? node.FullPath : Path.GetDirectoryName(node.FullPath) ?? node.FullPath;
                _ws.PendingCleanerTargetFolder = cleanPath;
                _ws.Navigation.Navigate(AppPage.Cleaner, cleanPath);
                break;
            case "exclude":
                ExcludeFolderFromIndex(node);
                break;
        }
    }

    private void ExecuteActionOnDetail(string action)
    {
        var target = SelectedNode ?? HoveredNode ?? _currentFolderNode;
        if (target is null) return;
        HandleNodeAction(target, action);
    }

    private void ExcludeFolderFromIndex(TreemapNode node)
    {
        if (node.IsSystem) return;
        var name = Path.GetFileName(node.FullPath.TrimEnd('\\'));
        if (string.IsNullOrWhiteSpace(name)) return;

        var current = _ws.Settings.ExcludedFolders ?? FileCatalogueScanner.DefaultExcludedFolders;
        if (!current.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            var updated = current.Append(name).ToArray();
            var next = _ws.Settings with { ExcludedFolders = updated };
            if (_ws.SaveSettings(next, System.Windows.Application.Current?.MainWindow))
                _ws.Catalogue.SetExcludedFolders(updated);
        }

        _cachedUserNodes.RemoveAll(n => string.Equals(n.FullPath, node.FullPath, StringComparison.OrdinalIgnoreCase));
        if (ReferenceEquals(SelectedNode, node)) SelectedNode = null;
        if (ReferenceEquals(HoveredNode, node)) HoveredNode = null;
        ApplyFilterAndUpdateUi(triggerZoom: false);
        _ws.Toasts.Show("Excluded from index", $"{name} added to exclusions.", "ok");
    }

    private void OpenPathInExplorer(string path, bool isFolder)
    {
        try
        {
            var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var arg = isFolder ? $"\"{path}\"" : $"/select,\"{path}\"";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, arg) { UseShellExecute = false });
        }
        catch (Exception ex) { _ws.Toasts.Show("Explorer error", ex.Message, "error"); }
    }

    private void EnterSystemParts()
    {
        if (_cachedSystemNode?.SystemParts is not { Count: > 0 } parts) return;
        SystemParts.Clear();
        foreach (var p in parts) SystemParts.Add(p);
        IsShowingSystemParts = true;
        RebuildCrumbs();
    }

    public bool GoBackOrUp()
    {
        if (IsShowingSystemParts)
        {
            IsShowingSystemParts = false;
            RebuildCrumbs();
            ZoomNonce++;
            return true;
        }
        if (_backStack.Count > 0)
        {
            CurrentPath = _backStack.Pop();
            _ = AnalyzeAsync();
            return true;
        }
        if (string.IsNullOrWhiteSpace(CurrentPath)) return false;
        var parent = Directory.GetParent(CurrentPath.TrimEnd('\\'));
        if (parent is null) return false;
        CurrentPath = parent.FullName;
        _ = AnalyzeAsync();
        return true;
    }

    private void DrillTo(string path)
    {
        IsShowingSystemParts = false;
        if (!string.IsNullOrWhiteSpace(CurrentPath) && !string.Equals(CurrentPath, path, StringComparison.OrdinalIgnoreCase))
            _backStack.Push(CurrentPath);
        CurrentPath = path;
        _ = AnalyzeAsync();
    }

    private void RebuildCrumbs()
    {
        Crumbs.Clear();
        if (string.IsNullOrWhiteSpace(CurrentPath)) { CanGoUp = false; return; }
        var normalized = CurrentPath.TrimEnd('\\');
        var parts = normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var built = "";
        for (int i = 0; i < parts.Length; i++)
        {
            built = i == 0 ? parts[0] + "\\" : Path.Combine(built, parts[i]);
            Crumbs.Add(new(parts[i], built, i == parts.Length - 1 && !IsShowingSystemParts));
        }
        if (IsShowingSystemParts)
            Crumbs.Add(new("System", built, true, IsSystemCrumb: true));

        CanGoUp = parts.Length > 1 || IsShowingSystemParts || _backStack.Count > 0;
    }

    private async Task AnalyzeAsync()
    {
        IsShowingSystemParts = false;
        HighlightedCategory = null;
        SelectedNode = null;
        HoveredNode = null;
        RebuildCrumbs();
        IsLoading = true;
        ErrorMessage = null;

        try
        {
            _ws.Progress.Report(new OperationProgress("analyzer", AppPage.Analyzer, "Analyzing storage usage…"), force: true);
            var target = CurrentPath;
            if (!string.IsNullOrWhiteSpace(target) && Directory.Exists(target))
            {
                var driveRoot = Path.GetPathRoot(target);
                if (driveRoot is not null)
                {
                    var di = new DriveInfo(driveRoot);
                    if (di.IsReady)
                    {
                        _driveTotalSize = di.TotalSize;
                        _driveFreeSize = di.AvailableFreeSpace;
                        _driveUsedSize = Math.Max(1, di.TotalSize - di.AvailableFreeSpace);
                        (KpiUsedValue, KpiUsedUnit) = SizeFormatter.Split(_driveUsedSize);
                        DriveUsageSummary = $"Used {SizeFormatter.Format(_driveUsedSize)} · Free {SizeFormatter.Format(_driveFreeSize)}";
                        Subtitle = $"Where {SizeFormatter.Format(_driveUsedSize)} of used space on {driveRoot.TrimEnd('\\')} is going.";
                    }
                }

                var driveId = _ws.DriveScope.Current.DriveId;
                var weeklyBaseline = driveId is Guid gid
                    ? await _ws.StateStore.LoadWeeklyFolderBaselineAsync(gid)
                    : new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                var dupByFolder = BuildDuplicateLookup(target);
                var excludedSet = new HashSet<string>(_ws.Settings.ExcludedFolders ?? [], StringComparer.OrdinalIgnoreCase);

                var snapshot = await Task.Run(() =>
                    ScanDirectorySnapshot(target, _driveTotalSize, weeklyBaseline, dupByFolder, excludedSet));

                _cachedUserNodes = snapshot.UserNodes;
                _cachedSystemNode = snapshot.SystemNode;
                _cachedAllTopFiles = snapshot.AllTopFiles;
                _currentFolderNode = snapshot.CurrentFolderNode;
                _hasAnalyzedOnce = true;

                // Persist snapshot baseline for weekly delta tracking (at most once/hour)
                if (driveId is Guid saveGid && snapshot.UserNodes.Count > 0)
                {
                    var toSave = snapshot.UserNodes
                        .Where(n => n.IsFolder)
                        .Take(30)
                        .Select(n => (n.FullPath, n.Bytes))
                        .ToList();
                    _ = _ws.StateStore.SaveFolderSnapshotIfStaleAsync(saveGid, toSave, TimeSpan.FromHours(1));
                }

                ApplyFilterAndUpdateUi(triggerZoom: true);
            }
            else
            {
                _ws.DriveScope.EnsureSingleDriveSelected();
                var scope = _ws.DriveScope.Current;
                var analysis = await _ws.Catalogue.AnalyzeStorageAsync(scope.DriveId, scope.VolumeKey, ShowSystemFiles, CancellationToken.None);
                var folders = analysis?.TopFolders ?? [];
                var total = Math.Max(1, folders.Sum(f => f.TotalBytes));
                _driveTotalSize = total;
                _driveUsedSize = folders.Sum(f => f.TotalBytes);
                _driveFreeSize = 0;
                (KpiUsedValue, KpiUsedUnit) = SizeFormatter.Split(_driveUsedSize);
                DriveUsageSummary = scope.IsAll
                    ? $"Indexed total {SizeFormatter.Format(_driveUsedSize)} (no single drive selected)"
                    : $"Offline catalogue snapshot · {SizeFormatter.Format(_driveUsedSize)} indexed";
                Subtitle = scope.IsAll
                    ? "Connect or select a single drive to inspect live disk usage."
                    : $"Showing saved catalogue for {scope.Label} (currently offline).";
                _cachedUserNodes = folders.Select(f =>
                {
                    var pct = f.TotalBytes * 100.0 / total;
                    return new TreemapNode(f.Name, f.RelativePath, f.RelativePath, f.TotalBytes, f.FileCount, 0,
                        pct, pct, "Mixed", 0, true, false, DateTimeOffset.UtcNow, 0, 0, 0, 0, []);
                }).ToList();
                _cachedSystemNode = null;
                _cachedAllTopFiles = (analysis?.LargestFiles ?? []).Take(20).Select(lf =>
                {
                    var cat = AnalyzerCategoryPalette.ClassifyFile(lf.Entry.Name);
                    if (cat == "Other") cat = "Mixed";
                    var isSys = SystemFileFilter.IsExcludedEntry(lf.Entry.Name, lf.Entry.RelativePath, CatalogueItemKind.File);
                    return new LargestFileItem(lf.Entry.Name, lf.Entry.ParentPath, DriveRowViewModel.Format(lf.Entry.Size),
                        lf.Entry.RelativePath, AnalyzerCategoryPalette.GetIconKey(cat, false, isSys), cat, isSys);
                }).ToList();
                _hasAnalyzedOnce = true;
                ApplyFilterAndUpdateUi(triggerZoom: true);
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            _ws.Progress.Complete("analyzer");
            IsLoading = false;
        }
    }

    private void ApplyFilterAndUpdateUi(bool triggerZoom)
    {
        var nodes = new List<TreemapNode>(_cachedUserNodes);
        if (ShowSystemFiles && _cachedSystemNode is not null && _cachedSystemNode.Bytes > 0)
            nodes.Add(_cachedSystemNode);

        nodes = nodes.OrderByDescending(n => n.Bytes).ToList();
        var visibleTotal = nodes.Sum(n => n.Bytes);
        (KpiFolderValue, KpiFolderUnit) = SizeFormatter.Split(visibleTotal);

        if (!ShowSystemFiles && _cachedSystemNode is { Bytes: > 0 } sys)
        {
            SystemHiddenText = $"System {SizeFormatter.Format(sys.Bytes)} hidden";
            HasHiddenSystemBytes = true;
        }
        else
        {
            SystemHiddenText = "";
            HasHiddenSystemBytes = false;
        }

        TreemapNodes = nodes;

        LargestFiles.Clear();
        foreach (var f in _cachedAllTopFiles)
        {
            if (!ShowSystemFiles && f.IsSystem) continue;
            LargestFiles.Add(f);
            if (LargestFiles.Count >= 15) break;
        }

        RebuildTypeBreakdown();
        RefreshDetailsPanel();
        if (triggerZoom) ZoomNonce++;
    }

    private void RebuildTypeBreakdown()
    {
        var agg = new Dictionary<string, (long Bytes, long Files)>(StringComparer.OrdinalIgnoreCase);
        long grandBytes = 0;

        foreach (var node in _cachedUserNodes)
        {
            grandBytes += node.Bytes;
            foreach (var mix in node.TypeMix)
            {
                var cur = agg.GetValueOrDefault(mix.Category);
                agg[mix.Category] = (cur.Bytes + mix.Bytes, cur.Files + mix.FileCount);
            }
        }
        if (ShowSystemFiles && _cachedSystemNode is { Bytes: > 0 } sys)
        {
            grandBytes += sys.Bytes;
            agg["System"] = (sys.Bytes, sys.FileCount);
        }

        FolderTypeSegments.Clear();
        TypeBreakdownRows.Clear();
        if (grandBytes <= 0) return;

        var ordered = agg.Where(kv => kv.Value.Bytes > 0)
            .OrderByDescending(kv => kv.Value.Bytes)
            .ToList();

        foreach (var (cat, stats) in ordered)
        {
            var share = stats.Bytes / (double)grandBytes;
            var color = AnalyzerCategoryPalette.GetColor(cat);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            FolderTypeSegments.Add(new(AnalyzerCategoryPalette.GetDisplayLabel(cat), share, brush));
            var highlighted = string.Equals(HighlightedCategory, cat, StringComparison.OrdinalIgnoreCase);
            TypeBreakdownRows.Add(new(
                cat,
                AnalyzerCategoryPalette.GetDisplayLabel(cat),
                SizeFormatter.Format(stats.Bytes),
                $"{stats.Files:N0} file{(stats.Files == 1 ? "" : "s")}",
                $"{share * 100:F1}%",
                share,
                brush,
                highlighted));
        }
    }

    private void RefreshDetailsPanel()
    {
        var target = HoveredNode ?? SelectedNode ?? _currentFolderNode;
        DetailScopeTag = HoveredNode is not null ? "Hovered"
            : SelectedNode is not null ? "Selected"
            : "Current folder";

        if (target is null)
        {
            DetailName = string.IsNullOrWhiteSpace(CurrentPath) ? "—" : Path.GetFileName(CurrentPath.TrimEnd('\\'));
            if (string.IsNullOrEmpty(DetailName)) DetailName = CurrentPath;
            DetailCategory = "Mixed";
            DetailIconKey = "IconFolder";
            DetailPath = CurrentPath;
            DetailSize = "0 B";
            DetailDrivePercent = "0.0%";
            DetailCounts = "0 files · 0 folders";
            DetailLastModified = "—";
            DetailWeeklyChange = "No change recorded";
            DetailWeeklyTone = "neutral";
            DetailDuplicates = "None detected";
            DetailOldFiles = "0 files (0 B)";
            CanActOnDetail = false;
            return;
        }

        DetailName = target.Name;
        DetailCategory = AnalyzerCategoryPalette.GetDisplayLabel(target.Category);
        DetailIconKey = AnalyzerCategoryPalette.GetIconKey(target.Category, target.IsFolder, target.IsSystem);
        DetailPath = target.IsSystem ? "Protected Windows system & recovery areas" : target.FullPath;
        DetailSize = SizeFormatter.Format(target.Bytes);
        DetailDrivePercent = $"{target.DrivePercent:F1}% of drive";
        DetailCounts = target.IsSystem
            ? $"{target.SystemParts?.Count ?? 0} system components"
            : target.IsFolder
                ? $"{target.FileCount:N0} files · {target.FolderCount:N0} folders"
                : "1 file";

        var ageDays = (DateTimeOffset.UtcNow - target.LastModified).TotalDays;
        var ageText = ageDays >= 365 ? $" · {(int)(ageDays / 365)} yr{((int)(ageDays / 365) == 1 ? "" : "s")} ago"
            : ageDays >= 30 ? $" · {(int)(ageDays / 30)} mo ago"
            : ageDays >= 1 ? $" · {(int)ageDays} d ago" : " · today";
        DetailLastModified = target.LastModified == default ? "—" : $"{target.LastModified.LocalDateTime:d MMM yyyy}{ageText}";

        if (Math.Abs(target.WeeklyDeltaBytes) >= 1024 * 1024)
        {
            var pos = target.WeeklyDeltaBytes > 0;
            DetailWeeklyChange = $"{(pos ? "+" : "−")}{SizeFormatter.Format(Math.Abs(target.WeeklyDeltaBytes))} this week";
            DetailWeeklyTone = pos ? "danger" : "ok";
        }
        else
        {
            DetailWeeklyChange = "No change recorded";
            DetailWeeklyTone = "neutral";
        }

        DetailDuplicates = target.DuplicateBytes > 0
            ? $"{SizeFormatter.Format(target.DuplicateBytes)} reclaimable"
            : "None detected";
        DetailOldFiles = target.OldFilesCount > 0
            ? $"{target.OldFilesCount:N0} files · {SizeFormatter.Format(target.OldFilesBytes)}"
            : "None (> 1 yr)";
        CanActOnDetail = !target.IsSystem;
    }

    public override void OnNavigatedFrom()
    {
        base.OnNavigatedFrom();
        if (string.Equals(_ws.Settings.PerformanceMode, "Low", StringComparison.OrdinalIgnoreCase))
        {
            _cachedUserNodes.Clear();
            _cachedAllTopFiles.Clear();
            _cachedSystemNode = null;
            _hasAnalyzedOnce = false;
        }
    }

    public override void OnEvictedFromCache()
    {
        _ws.Messenger.UnregisterAll(this);
        _cachedUserNodes.Clear();
        _cachedAllTopFiles.Clear();
        _cachedSystemNode = null;
        TreemapNodes = [];
        LargestFiles.Clear();
        SystemParts.Clear();
        base.OnEvictedFromCache();
    }

    private Dictionary<string, long> BuildDuplicateLookup(string root)
    {
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var grp in _ws.Duplicates.Groups)
        {
            foreach (var file in grp.SourceFiles.Skip(1))
            {
                var full = Path.Combine(file.MountPoint, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                var rel = Path.GetRelativePath(root, full);
                var topSeg = rel.Split('\\', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(topSeg))
                {
                    var key = Path.Combine(root, topSeg);
                    map[key] = map.GetValueOrDefault(key) + grp.Size;
                }
            }
        }
        return map;
    }

    private sealed record ScanSnapshotResult(
        List<TreemapNode> UserNodes,
        TreemapNode? SystemNode,
        List<LargestFileItem> AllTopFiles,
        TreemapNode CurrentFolderNode);

    private static ScanSnapshotResult ScanDirectorySnapshot(
        string root,
        long driveTotalBytes,
        IReadOnlyDictionary<string, long> weeklyBaseline,
        IReadOnlyDictionary<string, long> dupByFolder,
        IReadOnlySet<string> excludedNames)
    {
        var userNodes = new List<TreemapNode>();
        var systemParts = new List<SystemPartEntry>();
        var allFiles = new List<(string Name, string Folder, long Bytes, string FullPath, bool IsSystem)>();
        var isDriveRoot = string.Equals(Path.GetPathRoot(root)?.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

        long totalBytes = 0;
        long totalFilesCount = 0;
        long totalFoldersCount = 0;
        long totalOldCount = 0;
        long totalOldBytes = 0;
        var rootCatBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var rootCatFiles = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var oldCutoff = DateTimeOffset.UtcNow.AddDays(-365);

        // 1. Collect System files & protected OS areas when at drive root (or matching system names)
        long recycleBytes = 0;
        long sviMeasuredBytes = 0;
        if (isDriveRoot)
        {
            foreach (var sysFile in new[] { "pagefile.sys", "hiberfil.sys", "swapfile.sys", "DumpStack.log.tmp" })
            {
                var p = Path.Combine(root, sysFile);
                try
                {
                    var fi = new FileInfo(p);
                    if (fi.Exists && fi.Length > 0)
                    {
                        var desc = sysFile.ToLowerInvariant() switch
                        {
                            "pagefile.sys" => "Windows virtual memory paging file",
                            "hiberfil.sys" => "Windows hibernation state file",
                            "swapfile.sys" => "Modern app swap memory file",
                            _ => "Windows crash/dump log"
                        };
                        systemParts.Add(new(sysFile, desc, p, fi.Length, "IconLock"));
                        allFiles.Add((sysFile, root, fi.Length, p, true));
                    }
                }
                catch { }
            }

            // Recycle Bin via Shell API
            recycleBytes = QueryRecycleBinSize(root);
            if (recycleBytes > 0)
                systemParts.Add(new("$Recycle.Bin", "Deleted items waiting in Recycle Bin", Path.Combine(root, "$Recycle.Bin"), recycleBytes, "IconTrash"));

            // System Volume Information + Shadow Copies
            var sviPath = Path.Combine(root, "System Volume Information");
            sviMeasuredBytes = TrySumProtectedFolder(sviPath);
            var shadowBytes = QueryShadowStorageUsedBytes(root);
            if (shadowBytes > 0)
            {
                systemParts.Add(new("Shadow copies", "System Restore & Volume Shadow Copy snapshots", sviPath, shadowBytes, "IconClock"));
                if (sviMeasuredBytes > shadowBytes)
                    systemParts.Add(new("System Volume Information", "NTFS metadata & search/tracking stores", sviPath, sviMeasuredBytes - shadowBytes, "IconLock"));
            }
            else if (sviMeasuredBytes > 0)
            {
                systemParts.Add(new("System Volume Information", "System Restore points, VSS & NTFS metadata", sviPath, sviMeasuredBytes, "IconLock"));
            }
        }

        // 2. Enumerate folders in current directory
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                try
                {
                    var name = Path.GetFileName(dir);
                    if (IsSystemDirectoryName(name))
                    {
                        if (!isDriveRoot)
                        {
                            var sysFolderBytes = TrySumProtectedFolder(dir);
                            if (sysFolderBytes > 0)
                                systemParts.Add(new(name, "Protected system folder", dir, sysFolderBytes, "IconLock"));
                        }
                        continue;
                    }

                    var attrs = File.GetAttributes(dir);
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue;

                    var stats = SumFolderFast(dir, allFiles, oldCutoff, maxFiles: 250_000);
                    if (stats.Bytes <= 0) continue;

                    totalBytes += stats.Bytes;
                    totalFilesCount += stats.FileCount;
                    totalFoldersCount += 1 + stats.FolderCount;
                    totalOldCount += stats.OldFilesCount;
                    totalOldBytes += stats.OldFilesBytes;

                    foreach (var kv in stats.CatBytes)
                        rootCatBytes[kv.Key] = rootCatBytes.GetValueOrDefault(kv.Key) + kv.Value;
                    foreach (var kv in stats.CatFiles)
                        rootCatFiles[kv.Key] = rootCatFiles.GetValueOrDefault(kv.Key) + kv.Value;

                    var (domCat, domShare) = AnalyzerCategoryPalette.ResolveDominant(stats.CatBytes, stats.Bytes);
                    var mix = BuildMix(stats.CatBytes, stats.CatFiles, stats.Bytes);
                    var drivePct = driveTotalBytes > 0 ? stats.Bytes * 100.0 / driveTotalBytes : 0;
                    var delta = weeklyBaseline.TryGetValue(dir, out var oldBytes) ? stats.Bytes - oldBytes : 0;
                    var dup = dupByFolder.GetValueOrDefault(dir);

                    userNodes.Add(new TreemapNode(
                        name, dir, name, stats.Bytes, stats.FileCount, stats.FolderCount,
                        drivePct, 0, domCat, domShare, true, false,
                        stats.LatestWrite, delta, dup, stats.OldFilesCount, stats.OldFilesBytes, mix));
                }
                catch { }
            }

            // 3. Direct files in current directory
            foreach (var file in Directory.EnumerateFiles(root))
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (IsSystemFileName(fi.Name))
                    {
                        if (!isDriveRoot)
                            systemParts.Add(new(fi.Name, "System file", file, fi.Length, "IconLock"));
                        allFiles.Add((fi.Name, Path.GetFileName(root.TrimEnd('\\')), fi.Length, file, true));
                        continue;
                    }
                    if (fi.Length <= 0) continue;

                    var rawCat = AnalyzerCategoryPalette.ClassifyFile(fi.Name);
                    var cat = rawCat == "Other" ? "Mixed" : rawCat;
                    var isOld = fi.LastWriteTimeUtc < oldCutoff;
                    totalBytes += fi.Length;
                    totalFilesCount++;
                    if (isOld) { totalOldCount++; totalOldBytes += fi.Length; }

                    rootCatBytes[cat] = rootCatBytes.GetValueOrDefault(cat) + fi.Length;
                    rootCatFiles[cat] = rootCatFiles.GetValueOrDefault(cat) + 1;

                    var drivePct = driveTotalBytes > 0 ? fi.Length * 100.0 / driveTotalBytes : 0;
                    allFiles.Add((fi.Name, Path.GetFileName(root.TrimEnd('\\')), fi.Length, file,
                        SystemFileFilter.IsExcludedEntry(fi.Name, file, CatalogueItemKind.File)));

                    var mix = new List<CategoryMixEntry> { new(cat, fi.Length, 1, 1.0) };
                    userNodes.Add(new TreemapNode(
                        fi.Name, file, fi.Name, fi.Length, 1, 0,
                        drivePct, 0, cat, 1.0, false, false,
                        fi.LastWriteTimeUtc, 0, 0, isOld ? 1 : 0, isOld ? fi.Length : 0, mix));
                }
                catch { }
            }
        }
        catch { }

        // Normalize parent percentages
        var visibleSum = Math.Max(1, userNodes.Sum(n => n.Bytes));
        userNodes = userNodes
            .OrderByDescending(n => n.Bytes)
            .Take(30)
            .Select(n => n with { ParentPercent = n.Bytes * 100.0 / visibleSum })
            .ToList();

        TreemapNode? systemNode = null;
        var sysTotal = systemParts.Sum(p => p.Bytes);
        if (sysTotal > 0)
        {
            var sysMix = new List<CategoryMixEntry> { new("System", sysTotal, systemParts.Count, 1.0) };
            systemNode = new TreemapNode(
                "System",
                Path.Combine(root, "System"),
                "System",
                sysTotal,
                systemParts.Count,
                0,
                driveTotalBytes > 0 ? sysTotal * 100.0 / driveTotalBytes : 0,
                0,
                "System",
                1.0,
                false,
                true,
                DateTimeOffset.UtcNow,
                0,
                0,
                0,
                0,
                sysMix,
                systemParts.OrderByDescending(p => p.Bytes).ToList());
        }

        var topFiles = allFiles
            .OrderByDescending(f => f.Bytes)
            .Take(40)
            .Select(f =>
            {
                var cat = AnalyzerCategoryPalette.ClassifyFile(f.Name);
                if (cat == "Other") cat = "Mixed";
                return new LargestFileItem(f.Name, f.Folder, SizeFormatter.Format(f.Bytes), f.FullPath,
                    AnalyzerCategoryPalette.GetIconKey(cat, false, f.IsSystem), cat, f.IsSystem);
            })
            .ToList();

        var (curDom, curShare) = AnalyzerCategoryPalette.ResolveDominant(rootCatBytes, totalBytes);
        var curMix = BuildMix(rootCatBytes, rootCatFiles, totalBytes);
        var curDelta = weeklyBaseline.TryGetValue(root, out var oldRootBytes) ? totalBytes - oldRootBytes : 0;
        var curDup = dupByFolder.Values.Sum();
        var currentFolderNode = new TreemapNode(
            string.IsNullOrEmpty(Path.GetFileName(root.TrimEnd('\\'))) ? root : Path.GetFileName(root.TrimEnd('\\')),
            root, root, totalBytes, totalFilesCount, totalFoldersCount,
            driveTotalBytes > 0 ? totalBytes * 100.0 / driveTotalBytes : 0,
            100.0, curDom, curShare, true, false,
            DateTimeOffset.UtcNow, curDelta, curDup, (int)totalOldCount, totalOldBytes, curMix);

        return new(userNodes, systemNode, topFiles, currentFolderNode);
    }

    private sealed record FolderSumResult(
        long Bytes,
        long FileCount,
        long FolderCount,
        DateTimeOffset LatestWrite,
        int OldFilesCount,
        long OldFilesBytes,
        Dictionary<string, long> CatBytes,
        Dictionary<string, long> CatFiles);

    private static FolderSumResult SumFolderFast(
        string dir,
        List<(string Name, string Folder, long Bytes, string FullPath, bool IsSystem)> topFiles,
        DateTimeOffset oldCutoff,
        int maxFiles)
    {
        long bytes = 0, fileCount = 0, folderCount = 0, oldBytes = 0;
        int oldCount = 0;
        DateTimeOffset latest = DateTimeOffset.MinValue;
        var catBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var catFiles = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var opts = new System.IO.EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            var enumerable = new FileSystemEnumerable<bool>(
                dir,
                (ref FileSystemEntry entry) =>
                {
                    if (entry.IsDirectory)
                    {
                        folderCount++;
                        return false;
                    }

                    var len = Math.Max(0, entry.Length);
                    bytes += len;
                    fileCount++;
                    var mod = entry.LastWriteTimeUtc;
                    if (mod > latest) latest = mod;
                    if (mod < oldCutoff) { oldCount++; oldBytes += len; }

                    var name = entry.FileName.ToString();
                    var rawCat = AnalyzerCategoryPalette.ClassifyFile(name);
                    var cat = rawCat == "Other" ? "Mixed" : rawCat;
                    catBytes[cat] = catBytes.GetValueOrDefault(cat) + len;
                    catFiles[cat] = catFiles.GetValueOrDefault(cat) + 1;

                    if (len > 2_000_000)
                    {
                        var full = entry.ToFullPath();
                        var folder = Path.GetFileName(entry.Directory.ToString());
                        var isSys = IsSystemFileName(name) || SystemFileFilter.IsExcludedEntry(name, full, CatalogueItemKind.File);
                        topFiles.Add((name, folder, len, full, isSys));
                    }
                    return true;
                },
                opts)
            {
                ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                    var name = entry.FileName.ToString();
                    return !SystemFileFilter.IsWindowsSystemExcludedFolderName(name);
                }
            };

            foreach (var _ in enumerable)
            {
                if (fileCount >= maxFiles) break;
            }
        }
        catch { }

        return new(bytes, fileCount, folderCount, latest == DateTimeOffset.MinValue ? DateTimeOffset.UtcNow : latest,
            oldCount, oldBytes, catBytes, catFiles);
    }

    private static List<CategoryMixEntry> BuildMix(
        IReadOnlyDictionary<string, long> catBytes,
        IReadOnlyDictionary<string, long> catFiles,
        long totalBytes)
    {
        if (totalBytes <= 0) return [];
        return catBytes
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .Select(kv => new CategoryMixEntry(kv.Key, kv.Value, catFiles.GetValueOrDefault(kv.Key), kv.Value / (double)totalBytes))
            .ToList();
    }

    private static bool IsSystemDirectoryName(string name) =>
        SystemFileFilter.IsProtectedFolderName(name);

    private static bool IsSystemFileName(string name) =>
        name.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("DumpStack.log.tmp", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("DumpStack.log", StringComparison.OrdinalIgnoreCase);

    private static long TrySumProtectedFolder(string path)
    {
        if (!Directory.Exists(path)) return 0;
        long sum = 0;
        var stack = new Stack<string>();
        stack.Push(path);
        var count = 0;
        while (stack.Count > 0 && count < 4000)
        {
            var cur = stack.Pop();
            try
            {
                foreach (var f in Directory.EnumerateFiles(cur))
                {
                    try { sum += new FileInfo(f).Length; count++; }
                    catch { }
                }
                foreach (var d in Directory.EnumerateDirectories(cur))
                    stack.Push(d);
            }
            catch { }
        }
        return sum;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ShQueryRbInfo
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string pszRootPath, ref ShQueryRbInfo pSHQueryRBInfo);

    private static long QueryRecycleBinSize(string rootPath)
    {
        try
        {
            var info = new ShQueryRbInfo { cbSize = Marshal.SizeOf<ShQueryRbInfo>() };
            return SHQueryRecycleBinW(rootPath, ref info) == 0 ? Math.Max(0, info.i64Size) : 0;
        }
        catch { return 0; }
    }

    private static long QueryShadowStorageUsedBytes(string driveRoot)
    {
        try
        {
            var letter = driveRoot.TrimEnd('\\');
            using var searcher = new ManagementObjectSearcher("SELECT Volume, UsedSpace FROM Win32_ShadowStorage");
            long total = 0;
            foreach (var obj in searcher.Get())
            {
                var volRef = obj["Volume"]?.ToString() ?? "";
                // Best-effort aggregate if single volume or matching drive
                if (volRef.Contains("Win32_Volume", StringComparison.OrdinalIgnoreCase) &&
                    obj["UsedSpace"] is not null &&
                    long.TryParse(obj["UsedSpace"].ToString(), out var used))
                {
                    total += used;
                }
            }
            return total;
        }
        catch { return 0; }
    }

    private void ExportReport()
    {
        if (TreemapNodes.Count == 0) return;
        var target = _ws.SaveFileCallback?.Invoke($"storage-report-{DateTime.Now:yyyyMMdd-HHmm}.csv");
        if (string.IsNullOrWhiteSpace(target)) return;
        try
        {
            var lines = new List<string> { "Name,Path,Bytes,DrivePercent,Files,Category,WeeklyDeltaBytes" };
            lines.AddRange(TreemapNodes.Select(n =>
                $"\"{n.Name}\",\"{n.FullPath}\",{n.Bytes},{n.DrivePercent:F2},{n.FileCount},{n.Category},{n.WeeklyDeltaBytes}"));
            File.WriteAllLines(target, lines);
            _ws.Toasts.Show("Report exported", Path.GetFileName(target), "ok");
        }
        catch (Exception ex) { _ws.Toasts.Show("Export failed", ex.Message, "error"); }
    }
}
