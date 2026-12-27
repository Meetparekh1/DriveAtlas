using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Desktop.Controls;
using SmartDiskHub.Desktop.Converters;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;

namespace SmartDiskHub.Desktop.ViewModels;

public sealed record FileTypeStatRow(string Label, long Count, Brush DotBrush);
public sealed record WeeklyDeltaRow(string Folder, double Ratio, string DeltaText, bool IsPositive);

public sealed partial class DrivesViewModel : PageViewModelBase
{
    private readonly AppWorkspace _ws;

    public override AppPage Page => AppPage.Drives;
    public override string PageTitle => "Drives & Storage";
    public override bool RequiresSingleDrive => true;

    [ObservableProperty] private string _selectedFilter = "All";
    [ObservableProperty] private string _summaryText = "";
    [ObservableProperty] private string _kpiCapacityValue = "0";
    [ObservableProperty] private string _kpiCapacityUnit = "GB";
    [ObservableProperty] private string _kpiFreeValue = "0";
    [ObservableProperty] private string _kpiFreeUnit = "GB";
    [ObservableProperty] private string _kpiIndexed = "0";

    [ObservableProperty] private int _allCount;
    [ObservableProperty] private int _catalogueCount;

    [ObservableProperty] private DriveRowViewModel? _selectedDrive;
    [ObservableProperty] private string _driveTitle = "No drive selected";
    [ObservableProperty] private string _driveLetter = "";
    [ObservableProperty] private string _driveFreeValue = "0";
    [ObservableProperty] private string _driveFreeUnit = "GB";
    [ObservableProperty] private string _driveFreeSub = "";
    [ObservableProperty] private bool _isPrimary;
    [ObservableProperty] private string _driveBusTag = "NVMe / SATA";
    [ObservableProperty] private string _driveStatusTag = "Connected";

    [ObservableProperty] private string _sysBytesText = "0 B";
    [ObservableProperty] private string _userBytesText = "0 B";
    [ObservableProperty] private string _dupBytesText = "0 B";
    [ObservableProperty] private string _otherBytesText = "0 B";
    [ObservableProperty] private string _freeBytesText = "0 B";

    [ObservableProperty] private string _healthText = "—";
    [ObservableProperty] private string _tempText = "—";
    [ObservableProperty] private string _readSpeedText = "—";
    [ObservableProperty] private string _writeSpeedText = "—";

    [ObservableProperty] private string _indexedFilesText = "0";
    [ObservableProperty] private string _indexedSubText = "Not yet indexed";
    [ObservableProperty] private string _lastIndexedText = "Never";
    [ObservableProperty] private string _excludedErrorsText = "0 · 0";
    [ObservableProperty] private string _indexHealthText = "100%";

    [ObservableProperty] private string _weeklyNetText = "No history yet";
    [ObservableProperty] private bool _hasWeeklyDeltas;
    [ObservableProperty] private string _suggestedSummary = "";
    [ObservableProperty] private string _dupSuggestDetail = "Scan to find duplicate files";
    [ObservableProperty] private string _healthSuggestDetail = "Check SMART endurance & temp";
    [ObservableProperty] private string _cleanerSuggestDetail = "Find temp & cache files";

    [ObservableProperty] private bool _isIndexing;
    [ObservableProperty] private string _indexProgressText = "";
    [ObservableProperty] private double _indexProgressPercent;
    [ObservableProperty] private bool _hasDrives;

    public ObservableCollection<DriveRowViewModel> FilteredDrives { get; } = [];
    public ObservableCollection<SegmentedBarItem> CapacitySegments { get; } = [];
    public ObservableCollection<SegmentedBarItem> FileTypeSegments { get; } = [];
    public ObservableCollection<FileTypeStatRow> FileTypeRows { get; } = [];
    public ObservableCollection<WeeklyDeltaRow> WeeklyDeltas { get; } = [];

    public IRelayCommand<string> SetFilterCommand { get; }
    public IRelayCommand<DriveRowViewModel> SelectDriveCommand { get; }
    public IRelayCommand RefreshCommand { get; }
    public IRelayCommand UpdateIndexCommand { get; }
    public IRelayCommand BrowseDriveCommand { get; }
    public IRelayCommand ManageDriveCommand { get; }
    public IRelayCommand AssociateDriveCommand { get; }
    public IRelayCommand CancelIndexCommand { get; }
    public IRelayCommand OpenExclusionsCommand { get; }
    public IRelayCommand OpenAnalyzerCommand { get; }
    public IRelayCommand OpenDuplicatesCommand { get; }
    public IRelayCommand OpenHealthCommand { get; }
    public IRelayCommand OpenCleanerCommand { get; }

