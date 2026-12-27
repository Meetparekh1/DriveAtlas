using System.Windows;
using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using SmartDiskHub.Domain;
using SmartDiskHub.Infrastructure;

namespace SmartDiskHub.Desktop.Services;

/// <summary>
/// WPF tray icon powered by H.NotifyIcon.Wpf (replaces WinForms NotifyIcon)
/// subscribing to the shared <see cref="HealthMonitor"/> for drive health/temperature alerts.
/// </summary>
public sealed class TrayService : IDisposable
{
    public const int MinTempDeltaCelsius = HealthMonitor.MinTempDeltaCelsius;
    public static readonly TimeSpan MinTempRecordInterval = HealthMonitor.MinTempRecordInterval;

    private TaskbarIcon? _icon;
    private HealthMonitor? _monitor;
    private bool _ownsMonitor;
    private SettingsStore? _settingsStore;
    private readonly HashSet<string> _alertedDrives = new(StringComparer.OrdinalIgnoreCase);

    public void Initialize(Action onOpen, Action onExit, SettingsStore settingsStore, LocalStateStore stateStore, AppLogService? log = null, HealthMonitor? monitor = null)
    {
        Dispose();
        _settingsStore = settingsStore;
        try
        {
            _icon = new TaskbarIcon
            {
                ToolTipText = "Smart Disk HUB",
                IconSource = new System.Windows.Media.Imaging.BitmapImage(
                    new Uri("pack://application:,,,/SmartDiskHub;component/Assets/SmartDiskHub.ico")),
                LeftClickCommand = new RelayCommand(onOpen),
                DoubleClickCommand = new RelayCommand(onOpen),
                ContextMenu = BuildMenu(onOpen, onExit)
            };
            _icon.ForceCreate(enablesEfficiencyMode: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Tray icon initialization skipped: {0}", ex.Message);
        }

        if (monitor is not null)
        {
            _monitor = monitor;
            _ownsMonitor = false;
        }
        else
        {
            _monitor = new HealthMonitor();
            _ownsMonitor = true;
            _monitor.Start(settingsStore, stateStore, log);
        }
        _monitor.ReadingUpdated += OnHealthReadingUpdated;
    }

    public bool ShouldRecordTemperature(string devicePath, int tempC, DateTimeOffset now) =>
        (_monitor ??= new HealthMonitor()).ShouldRecordTemperature(devicePath, tempC, now);

    public void MarkTemperatureRecorded(string devicePath, int tempC, DateTimeOffset now) =>
        (_monitor ??= new HealthMonitor()).MarkTemperatureRecorded(devicePath, tempC, now);

    public static string FormatTooltip(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "Smart Disk HUB";
        var cleaned = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return cleaned.Length <= 63 ? cleaned : cleaned[..62] + "…";
    }

    public void UpdateTooltip(string? text)
    {
        if (_icon is null) return;
        try { _icon.ToolTipText = FormatTooltip(text); }
        catch { }
    }

    private static System.Windows.Controls.ContextMenu BuildMenu(Action onOpen, Action onExit)
    {
        var menu = new System.Windows.Controls.ContextMenu();
        var openItem = new System.Windows.Controls.MenuItem { Header = "Open Smart Disk HUB" };
        openItem.Click += (_, _) => onOpen();
        var exitItem = new System.Windows.Controls.MenuItem { Header = "Exit" };
        exitItem.Click += (_, _) => onExit();
        menu.Items.Add(openItem);
        menu.Items.Add(exitItem);
        return menu;
    }

    private void OnHealthReadingUpdated(DiskSnapshot disk, DriveHealthReading reading)
    {
        var settings = _settingsStore?.Current;
        if (settings is null || !settings.TrayHealthAlerts || _icon is null) return;

        var temp = reading.Nvme?.TemperatureCelsius;
        var hot = temp is int tc && tc >= settings.PauseTemperature;
        var warn = reading.State == DriveHealthState.Warning;
        if ((hot || warn) && _alertedDrives.Add(disk.DevicePath))
        {
            var detail = hot ? $"Temperature reached {temp} °C (limit {settings.PauseTemperature} °C)." : reading.Detail;
            var title = $"Smart Disk HUB · {disk.Model}";
            System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                try { _icon?.ShowNotification(title, detail); }
                catch { }
            });
        }
        else if (!hot && !warn)
        {
            _alertedDrives.Remove(disk.DevicePath);
        }
    }

    public void Dispose()
    {
        if (_monitor is not null)
        {
            _monitor.ReadingUpdated -= OnHealthReadingUpdated;
            if (_ownsMonitor) _monitor.Dispose();
            _monitor = null;
            _ownsMonitor = false;
        }
        _icon?.Dispose();
        _icon = null;
    }
}
