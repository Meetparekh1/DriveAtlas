using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Desktop.Converters;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;

namespace SmartDiskHub.Desktop.ViewModels;

public sealed record OverviewDriveItem(string Title, string Subtitle, string FreeText, double UsedPercent, string HealthTemp, string BadgeText, string BadgeTone, string IconKey, DriveRowViewModel Source);
public sealed record OverviewActivityItem(string Title, string Detail, string TimeText, string DayText, string IconKey);

public sealed partial class OverviewViewModel : PageViewModelBase
{
    private readonly AppWorkspace _ws;

    public override AppPage Page => AppPage.Overview;
    public override string PageTitle => "Overview";

    [ObservableProperty] private string _greeting = "Good evening";
    [ObservableProperty] private string _summaryLine = "Scanning connected drives…";
    [ObservableProperty] private string _selectedRange = "Today";

    [ObservableProperty] private string _kpiDrives = "0";
    [ObservableProperty] private string _kpiHealth = "—";
    [ObservableProperty] private string _kpiFreeValue = "0";
    [ObservableProperty] private string _kpiFreeUnit = "GB";

    [ObservableProperty] private string _statFreeSub = "across 0 drives";
    [ObservableProperty] private string _statHealthSub = "run health check";
    [ObservableProperty] private string _statIndexedCount = "0";
    [ObservableProperty] private string _statIndexedSub = "search works offline";
    [ObservableProperty] private string _statReclaimValue = "0";
    [ObservableProperty] private string _statReclaimUnit = "B";
    [ObservableProperty] private string _statReclaimSub = "Duplicates + temp files";

    [ObservableProperty] private string _offlineBannerTitle = "Search drives that aren't plugged in";
    [ObservableProperty] private string _offlineBannerSubtitle = "Index any connected or external drive to search its files even when unplugged.";
    [ObservableProperty] private string _inlineSearchText = "";
    [ObservableProperty] private bool _hasDrives;

    public ObservableCollection<OverviewDriveItem> Drives { get; } = [];
    public ObservableCollection<OverviewActivityItem> RecentActivity { get; } = [];

    public IRelayCommand<string> SetRangeCommand { get; }
    public IRelayCommand SubmitInlineSearchCommand { get; }
    public IRelayCommand ManageDrivesCommand { get; }
    public IRelayCommand<OverviewDriveItem> OpenDriveCommand { get; }
    public IRelayCommand RefreshCommand { get; }

    public OverviewViewModel(AppWorkspace ws)
    {
        _ws = ws;
        UpdateGreeting();

        RefreshCommand = new RelayCommand(() => { if (_ws.Catalogue.RefreshCommand.CanExecute(null)) _ws.Catalogue.RefreshCommand.Execute(null); });
        SetRangeCommand = new RelayCommand<string>(r => { if (!string.IsNullOrWhiteSpace(r)) { SelectedRange = r; _ = LoadActivityAsync(); } });
        SubmitInlineSearchCommand = new RelayCommand(() =>
        {
            var q = InlineSearchText.Trim();
            InlineSearchText = "";
            _ws.Navigation.Navigate(AppPage.Search, q);
            if (!string.IsNullOrWhiteSpace(q)) _ws.Messenger.Send(new SearchJumpMessage(q));
        });
        ManageDrivesCommand = new RelayCommand(() => _ws.Navigation.Navigate(AppPage.Drives));
        OpenDriveCommand = new RelayCommand<OverviewDriveItem>(d =>
        {
            if (d?.Source.CanBrowse == true)
            {
                _ws.DriveScope.Select(_ws.DriveScope.Options.FirstOrDefault(o => o.DriveId == d.Source.Source.Saved?.Id) ?? _ws.DriveScope.Current);
                _ws.Navigation.Navigate(AppPage.Drives);
            }
            else
            {
                _ws.Navigation.Navigate(AppPage.Drives);
            }
        });

        TopBarActions.Add(new("Refresh", "IconRefresh", RefreshCommand, IsPrimary: true));

        _ws.Messenger.Register<OverviewViewModel, DrivesUpdatedMessage>(this, (r, _) => r.Rebuild());
        _ws.Messenger.Register<OverviewViewModel, HealthUpdatedMessage>(this, (r, _) => r.Rebuild());
        _ws.Messenger.Register<OverviewViewModel, ActivityLoggedMessage>(this, (r, _) => r.TriggerReloadActivity());

        Rebuild();
        _ = LoadActivityAsync();
    }

    public override void OnNavigatedTo(string? parameter = null)
    {
        UpdateGreeting();
        Rebuild();
        _ = LoadActivityAsync();
    }

    public override void OnEvictedFromCache()
    {
        _ws.Messenger.UnregisterAll(this);
        base.OnEvictedFromCache();
    }

    private void UpdateGreeting()
    {
        var hr = DateTime.Now.Hour;
        Greeting = hr < 12 ? "Good morning" : hr < 17 ? "Good afternoon" : "Good evening";
    }

