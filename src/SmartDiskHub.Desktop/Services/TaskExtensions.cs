namespace SmartDiskHub.Desktop.Services;

/// <summary>
/// Safe fire-and-forget helper so background Tasks never silently drop unhandled exceptions.
/// </summary>
public static class TaskExtensions
{
    public static void SafeFireAndForget(
        this Task task,
        AppLogService? log = null,
        Action<Exception>? onError = null,
        string context = "BackgroundTask")
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.IsCompletedSuccessfully) return;
        _ = ObserveAsync(task, log, onError, context);
    }

    private static async Task ObserveAsync(
        Task task,
        AppLogService? log,
        Action<Exception>? onError,
        string context)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown/navigation cancellation
        }
        catch (Exception ex)
        {
            log?.Error(context, ex);
            onError?.Invoke(ex);
        }
    }
}