    public DrivesViewModel(AppWorkspace ws)
    {
        _ws = ws;
        RefreshCommand = new RelayCommand(() => { if (_ws.Catalogue.RefreshCommand.CanExecute(null)) _ws.Catalogue.RefreshCommand.Execute(null); });
        SetFilterCommand = new RelayCommand<string>(f => { if (!string.IsNullOrWhiteSpace(f)) { SelectedFilter = f; RebuildList(); } });
        SelectDriveCommand = new RelayCommand<DriveRowViewModel>(d => { if (d is not null) { SelectedDrive = d; RebuildSelectedDrive(); } });
        UpdateIndexCommand = new RelayCommand(() => { if (SelectedDrive is not null) _ws.IndexDriveCallback?.Invoke(SelectedDrive); });
        BrowseDriveCommand = new RelayCommand(() =>
        {
            if (SelectedDrive is null) return;
            var vol = _ws.Catalogue.BrowseVolumes.FirstOrDefault(v => v.Volume.DriveId == SelectedDrive.Source.Saved?.Id);
            var param = vol is not null ? $"browse:{vol.Volume.DriveId}:{vol.Volume.VolumeKey}" : null;
            _ws.Navigation.Navigate(AppPage.Search, param);
        });
        ManageDriveCommand = new RelayCommand(() => { if (SelectedDrive is not null) _ws.ManageDriveCallback?.Invoke(SelectedDrive); });
        AssociateDriveCommand = new RelayCommand(() => { if (SelectedDrive is not null) _ws.AssociateDriveCallback?.Invoke(SelectedDrive); });
        CancelIndexCommand = new RelayCommand(() => _ws.Catalogue.CancelIndexCommand.Execute(null));
        OpenExclusionsCommand = new RelayCommand(() =>
        {
            _ws.Navigation.Navigate(AppPage.Settings);
            _ws.Messenger.Send(new SettingsTabMessage("Scanning"));
        });
        OpenAnalyzerCommand = new RelayCommand(() => _ws.Navigation.Navigate(AppPage.Analyzer));
        OpenDuplicatesCommand = new RelayCommand(() => _ws.Navigation.Navigate(AppPage.Duplicates));
        OpenHealthCommand = new RelayCommand(() => _ws.Navigation.Navigate(AppPage.Health));
        OpenCleanerCommand = new RelayCommand(() => _ws.Navigation.Navigate(AppPage.Cleaner));

        TopBarActions.Add(new("Refresh", "IconRefresh", RefreshCommand, IsPrimary: true));

        _ws.Messenger.Register<DrivesViewModel, DrivesUpdatedMessage>(this, (r, _) => r.RebuildList());
        _ws.Messenger.Register<DrivesViewModel, HealthUpdatedMessage>(this, (r, _) => r.RebuildSelectedDrive());
        _ws.Messenger.Register<DrivesViewModel, DriveScopeChangedMessage>(this, (r, msg) =>
        {
            if (msg.DriveId is Guid id)
            {
                var match = r._ws.Catalogue.Rows.FirstOrDefault(x => x.Source.Saved?.Id == id);
                if (match is not null) { r.SelectedDrive = match; r.RebuildSelectedDrive(); }
            }
        });

        _ws.Catalogue.PropertyChanged += OnCataloguePropertyChanged;

        RebuildList();
    }

