using SmartDiskHub.Domain;
using SmartDiskHub.Infrastructure;

namespace SmartDiskHub.Desktop.Services;

/// <summary>
/// Shared singleton drive health monitor used by both the main window and tray icon.
/// Polls only awake drives (skips drives with no observed I/O in the last 10 minutes when SkipSleeping is enabled),
/// adjusts polling interval by performance profile (Low 30 min, Balanced 10 min, High 5 min),
/// and reads settings strictly from memory via <see cref="SettingsStore"/>.
/// </summary>
public sealed class HealthMonitor : IDisposable
{
    public const int MinTempDeltaCelsius = 2;
    public static readonly TimeSpan MinTempRecordInterval = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan IdleSkipThreshold = TimeSpan.FromMinutes(10);

    private readonly object _tempLock = new();
    private readonly Dictionary<string, (int TempC, DateTimeOffset RecordedAt)> _lastRecordedTemp = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _lastIoActivity = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _ioLock = new();
    private Timer? _timer;
    private TimeSpan _currentInterval;
    private int _polling;
    private SettingsStore? _settingsStore;
    private LocalStateStore? _stateStore;
    private AppLogService? _log;
    private Func<DiskSnapshot, bool>? _isAwakeProbe;

    public event Action<DiskSnapshot, DriveHealthReading>? ReadingUpdated;
    public event Action<IReadOnlyList<(DiskSnapshot Disk, DriveHealthReading Reading)>>? PollCompleted;

    public TimeSpan CurrentInterval => _currentInterval;

    public static TimeSpan GetPollInterval(string? performanceMode) =>
        PerformanceProfile.Parse(performanceMode).Mode switch
        {
            PerformanceMode.Low => TimeSpan.FromMinutes(30),
            PerformanceMode.High => TimeSpan.FromMinutes(5),
            _ => TimeSpan.FromMinutes(10)
        };

    public void Start(
        SettingsStore settingsStore,
        LocalStateStore stateStore,
        AppLogService? log = null,
        Func<DiskSnapshot, bool>? isAwakeProbe = null)
    {
        Stop();
        _settingsStore = settingsStore;
        _stateStore = stateStore;
        _log = log;
        _isAwakeProbe = isAwakeProbe;
        _currentInterval = GetPollInterval(settingsStore.Current.PerformanceMode);
        _timer = new Timer(_ => PollNowAsync().SafeFireAndForget(_log, context: "HealthMonitorPoll"),
            null, TimeSpan.FromSeconds(15), _currentInterval);
    }

    public void UpdateIntervalFromSettings()
    {
        if (_settingsStore is null || _timer is null) return;
        var desired = GetPollInterval(_settingsStore.Current.PerformanceMode);
        if (desired == _currentInterval) return;
        _currentInterval = desired;
        try { _timer.Change(desired, desired); }
        catch (ObjectDisposedException) { }
    }

    public void RecordDriveActivity(string devicePath, DateTimeOffset? when = null)
    {
        if (string.IsNullOrWhiteSpace(devicePath)) return;
        lock (_ioLock)
            _lastIoActivity[devicePath] = when ?? DateTimeOffset.UtcNow;
    }

    public bool ShouldPollDrive(DiskSnapshot disk, bool skipSleeping, DateTimeOffset now)
    {
        if (!skipSleeping) return true;
        if (_isAwakeProbe is not null && !_isAwakeProbe(disk)) return false;

        lock (_ioLock)
        {
            // If we have an observed I/O timestamp, skip drives with no I/O in the last 10 minutes.
            if (_lastIoActivity.TryGetValue(disk.DevicePath, out var lastIo))
                return (now - lastIo) <= IdleSkipThreshold;
        }
        // First time seeing this drive (no I/O history yet): allow polling once; caller discovery already skipped sleeping drives.
        return true;
    }

    public bool ShouldRecordTemperature(string devicePath, int tempC, DateTimeOffset now)
    {
        lock (_tempLock)
        {
            if (!_lastRecordedTemp.TryGetValue(devicePath, out var last))
                return true;
            return Math.Abs(tempC - last.TempC) >= MinTempDeltaCelsius
                || (now - last.RecordedAt) >= MinTempRecordInterval;
        }
    }

    public void MarkTemperatureRecorded(string devicePath, int tempC, DateTimeOffset now)
    {
        lock (_tempLock)
            _lastRecordedTemp[devicePath] = (tempC, now);
    }

    public async Task PollNowAsync(CancellationToken cancellationToken = default)
    {
        var settingsStore = _settingsStore;
        var stateStore = _stateStore;
        if (settingsStore is null || stateStore is null) return;
        if (Interlocked.Exchange(ref _polling, 1) == 1) return;

        try
        {
            var settings = settingsStore.Current; // Strictly from memory
            UpdateIntervalFromSettings();

            var discovery = new WindowsDriveDiscovery { SkipSleeping = settings.SkipSleeping };
            var health = new WindowsDriveHealthService();
            var result = await discovery.DiscoverAsync(cancellationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var readings = new List<(DiskSnapshot Disk, DriveHealthReading Reading)>();

            foreach (var disk in result.Disks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ShouldPollDrive(disk, settings.SkipSleeping, now))
                    continue;

                var reading = await health.ReadAsync(disk, cancellationToken).ConfigureAwait(false);
                readings.Add((disk, reading));

                if (reading.Nvme?.TemperatureCelsius is int c && ShouldRecordTemperature(disk.DevicePath, c, now))
                {
                    await stateStore.RecordTempAsync(disk.DevicePath, c).ConfigureAwait(false);
                    MarkTemperatureRecorded(disk.DevicePath, c, now);
                }

                ReadingUpdated?.Invoke(disk, reading);
            }

            PollCompleted?.Invoke(readings);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Health monitor poll skipped: {0}", ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _polling, 0);
        }
    }

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
    }

    public void Dispose() => Stop();
}
