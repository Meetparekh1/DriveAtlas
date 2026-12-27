using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Desktop.Controls;
using SmartDiskHub.Desktop.Converters;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;
using SmartDiskHub.Domain;

namespace SmartDiskHub.Desktop.ViewModels;

public sealed record HealthSelectorCard(string Title, string Subtitle, string HealthText, string TempText, string IconKey, string HealthTone, bool IsSelected, DriveHealthRow Source);
public sealed record HealthMetricRow(string Metric, string Baseline, string Now, string Change, string Status, string StatusTone);

public sealed partial class HealthViewModel : PageViewModelBase
{
    private readonly AppWorkspace _ws;
    private readonly Dictionary<string, (long MediaErrors, byte Critical)> _lastAlerts = new(StringComparer.OrdinalIgnoreCase);

    public override AppPage Page => AppPage.Health;
    public override string PageTitle => "Drive Health";

    [ObservableProperty] private string _selectedTab = "Overview";
    [ObservableProperty] private string _summaryText = "NVMe metrics compared with the first saved baseline.";
    [ObservableProperty] private string _kpiStatus = "Good";
    [ObservableProperty] private string _kpiWatch = "0";
    [ObservableProperty] private string _selectedDriveTitle = "No drive selected";
    [ObservableProperty] private string _lastReadText = "Not read yet";
    [ObservableProperty] private bool _hasLimitedData;

    [ObservableProperty] private string _tempNow = "—";
    [ObservableProperty] private string _tempMax = "—";
    [ObservableProperty] private string _tempLimit = "70";
    [ObservableProperty] private IReadOnlyList<ChartPoint> _tempPoints = [];

    public ObservableCollection<HealthSelectorCard> DriveCards { get; } = [];
    public ObservableCollection<HealthMetricRow> MetricRows { get; } = [];

    public IRelayCommand<string> SetTabCommand { get; }
    public IAsyncRelayCommand ReadHealthCommand { get; }
    public IRelayCommand<HealthSelectorCard> SelectDriveCommand { get; }
    public IRelayCommand ExportCommand { get; }

    public HealthViewModel(AppWorkspace ws)
    {
        _ws = ws;
        SetTabCommand = new RelayCommand<string>(t => { if (!string.IsNullOrWhiteSpace(t)) SelectedTab = t; });
        ReadHealthCommand = new AsyncRelayCommand(ReadAllHealthAsync);
        SelectDriveCommand = new RelayCommand<HealthSelectorCard>(c =>
        {
            if (c is not null)
            {
                _ws.Catalogue.SelectedHealth = c.Source;
                RebuildCardsAndMetrics();
            }
        });
        ExportCommand = new RelayCommand(ExportReport);

        TopBarActions.Add(new("Refresh", "IconRefresh", ReadHealthCommand, IsPrimary: true));
        _ws.Messenger.Register<HealthViewModel, HealthUpdatedMessage>(this, (r, _) => r.RebuildCardsAndMetrics());
        RebuildCardsAndMetrics();
    }

    public override void OnNavigatedTo(string? parameter = null)
    {
        if (_ws.Catalogue.HealthRows.Count == 0) _ = ReadAllHealthAsync();
        else RebuildCardsAndMetrics();
    }

    public override void OnEvictedFromCache()
    {
        _ws.Messenger.UnregisterAll(this);
        base.OnEvictedFromCache();
    }

