using System.Reflection;

namespace SmartDiskHub.Desktop.Services;

/// <summary>
/// Runtime wrapper for Windows.Security.Credentials.UI.UserConsentVerifier (Windows Hello)
/// without requiring a WinRT-specific TFM.
/// </summary>
public static class WindowsHelloService
{
    private static Type? VerifierType =>
        Type.GetType("Windows.Security.Credentials.UI.UserConsentVerifier, Windows.Security.Credentials.UI, ContentType=WindowsRuntime");

    public static async Task<bool> IsAvailableAsync()
    {
        try
        {
            var type = VerifierType;
            var method = type?.GetMethod("CheckAvailabilityAsync", BindingFlags.Public | BindingFlags.Static);
            if (method is null) return false;
            var op = method.Invoke(null, null);
            var result = await AwaitWinRtAsync(op);
            return string.Equals(result?.ToString(), "Available", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static async Task<(bool Ok, string Message)> VerifyAsync(string prompt = "Unlock Smart Disk HUB")
    {
        try
        {
            var type = VerifierType;
            var method = type?.GetMethod("RequestVerificationAsync", BindingFlags.Public | BindingFlags.Static, [typeof(string)]);
            if (method is null) return (false, "Windows Hello is unavailable on this device.");
            var op = method.Invoke(null, [prompt]);
            var result = await AwaitWinRtAsync(op);
            var s = result?.ToString() ?? "";
            return s == "Verified" ? (true, "Verified") : (false, $"Verification not completed ({s}).");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static Task<object?> AwaitWinRtAsync(object? asyncOp)
    {
        if (asyncOp is null) return Task.FromResult<object?>(null);
        // Use System.WindowsRuntimeSystemExtensions if available, otherwise poll GetResults via Task.Run.
        return Task.Run<object?>(() =>
        {
            var opType = asyncOp.GetType();
            var statusProp = opType.GetProperty("Status");
            var getResults = opType.GetMethod("GetResults");
            while (true)
            {
                var status = statusProp?.GetValue(asyncOp)?.ToString();
                if (status is "Completed") return getResults?.Invoke(asyncOp, null);
                if (status is "Error" or "Canceled") return status;
                Thread.Sleep(40);
            }
        });
    }
}