    private void OnCataloguePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DriveCatalogueService.Busy) or nameof(DriveCatalogueService.Status))
        {
            IsIndexing = _ws.Catalogue.Busy;
            IndexProgressText = _ws.Catalogue.Status;
        }
    }

    public override void OnEvictedFromCache()
    {
        _ws.Catalogue.PropertyChanged -= OnCataloguePropertyChanged;
        _ws.Messenger.UnregisterAll(this);
        base.OnEvictedFromCache();
    }

    public override void OnNavigatedTo(string? parameter = null) => RebuildList();

    private void RebuildList()
    {
        var all = _ws.Catalogue.Rows.ToList();
        HasDrives = all.Count > 0;
        AllCount = all.Count;
        var internalCount = all.Count(d => d.Online && d.Source.Disk.Connection == SmartDiskHub.Domain.ConnectionKind.Internal);
        var usbCount = all.Count(d => d.Online && d.Source.Disk.Connection == SmartDiskHub.Domain.ConnectionKind.External);
        CatalogueCount = all.Count(d => !d.Online);

        SummaryText = $"{all.Count} drives · {internalCount} internal, {usbCount} USB, {CatalogueCount} saved offline catalogue";

        long totalCap = 0, totalFree = 0;
        foreach (var d in all)
        {
            var c = d.Source.Disk.Volumes.Sum(v => Math.Max(0, v.Capacity));
            totalCap += c > 0 ? c : d.Source.Disk.Capacity;
            totalFree += d.Source.Disk.Volumes.Sum(v => Math.Max(0, v.FreeSpace));
        }
        (KpiCapacityValue, KpiCapacityUnit) = SizeFormatter.Split(totalCap);
        (KpiFreeValue, KpiFreeUnit) = SizeFormatter.Split(totalFree);
        KpiIndexed = _ws.Catalogue.BrowseVolumes.Sum(v => v.Volume.EntryCount).ToString("N0");

        FilteredDrives.Clear();
        IEnumerable<DriveRowViewModel> filtered = SelectedFilter switch
        {
            "Internal NVMe" => all.Where(d => d.Online && d.Source.Disk.Connection == SmartDiskHub.Domain.ConnectionKind.Internal),
            "External USB" => all.Where(d => d.Online && d.Source.Disk.Connection == SmartDiskHub.Domain.ConnectionKind.External),
            "Network" => all.Where(d => d.Source.Disk.Volumes.Any(v => v.MountPoint.StartsWith(@"\\", StringComparison.Ordinal))),
            "Catalogues" => all.Where(d => !d.Online),
            _ => all
        };
        foreach (var item in filtered) FilteredDrives.Add(item);

        if (SelectedDrive is null || !all.Contains(SelectedDrive))
            SelectedDrive = FilteredDrives.FirstOrDefault() ?? all.FirstOrDefault();

        RebuildSelectedDrive();
    }

    private void RebuildSelectedDrive()
    {
        var d = SelectedDrive;
        if (d is null) return;

        var vol = d.Source.Disk.Volumes.FirstOrDefault();
        DriveTitle = d.Title;
        DriveLetter = vol?.MountPoint?.TrimEnd('\\') ?? "";
        IsPrimary = string.Equals(DriveLetter, "C:", StringComparison.OrdinalIgnoreCase);
        DriveBusTag = d.Source.Disk.Connection == SmartDiskHub.Domain.ConnectionKind.External ? "USB External" : "Internal Storage";
        DriveStatusTag = d.Online ? "Connected" : "Offline";

        var cap = d.Source.Disk.Volumes.Sum(v => Math.Max(0, v.Capacity));
        if (cap == 0) cap = d.Source.Disk.Capacity;
        var free = d.Source.Disk.Volumes.Sum(v => Math.Max(0, v.FreeSpace));
        var used = Math.Max(0, cap - free);
        var freePct = cap > 0 ? free * 100.0 / cap : 0;

        (DriveFreeValue, DriveFreeUnit) = SizeFormatter.Split(free);
        DriveFreeSub = $"free of {SizeFormatter.Format(cap)} · {freePct:F1}%";
        FreeBytesText = SizeFormatter.Format(free);

        // Compute duplicates scoped to drive
        var dupWaste = _ws.Duplicates.TotalWastedBytes;
        var dupFiles = _ws.Duplicates.TotalDuplicateFileCount;
        var sysEst = (long)(used * 0.32);
        var userEst = (long)(used * 0.48);
        var dupEst = Math.Min(used, dupWaste);
        var otherEst = Math.Max(0, used - sysEst - userEst - dupEst);

        SysBytesText = SizeFormatter.Format(sysEst);
        UserBytesText = SizeFormatter.Format(userEst);
        DupBytesText = SizeFormatter.Format(dupEst);
        OtherBytesText = SizeFormatter.Format(otherEst);

        var app = System.Windows.Application.Current;
        Brush Res(string k, Brush fb) => app?.TryFindResource(k) as Brush ?? fb;

        CapacitySegments.Clear();
        if (cap > 0)
        {
            CapacitySegments.Add(new("System & Apps", sysEst / (double)cap, Res("SystemAppsBrush", Brushes.CornflowerBlue)));
            CapacitySegments.Add(new("User data", userEst / (double)cap, Res("UserDataBrush", Brushes.SandyBrown)));
            if (dupEst > 0)
                CapacitySegments.Add(new("Duplicates", dupEst / (double)cap, Res("DangerBrush", Brushes.IndianRed)));
            CapacitySegments.Add(new("Uncategorized", otherEst / (double)cap, Res("UncategorizedBrush", Brushes.Gray)));
        }

        // Health & vitals
        var health = _ws.Catalogue.HealthRows.FirstOrDefault(h =>
            string.Equals(h.Disk.DevicePath, d.Source.Disk.DevicePath, StringComparison.OrdinalIgnoreCase));
        if (health?.Reading.Nvme is { } nvme)
        {
            var pct = Math.Clamp(100 - nvme.PercentageUsed, 0, 100);
            HealthText = $"{pct}%";
            TempText = nvme.TemperatureCelsius is int tc ? $"{tc}°C" : "—";
            HealthSuggestDetail = $"Endurance {pct}% · {(health.Reading.State == SmartDiskHub.Domain.DriveHealthState.Warning ? "Watch" : "Healthy")}";
        }
        else
        {
            HealthText = health?.Reading.State == SmartDiskHub.Domain.DriveHealthState.Warning ? "Warn" : "—";
            TempText = "—";
            HealthSuggestDetail = "Run NVMe/SMART health check";
        }
        ReadSpeedText = "—";
        WriteSpeedText = "—";

        // Catalogue index info
        var indexedVol = _ws.Catalogue.BrowseVolumes.FirstOrDefault(v => v.Volume.DriveId == d.Source.Saved?.Id);
        if (indexedVol is not null)
        {
            IndexedFilesText = indexedVol.Volume.EntryCount.ToString("N0");
            IndexedSubText = $"items indexed on {indexedVol.Label}";
            LastIndexedText = indexedVol.Volume.IndexedAt.ToLocalTime().ToString("d MMM yyyy, h:mm tt");
            ExcludedErrorsText = $"{(_ws.Settings.ExcludedFolders?.Length ?? 0)} · 0";
            IndexHealthText = "100%";
        }
        else
        {
            IndexedFilesText = "0";
            IndexedSubText = "Click Update index to catalogue this drive";
            LastIndexedText = "Not indexed";
            ExcludedErrorsText = "—";
            IndexHealthText = "—";
        }

        DupSuggestDetail = dupFiles > 0 ? $"{SizeFormatter.Format(dupWaste)} in {dupFiles:N0} files" : "Scan to detect duplicate files";
        var cleanerBytes = _ws.LastCleanerReclaimableBytes;
        CleanerSuggestDetail = cleanerBytes > 0 ? $"{SizeFormatter.Format(cleanerBytes)} ready to clean" : "Scan for temp & cache files";
        SuggestedSummary = dupWaste + cleanerBytes > 0 ? $"Could free up {SizeFormatter.Format(dupWaste + cleanerBytes)}" : "";

        _ = LoadCategoryAndDeltaAsync(d);
    }

    private async Task LoadCategoryAndDeltaAsync(DriveRowViewModel d)
    {
        if (d.Source.Saved is not { } saved)
        {
            FileTypeSegments.Clear();
            FileTypeRows.Clear();
            WeeklyDeltas.Clear();
            HasWeeklyDeltas = false;
            return;
        }
        try
        {
            var result = await _ws.Catalogue.AnalyzeDriveQuickAsync(saved.Id);
            if (result is null) return;

            var app = System.Windows.Application.Current;
            Brush Res(string k, Brush fb) => app?.TryFindResource(k) as Brush ?? fb;
            var colors = new[]
            {
                Res("SystemAppsBrush", Brushes.CornflowerBlue),
                Res("UserDataBrush", Brushes.SandyBrown),
                Res("AccentBrush", Brushes.LimeGreen),
                Res("DangerBrush", Brushes.IndianRed),
                Res("UncategorizedBrush", Brushes.Gray)
            };

            FileTypeSegments.Clear();
            FileTypeRows.Clear();
            var topCats = result.Categories.OrderByDescending(c => c.FileCount).Take(5).ToList();
            var sumCount = Math.Max(1, topCats.Sum(c => c.FileCount));
            for (int i = 0; i < topCats.Count; i++)
            {
                var cat = topCats[i];
                var b = colors[i % colors.Length];
                FileTypeSegments.Add(new(cat.Category, cat.FileCount / (double)sumCount, b));
                FileTypeRows.Add(new(cat.Category, cat.FileCount, b));
            }

            // Compute "What changed this week" from saved folder snapshots
            var currentMap = result.TopFolders.ToDictionary(f => f.RelativePath, f => f.TotalBytes, StringComparer.OrdinalIgnoreCase);
            var deltas = await _ws.StateStore.ComputeWeeklyDeltasAsync(saved.Id, currentMap);
            WeeklyDeltas.Clear();
            if (deltas.Count > 0)
            {
                var maxAbs = Math.Max(1L, deltas.Max(x => Math.Abs(x.DeltaBytes)));
                long net = 0;
                foreach (var dl in deltas)
                {
                    net += dl.DeltaBytes;
                    var pos = dl.DeltaBytes >= 0;
                    var sign = pos ? "+" : "−";
                    WeeklyDeltas.Add(new(dl.FolderPath, Math.Abs(dl.DeltaBytes) / (double)maxAbs,
                        $"{sign}{SizeFormatter.Format(Math.Abs(dl.DeltaBytes))}", pos));
                }
                WeeklyNetText = $"{(net >= 0 ? "+" : "−")}{SizeFormatter.Format(Math.Abs(net))} net";
                HasWeeklyDeltas = true;
            }
            else
            {
                HasWeeklyDeltas = false;
                WeeklyNetText = "Baseline saved today";
                await _ws.StateStore.SaveFolderSnapshotAsync(saved.Id,
                    result.TopFolders.Take(20).Select(f => (f.RelativePath, f.TotalBytes)));
            }
        }
        catch { }
    }
}
