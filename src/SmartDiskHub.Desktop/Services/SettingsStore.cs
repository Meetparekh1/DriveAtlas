namespace SmartDiskHub.Desktop.Services;

/// <summary>
/// Single locked in-memory settings store with debounced atomic disk persistence.
/// Tray, background services, and windows always read from <see cref="Current"/> in memory.
/// </summary>
public sealed class SettingsStore : IDisposable
{
    public static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromMilliseconds(500);

    private readonly string _path;
    private readonly TimeSpan _debounceDelay;
    private readonly Action<Exception>? _onSaveError;
    private readonly object _lock = new();
    private readonly object _saveLock = new();
    private readonly Timer _timer;
    private LocalAppSettings _current;
    private LocalAppSettings? _pending;
    private bool _disposed;

    public string Path => _path;

    public LocalAppSettings Current
    {
        get
        {
            lock (_lock) return _current;
        }
    }

    public event Action<LocalAppSettings>? SettingsChanged;

    public SettingsStore(
        string path,
        LocalAppSettings initial,
        TimeSpan? debounceDelay = null,
        Action<Exception>? onSaveError = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(initial);
        _path = System.IO.Path.GetFullPath(path);
        _current = initial;
        _debounceDelay = debounceDelay ?? DefaultDebounceDelay;
        _onSaveError = onSaveError;
        _timer = new Timer(OnTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
    }

    public static SettingsStore Load(
        string path,
        TimeSpan? debounceDelay = null,
        Action<Exception>? onSaveError = null)
    {
        var initial = LocalAppSettings.Load(path);
        return new SettingsStore(path, initial, debounceDelay, onSaveError);
    }

    public void Update(LocalAppSettings next, bool saveImmediately = false)
    {
        ArgumentNullException.ThrowIfNull(next);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _current = next;
            _pending = next;
            if (!saveImmediately)
                _timer.Change(_debounceDelay, Timeout.InfiniteTimeSpan);
            else
                _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        if (saveImmediately)
            Flush();

        LocalAppSettings latest;
        lock (_lock) latest = _current;
        SettingsChanged?.Invoke(latest);
    }

    public void Flush()
    {
        lock (_saveLock)
        {
            LocalAppSettings? toSave;
            lock (_lock)
            {
                toSave = _pending;
                _pending = null;
                if (!_disposed)
                    _timer.Change(Timeout.Infinite, Timeout.Infinite);
            }

            if (toSave is null) return;
            toSave.Save(_path);
        }
    }

    private void OnTimerElapsed(object? state)
    {
        try
        {
            Flush();
        }
        catch (Exception ex)
        {
            _onSaveError?.Invoke(ex);
            System.Diagnostics.Trace.TraceWarning("Debounced settings save failed: {0}", ex.Message);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        try
        {
            Flush();
        }
        catch (Exception ex)
        {
            _onSaveError?.Invoke(ex);
            System.Diagnostics.Trace.TraceWarning("Settings flush on dispose failed: {0}", ex.Message);
        }
        finally
        {
            _timer.Dispose();
        }
    }
}
