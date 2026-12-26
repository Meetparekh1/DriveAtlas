using System.Windows;
using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using SmartDiskHub.Domain;
using SmartDiskHub.Infrastructure;

namespace SmartDiskHub.Desktop.Services;

/// <summary>
/// WPF tray icon powered by H.NotifyIcon.Wpf (replaces WinForms NotifyIcon)
/// plus periodic drive temperature/health sampling into LocalStateStore.
/// </summary>
public sealed class TrayService : IDisposable
{
    private TaskbarIcon? _icon;
    private Timer? _timer;
    private int _sampling;
    private readonly HashSet<string> _alertedDrives = new(StringComparer.OrdinalIgnoreCase);

    public void Initialize(Action onOpen, Action onExit, string settingsPath, LocalStateStore stateStore)
    {
        Dispose();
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

        _timer = new Timer(_ => _ = SampleHealthAsync(settingsPath, stateStore), null,
            TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(5));
    }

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

    private async Task SampleHealthAsync(string settingsPath, LocalStateStore stateStore)
    {
        if (Interlocked.Exchange(ref _sampling, 1) == 1) return;
        try
        {
            var settings = LocalAppSettings.Load(settingsPath);
            var discovery = new WindowsDriveDiscovery { SkipSleeping = settings.SkipSleeping };
            var health = new WindowsDriveHealthService();
            var result = await discovery.DiscoverAsync(CancellationToken.None);
            foreach (var disk in result.Disks)
            {
                var reading = await health.ReadAsync(disk, CancellationToken.None);
                var temp = reading.Nvme?.TemperatureCelsius;
                if (temp is int c)
                    await stateStore.RecordTempAsync(disk.DevicePath, c);

                if (!settings.TrayHealthAlerts || _icon is null) continue;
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
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Health sampling skipped: {0}", ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _sampling, 0);
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
        _icon?.Dispose();
        _icon = null;
    }
}