    private void Rebuild()
    {
        var rows = _ws.Catalogue.Rows.ToList();
        HasDrives = rows.Count > 0;
        long totalFree = 0, totalCap = 0;
        int offlineCount = 0;
        string? offlineSample = null;

        Drives.Clear();
        foreach (var row in rows)
        {
            var volFree = row.Source.Disk.Volumes.Sum(v => Math.Max(0, v.FreeSpace));
            var volCap = row.Source.Disk.Volumes.Sum(v => Math.Max(0, v.Capacity));
            if (volCap == 0) volCap = row.Source.Disk.Capacity;
            totalFree += volFree;
            totalCap += volCap;
            var usedPct = volCap > 0 ? Math.Clamp((volCap - volFree) * 100.0 / volCap, 0, 100) : 0;

            var mount = row.Source.Disk.Volumes.FirstOrDefault()?.MountPoint?.TrimEnd('\\');
            var title = string.IsNullOrWhiteSpace(mount) ? row.Title : $"{row.Title} · {mount}";
            var kind = row.Source.Disk.Connection == SmartDiskHub.Domain.ConnectionKind.External ? "External · USB" : "Internal";
            var subtitle = row.Online ? kind : "Saved offline catalogue";

            var healthRow = _ws.Catalogue.HealthRows.FirstOrDefault(h =>
                string.Equals(h.Disk.DevicePath, row.Source.Disk.DevicePath, StringComparison.OrdinalIgnoreCase));
            string healthTemp;
            if (!row.Online)
            {
                offlineCount++;
                offlineSample ??= row.Title;
                healthTemp = row.Source.Saved is { } s ? $"Last seen {s.LastSeen:MMM d}" : "Offline";
            }
            else if (healthRow?.Reading.Nvme is { } nvme)
            {
                var pct = Math.Clamp(100 - nvme.PercentageUsed, 0, 100);
                healthTemp = nvme.TemperatureCelsius is int t ? $"{pct}% · {t}°C" : $"{pct}%";
            }
            else
            {
                healthTemp = healthRow?.Reading.State == SmartDiskHub.Domain.DriveHealthState.Warning ? "Warning" : "Healthy";
            }

            var iconKey = row.Source.Disk.Connection == SmartDiskHub.Domain.ConnectionKind.External ? "IconUsb" : "IconDrive";
            Drives.Add(new(title, subtitle, $"{SizeFormatter.Format(volFree)} free", usedPct, healthTemp,
                row.Online ? "Connected" : "Offline", row.Online ? "ok" : "neutral", iconKey, row));
        }

        var (fv, fu) = SizeFormatter.Split(totalFree);
        KpiFreeValue = fv;
        KpiFreeUnit = fu;
        KpiDrives = rows.Count.ToString("N0");
        StatFreeSub = $"across {rows.Count} drive{(rows.Count == 1 ? "" : "s")}";

        var scores = _ws.Catalogue.HealthRows
            .Select(r => r.Reading.Nvme is { } n ? Math.Clamp(100 - n.PercentageUsed, 0, 100) : (int?)null)
            .Where(s => s.HasValue).Select(s => s!.Value).ToList();
        KpiHealth = scores.Count > 0 ? scores.Min().ToString() : "—";
        StatHealthSub = scores.Count > 0 ? $"lowest of {scores.Count} drive{(scores.Count == 1 ? "" : "s")}" : "read health on Drive Health";

        var totalItems = _ws.Catalogue.BrowseVolumes.Sum(v => v.Volume.EntryCount);
        StatIndexedCount = totalItems.ToString("N0");

        var dupWaste = _ws.Duplicates.TotalWastedBytes;
        var cleanerWaste = _ws.LastCleanerReclaimableBytes;
        var reclaim = dupWaste + cleanerWaste;
        var (rv, ru) = SizeFormatter.Split(reclaim);
        StatReclaimValue = rv;
        StatReclaimUnit = ru;

        OfflineBannerSubtitle = offlineCount > 0 && offlineSample is not null
            ? $"Your {offlineSample} catalogue is saved. Find any file and see exactly where it lives."
            : "Index any drive to search its files even when unplugged.";

        var hasWarn = _ws.Catalogue.HealthRows.Any(h => h.Reading.State == SmartDiskHub.Domain.DriveHealthState.Warning);
        SummaryLine = hasWarn
            ? "One or more drives reported a health warning."
            : reclaim > 0
                ? $"Everything looks healthy. {SizeFormatter.Format(reclaim)} can be reclaimed."
                : "Everything looks healthy across your drives.";
    }

    private void TriggerReloadActivity() => _ = LoadActivityAsync();

    private async Task LoadActivityAsync()
    {
        var entries = await _ws.StateStore.LoadRecentActivityAsync(30);
        var cutoff = SelectedRange switch
        {
            "Today" => DateTimeOffset.UtcNow.AddDays(-1),
            "This week" => DateTimeOffset.UtcNow.AddDays(-7),
            _ => DateTimeOffset.UtcNow.AddDays(-31)
        };
        var filtered = entries.Where(e => e.Timestamp >= cutoff).Take(6).ToList();
        if (filtered.Count == 0 && entries.Count > 0) filtered = entries.Take(6).ToList();

        RecentActivity.Clear();
        foreach (var e in filtered)
        {
            var local = e.Timestamp.ToLocalTime();
            var day = local.Date == DateTime.Today ? "today"
                : local.Date == DateTime.Today.AddDays(-1) ? "yesterday"
                : local.ToString("ddd");
            var time = local.Date == DateTime.Today || local.Date == DateTime.Today.AddDays(-1)
                ? local.ToString("h:mm tt")
                : local.ToString("MMM d");
            var icon = e.Kind switch
            {
                "index" => "IconRefresh",
                "sync" => "IconSync",
                "transfer" => "IconTransfers",
                "cleaner" => "IconCleaner",
                "health" => "IconHealth",
                _ => "IconClock"
            };
            RecentActivity.Add(new(e.Title, e.Detail, time, day, icon));
        }
    }
}
