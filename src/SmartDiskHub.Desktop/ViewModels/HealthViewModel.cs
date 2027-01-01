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
    [ObservableProperty] private bool _canElevateForSmart;
    [ObservableProperty] private string _limitedDataHint = "Limited SMART data reported for this drive (non-NVMe or restricted enclosure).";

    [ObservableProperty] private string _tempNow = "—";
    [ObservableProperty] private string _tempMax = "—";
    [ObservableProperty] private string _tempLimit = "70";
    [ObservableProperty] private double _tempLimitValue = 70;
    [ObservableProperty] private IReadOnlyList<ChartPoint> _tempPoints = [];

    public ObservableCollection<HealthSelectorCard> DriveCards { get; } = [];
    public ObservableCollection<HealthMetricRow> MetricRows { get; } = [];

    public IRelayCommand<string> SetTabCommand { get; }
    public IAsyncRelayCommand ReadHealthCommand { get; }
    public IRelayCommand<HealthSelectorCard> SelectDriveCommand { get; }
    public IRelayCommand ExportCommand { get; }
    public IRelayCommand RestartAsAdminCommand { get; }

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
        RestartAsAdminCommand = new RelayCommand(RestartAsAdmin);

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
                var diskKey = GetHealthHistoryKey(h.Disk);
                var recordedTemp = h.Reading.Nvme?.TemperatureCelsius
                    ?? h.Reading.Ata?.TemperatureCelsius
                    ?? h.Reading.TemperatureCelsius;
                if (recordedTemp is int tc)
                    await _ws.StateStore.RecordTempAsync(diskKey, tc);

                if (h.Reading.Nvme is { } nvme)
                {
                    var me = (long)nvme.MediaErrors;
                    if (_lastAlerts.TryGetValue(diskKey, out var prev) &&
                        (me > prev.MediaErrors || nvme.CriticalWarning > prev.Critical))
                    {
                        _ws.Toasts.Show($"Drive warning · {h.Disk.Model}", "Media errors or critical warnings increased.", "error");
                    }
                    _lastAlerts[diskKey] = (me, nvme.CriticalWarning);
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
            var healthText = h.Reading.Nvme is { } n
                ? $"{Math.Clamp(100 - n.PercentageUsed, 0, 100)}%"
                : isWarn ? "Warn" : h.Reading.Ata is not null ? "OK" : "—";
            var tempVal = h.Reading.Nvme?.TemperatureCelsius
                ?? h.Reading.Ata?.TemperatureCelsius
                ?? h.Reading.TemperatureCelsius;
            var tempText = tempVal is int tc ? $"{tc}°C" : "—";
            var bus = h.Disk.Connection == ConnectionKind.External ? "USB" : "Internal";
            var sub = $"{bus} · {SizeFormatter.Format(h.Disk.Capacity)}";
            var tone = isWarn ? "warn" : h.Reading.State == DriveHealthState.NoWarning ? "ok" : "neutral";
            var icon = h.Disk.Connection == ConnectionKind.External ? "IconUsb" : "IconDrive";
            var letters = string.Join(" ", h.Disk.Volumes
                .Select(v => v.MountPoint?.TrimEnd('\\'))
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .Distinct(StringComparer.OrdinalIgnoreCase));
            var title = string.IsNullOrWhiteSpace(letters) ? h.Disk.Model : $"{letters} {h.Disk.Model}";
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
            if (selected.Reading.Ata is { } ata)
            {
                HasLimitedData = false;
                CanElevateForSmart = false;
                MetricRows.Add(new("SMART status", "—",
                    selected.Reading.State == DriveHealthState.Warning ? "Caution" : "Good",
                    "—", selected.Reading.State == DriveHealthState.Warning ? "Watch" : "OK",
                    selected.Reading.State == DriveHealthState.Warning ? "warn" : "ok"));
                MetricRows.Add(new("Reallocated sectors", "—", $"{ata.ReallocatedSectors:N0}", "—",
                    ata.ReallocatedSectors > 0 ? "Watch" : "OK", ata.ReallocatedSectors > 0 ? "warn" : "ok"));
                MetricRows.Add(new("Current pending sectors", "—", $"{ata.PendingSectors:N0}", "—",
                    ata.PendingSectors > 0 ? "Watch" : "OK", ata.PendingSectors > 0 ? "warn" : "ok"));
                MetricRows.Add(new("Uncorrectable sectors", "—", $"{ata.UncorrectableSectors:N0}", "—",
                    ata.UncorrectableSectors > 0 ? "Watch" : "OK", ata.UncorrectableSectors > 0 ? "error" : "ok"));
                MetricRows.Add(new("Power-on hours", "—", $"{ata.PowerOnHours:N0} h", "—", "Info", "neutral"));
                MetricRows.Add(new("Temperature", "—",
                    ata.TemperatureCelsius is int at ? $"{at}°C" : "—", "—",
                    ata.TemperatureCelsius >= 55 ? "Watch" : "OK", ata.TemperatureCelsius >= 55 ? "warn" : "ok"));

                var ataSamples = await _ws.StateStore.LoadTempHistory24hAsync(GetHealthHistoryKey(selected.Disk));
                if (ataSamples.Count == 0 && ata.TemperatureCelsius is int atNow)
                    ataSamples = [new(DateTimeOffset.UtcNow, atNow)];
                TempPoints = ataSamples.Select(s => new ChartPoint(s.RecordedAt, s.TempCelsius)).ToList();
                TempNow = ata.TemperatureCelsius is int ct2 ? ct2.ToString() : "—";
                TempMax = ataSamples.Count > 0 ? ataSamples.Max(s => s.TempCelsius).ToString() : TempNow;
                TempLimit = "55";
                TempLimitValue = 55;
                return;
            }

            HasLimitedData = true;
            CanElevateForSmart = !IsProcessElevated();
            LimitedDataHint = string.IsNullOrWhiteSpace(selected.Reading.Detail)
                ? "Limited SMART data reported for this drive. Run as Administrator for full SATA/HDD SMART attributes and temperature."
                : selected.Reading.Detail;
            var statusLabel = selected.Reading.State switch
            {
                DriveHealthState.Warning => "Warning",
                DriveHealthState.NoWarning => "OK (limited)",
                _ => "Unavailable"
            };
            MetricRows.Add(new("SMART status", "—", statusLabel,
                "—", selected.Reading.State == DriveHealthState.Warning ? "Watch" : "Info",
                selected.Reading.State == DriveHealthState.Warning ? "warn" : "neutral"));
            if (selected.Reading.TemperatureCelsius is int fallbackTemp)
            {
                MetricRows.Add(new("Temperature", "—", $"{fallbackTemp}°C", "—",
                    fallbackTemp >= 55 ? "Watch" : "OK", fallbackTemp >= 55 ? "warn" : "ok"));
                var fbSamples = await _ws.StateStore.LoadTempHistory24hAsync(GetHealthHistoryKey(selected.Disk));
                if (fbSamples.Count == 0) fbSamples = [new(DateTimeOffset.UtcNow, fallbackTemp)];
                TempPoints = fbSamples.Select(s => new ChartPoint(s.RecordedAt, s.TempCelsius)).ToList();
                TempNow = fallbackTemp.ToString();
                TempMax = fbSamples.Max(s => s.TempCelsius).ToString();
                TempLimit = "55";
                TempLimitValue = 55;
            }
            else
            {
                TempNow = "—";
                TempMax = "—";
                TempPoints = [];
            }
            return;
        }

        HasLimitedData = false;
        CanElevateForSmart = false;
        var selectedKey = GetHealthHistoryKey(selected.Disk);
        var extra = await Task.Run(() => ExtraHealthReader.Read(selected.Disk.DevicePath));
        var nowRec = new HealthBaselineRecord(
            selectedKey, DateTimeOffset.UtcNow,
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

        var samples = await _ws.StateStore.LoadTempHistory24hAsync(selectedKey);
        if (samples.Count == 0 && nvme.TemperatureCelsius is int currentTemp)
            samples = [new(DateTimeOffset.UtcNow, currentTemp)];

        TempPoints = samples.Select(s => new ChartPoint(s.RecordedAt, s.TempCelsius)).ToList();
        TempNow = nvme.TemperatureCelsius is int ct ? ct.ToString() : "—";
        TempMax = samples.Count > 0 ? samples.Max(s => s.TempCelsius).ToString() : TempNow;
        TempLimit = "70";
        TempLimitValue = 70;
    }

    private static string GetHealthHistoryKey(DiskSnapshot disk) =>
        !string.IsNullOrWhiteSpace(disk.EvidenceKey) && disk.EvidenceKey != "|||0"
            ? disk.EvidenceKey
            : disk.DevicePath;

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

    private static bool IsProcessElevated()
    {
        try
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(id)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private void RestartAsAdmin()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return;
            var psi = new System.Diagnostics.ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas"
            };
            if (System.Diagnostics.Process.Start(psi) is not null)
                System.Windows.Application.Current?.Shutdown();
        }
        catch (Exception ex)
        {
            _ws.Toasts.Show("Elevation cancelled", ex.Message, "warn");
        }
    }
}
