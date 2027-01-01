using System.Collections.Concurrent;
using System.Windows.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SmartDiskHub.Desktop.Stores;

namespace SmartDiskHub.Desktop.Services;

public sealed record OperationProgress(
    string ToolKey,
    AppPage Page,
    string StageLabel,
    double? Percent = null,
    string? CurrentItem = null,
    string? ThroughputText = null,
    string? EtaText = null,
    bool IsActive = true,
    bool IsError = false,
    string? ErrorMessage = null,
    string? ErrorDetails = null,
    Action? CancelAction = null);

/// <summary>
/// Centralized throttled progress coordinator across all tools (v4.4 Part 4).
/// Producer-throttled to <= 10 Hz (<= 4 Hz in Low mode) so background scans never flood the UI thread.
/// </summary>
public sealed partial class OperationProgressService : ObservableObject
{
    private readonly ConcurrentDictionary<string, OperationProgress> _operations = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _lastReportTick = new(StringComparer.OrdinalIgnoreCase);
    private Func<bool> _isLowMode = static () => false;

    [ObservableProperty] private OperationProgress? _primary;
    [ObservableProperty] private bool _isVisible;
    [ObservableProperty] private bool _isIndeterminate;
    [ObservableProperty] private double _percentValue;
    [ObservableProperty] private TaskbarItemProgressState _taskbarState = TaskbarItemProgressState.None;
    [ObservableProperty] private double _taskbarValue;
    [ObservableProperty] private string _traySummary = "Smart Disk HUB";

    public event Action? OperationsChanged;
    public Action<string, string>? ShowErrorDetailsCallback { get; set; }
    public bool SynchronousDispatch { get; set; }

    public int ActiveCount => _operations.Values.Count(o => o.IsActive);
    public bool HasActive => ActiveCount > 0;

    public void CancelAllActive()
    {
        foreach (var op in _operations.Values.Where(o => o.IsActive).ToArray())
        {
            try { op.CancelAction?.Invoke(); }
            catch { }
        }
    }

    public IRelayCommand CancelPrimaryCommand { get; }
    public IRelayCommand DismissPrimaryCommand { get; }
    public IRelayCommand ShowDetailsCommand { get; }

    public OperationProgressService()
    {
        CancelPrimaryCommand = new RelayCommand(() => Primary?.CancelAction?.Invoke(), () => Primary is { IsActive: true, CancelAction: not null });
        DismissPrimaryCommand = new RelayCommand(() =>
        {
            if (Primary is { IsError: true } err) Clear(err.ToolKey);
        });
        ShowDetailsCommand = new RelayCommand(() =>
        {
            if (Primary is { IsError: true } err)
                ShowErrorDetailsCallback?.Invoke(err.StageLabel, err.ErrorDetails ?? err.ErrorMessage ?? "Unknown error");
        });
    }

    public void ConfigureModeProvider(Func<bool> isLowMode) => _isLowMode = isLowMode;

    public int MinIntervalMs => _isLowMode() ? 250 : 100;

    public void Report(OperationProgress progress, bool force = false)
    {
        var now = Environment.TickCount64;
        if (!force && progress.IsActive && !progress.IsError)
        {
            if (_lastReportTick.TryGetValue(progress.ToolKey, out var last) && now - last < MinIntervalMs)
                return;
        }
        _lastReportTick[progress.ToolKey] = now;
        _operations[progress.ToolKey] = progress;
        RefreshPrimary();
    }

    public void Complete(string toolKey)
    {
        _operations.TryRemove(toolKey, out _);
        _lastReportTick.TryRemove(toolKey, out _);
        RefreshPrimary();
    }

    public void Clear(string toolKey) => Complete(toolKey);

    public void ReportError(string toolKey, AppPage page, string title, string message, string? details = null)
    {
        Report(new OperationProgress(
            toolKey, page, title, null, null, null, null,
            IsActive: false, IsError: true, ErrorMessage: message, ErrorDetails: details), force: true);
    }

    public OperationProgress? GetForPage(AppPage page) =>
        _operations.Values.FirstOrDefault(o => o.Page == page && (o.IsActive || o.IsError));

    public IReadOnlyList<OperationProgress> GetActiveOperations() =>
        _operations.Values.Where(o => o.IsActive || o.IsError).OrderByDescending(o => o.IsError).ThenBy(o => o.StageLabel).ToList();

    private void RefreshPrimary()
    {
        if (!SynchronousDispatch)
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess() && !dispatcher.HasShutdownStarted && dispatcher.Thread.IsAlive)
            {
                dispatcher.BeginInvoke(RefreshPrimary);
                return;
            }
        }

        var active = _operations.Values.FirstOrDefault(o => o.IsActive)
                  ?? _operations.Values.FirstOrDefault(o => o.IsError);

        Primary = active;
        IsVisible = active is not null;

        if (active is null)
        {
            IsIndeterminate = false;
            PercentValue = 0;
            TaskbarState = TaskbarItemProgressState.None;
            TaskbarValue = 0;
            TraySummary = "Smart Disk HUB";
        }
        else if (active.IsError)
        {
            IsIndeterminate = false;
            PercentValue = 0;
            TaskbarState = TaskbarItemProgressState.Error;
            TaskbarValue = 1.0;
            TraySummary = TrayService.FormatTooltip($"Smart Disk HUB · {active.StageLabel}: {active.ErrorMessage}");
        }
        else if (active.Percent is double pct)
        {
            var clamped = Math.Clamp(pct, 0, 100);
            IsIndeterminate = false;
            PercentValue = clamped;
            TaskbarState = TaskbarItemProgressState.Normal;
            TaskbarValue = clamped / 100.0;
            TraySummary = TrayService.FormatTooltip($"Smart Disk HUB · {active.StageLabel} ({clamped:F0}%)");
        }
        else
        {
            IsIndeterminate = true;
            PercentValue = 0;
            TaskbarState = TaskbarItemProgressState.Indeterminate;
            TaskbarValue = 0;
            TraySummary = TrayService.FormatTooltip($"Smart Disk HUB · {active.StageLabel}");
        }

        CancelPrimaryCommand.NotifyCanExecuteChanged();
        OperationsChanged?.Invoke();
    }
}