    private async Task ReadAllHealthAsync()
    {
        IsLoading = true;
        try
        {
            await _ws.Catalogue.ReadHealthCommand.ExecuteAsync(null);
            LastReadText = $"read {DateTime.Now:h:mm tt}";

            foreach (var h in _ws.Catalogue.HealthRows)
            {
                if (h.Reading.Nvme is { } nvme)
                {
                    if (nvme.TemperatureCelsius is int tc)
                        await _ws.StateStore.RecordTempAsync(h.Disk.DevicePath, tc);

                    var me = (long)nvme.MediaErrors;
                    if (_lastAlerts.TryGetValue(h.Disk.DevicePath, out var prev) &&
                        (me > prev.MediaErrors || nvme.CriticalWarning > prev.Critical))
                    {
                        _ws.Toasts.Show($"Drive warning · {h.Disk.Model}", "Media errors or critical warnings increased.", "error");
                    }
                    _lastAlerts[h.Disk.DevicePath] = (me, nvme.CriticalWarning);
                }
            }

            RebuildCardsAndMetrics();
            await _ws.RecordActivityAsync("health", "Health check completed", $"{_ws.Catalogue.HealthRows.Count} drive(s) scanned");
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void RebuildCardsAndMetrics()
    {
        var rows = _ws.Catalogue.HealthRows.ToList();
        var selected = _ws.Catalogue.SelectedHealth ?? rows.FirstOrDefault();
        if (selected is not null && _ws.Catalogue.SelectedHealth is null) _ws.Catalogue.SelectedHealth = selected;

        int watch = 0;
        DriveCards.Clear();
        foreach (var h in rows)
        {
            var isWarn = h.Reading.State == DriveHealthState.Warning;
            if (isWarn) watch++;
            var healthText = h.Reading.Nvme is { } n ? $"{Math.Clamp(100 - n.PercentageUsed, 0, 100)}%" : isWarn ? "Warn" : "—";
            var tempText = h.Reading.Nvme?.TemperatureCelsius is int tc ? $"{tc}°C" : "—";
            var bus = h.Disk.Connection == ConnectionKind.External ? "USB" : "Internal";
            var sub = $"{bus} · {SizeFormatter.Format(h.Disk.Capacity)}";
            var tone = isWarn ? "warn" : h.Reading.State == DriveHealthState.NoWarning ? "ok" : "neutral";
            var icon = h.Disk.Connection == ConnectionKind.External ? "IconUsb" : "IconDrive";
            var letter = h.Disk.Volumes.FirstOrDefault()?.MountPoint?.TrimEnd('\\');
            var title = string.IsNullOrWhiteSpace(letter) ? h.Disk.Model : $"{letter} {h.Disk.Model}";
            DriveCards.Add(new(title, sub, healthText, tempText, icon, tone, ReferenceEquals(h, selected), h));
        }

        KpiWatch = watch.ToString();
        KpiStatus = watch > 0 ? "Watch" : rows.Count > 0 ? "Good" : "—";
        SummaryText = $"{rows.Count} drive{(rows.Count == 1 ? "" : "s")} · NVMe metrics compared with the first saved baseline";

        if (selected is not null) _ = PopulateMetricsAsync(selected);
    }

    private async Task PopulateMetricsAsync(DriveHealthRow selected)
    {
        SelectedDriveTitle = $"{selected.Disk.Model} · since baseline";
        MetricRows.Clear();

        if (selected.Reading.Nvme is not { } nvme)
        {
            HasLimitedData = true;
            MetricRows.Add(new("SMART status", "—", selected.Reading.State == DriveHealthState.Warning ? "Warning" : selected.Reading.State == DriveHealthState.NoWarning ? "No failure predicted" : "Unavailable",
                "—", selected.Reading.State == DriveHealthState.Warning ? "Watch" : "Info",
                selected.Reading.State == DriveHealthState.Warning ? "warn" : "neutral"));
            TempNow = "—";
            TempMax = "—";
            TempPoints = [];
            return;
        }

        HasLimitedData = false;
        var extra = await Task.Run(() => ExtraHealthReader.Read(selected.Disk.DevicePath));
        var nowRec = new HealthBaselineRecord(
            selected.Disk.DevicePath, DateTimeOffset.UtcNow,
            nvme.PercentageUsed, nvme.AvailableSpare, (long)nvme.MediaErrors, nvme.CriticalWarning,
            extra.UnsafeShutdowns, (long)nvme.PowerOnHours, extra.DataWrittenBytes, nvme.TemperatureCelsius);

        var baseline = await _ws.StateStore.GetOrSaveBaselineAsync(nowRec) ?? nowRec;

        static string DeltaInt(int? b, int? n, string unit = "")
        {
            if (b is null || n is null) return "—";
            var d = n.Value - b.Value;
            return d == 0 ? "—" : $"{(d > 0 ? "+" : "")}{d}{unit}";
        }
        static string DeltaLong(long? b, long? n, string unit = "")
        {
            if (b is null || n is null) return "—";
            var d = n.Value - b.Value;
            return d == 0 ? "—" : $"{(d > 0 ? "+" : "")}{d:N0}{unit}";
        }

        MetricRows.Add(new("Endurance used", $"{baseline.EnduranceUsed}%", $"{nvme.PercentageUsed}%",
            DeltaInt(baseline.EnduranceUsed, nvme.PercentageUsed, "%"),
            nvme.PercentageUsed >= 90 ? "Watch" : "OK", nvme.PercentageUsed >= 90 ? "warn" : "ok"));
        MetricRows.Add(new("Available spare", $"{baseline.AvailableSpare}%", $"{nvme.AvailableSpare}%",
            DeltaInt(baseline.AvailableSpare, nvme.AvailableSpare, "%"),
            nvme.AvailableSpare <= nvme.SpareThreshold ? "Watch" : "OK", nvme.AvailableSpare <= nvme.SpareThreshold ? "warn" : "ok"));
        MetricRows.Add(new("Media errors", $"{baseline.MediaErrors:N0}", $"{nvme.MediaErrors:N0}",
            DeltaLong(baseline.MediaErrors, (long)nvme.MediaErrors),
            nvme.MediaErrors > 0 ? "Watch" : "OK", nvme.MediaErrors > 0 ? "error" : "ok"));
        MetricRows.Add(new("Critical warnings", $"{baseline.CriticalWarning}", $"{nvme.CriticalWarning}",
            DeltaInt(baseline.CriticalWarning, nvme.CriticalWarning),
            nvme.CriticalWarning > 0 ? "Watch" : "OK", nvme.CriticalWarning > 0 ? "error" : "ok"));
        MetricRows.Add(new("Unsafe shutdowns",
            baseline.UnsafeShutdowns is long bu ? $"{bu:N0}" : "—",
            extra.UnsafeShutdowns is long nu ? $"{nu:N0}" : "—",
            DeltaLong(baseline.UnsafeShutdowns, extra.UnsafeShutdowns),
            extra.UnsafeShutdowns > baseline.UnsafeShutdowns ? "Watch" : "Info",
            extra.UnsafeShutdowns > baseline.UnsafeShutdowns ? "warn" : "neutral"));
        MetricRows.Add(new("Power-on hours", $"{baseline.PowerOnHours:N0} h", $"{nvme.PowerOnHours:N0} h",
            DeltaLong(baseline.PowerOnHours, (long)nvme.PowerOnHours, " h"), "Info", "neutral"));
        MetricRows.Add(new("Data written",
            baseline.DataWrittenBytes is long bw ? SizeFormatter.Format(bw) : "—",
            extra.DataWrittenBytes is long nw ? SizeFormatter.Format(nw) : "—",
            baseline.DataWrittenBytes is long b2 && extra.DataWrittenBytes is long n2 && n2 > b2 ? $"+{SizeFormatter.Format(n2 - b2)}" : "—",
            "Info", "neutral"));
        MetricRows.Add(new("Temperature",
            baseline.TempCelsius is int bt ? $"{bt}°C" : "—",
            nvme.TemperatureCelsius is int nt ? $"{nt}°C" : "—",
            DeltaInt(baseline.TempCelsius, nvme.TemperatureCelsius, "°C"),
            nvme.TemperatureCelsius >= 70 ? "Watch" : "OK", nvme.TemperatureCelsius >= 70 ? "error" : "ok"));

        var samples = await _ws.StateStore.LoadTempHistory24hAsync(selected.Disk.DevicePath);
        if (samples.Count == 0 && nvme.TemperatureCelsius is int currentTemp)
            samples = [new(DateTimeOffset.UtcNow, currentTemp)];

        TempPoints = samples.Select(s => new ChartPoint(s.RecordedAt, s.TempCelsius)).ToList();
        TempNow = nvme.TemperatureCelsius is int ct ? ct.ToString() : "—";
        TempMax = samples.Count > 0 ? samples.Max(s => s.TempCelsius).ToString() : TempNow;
        TempLimit = "70";
    }

    private void ExportReport()
    {
        if (MetricRows.Count == 0) return;
        var target = _ws.SaveFileCallback?.Invoke($"drive-health-{DateTime.Now:yyyyMMdd-HHmm}.csv");
        if (string.IsNullOrWhiteSpace(target)) return;
        try
        {
            var lines = new List<string> { "Metric,Baseline,Now,Change,Status" };
            lines.AddRange(MetricRows.Select(m => $"\"{m.Metric}\",\"{m.Baseline}\",\"{m.Now}\",\"{m.Change}\",\"{m.Status}\""));
            File.WriteAllLines(target, lines);
            _ws.Toasts.Show("Health report exported", Path.GetFileName(target), "ok");
        }
        catch (Exception ex) { _ws.Toasts.Show("Export failed", ex.Message, "error"); }
    }
}
