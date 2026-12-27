using System.Diagnostics;

namespace SmartDiskHub.Desktop.Services;

public sealed record ExceptionDecision(
    string Signature,
    int RepeatCount,
    bool ShouldLog,
    bool ShouldShowDialog,
    bool ShouldShowPageFailureCard,
    bool IsLayoutOrTemplateFailure,
    string RedactedDetails);

/// <summary>
/// Deduplicates unhandled exceptions by signature (type + message + top 3 stack frames),
/// detects repeating crashes (&gt;3 in 10s) and WPF layout/template failures,
/// ensures crash dialogs show at most once per signature per session, and triggers the in-app failure card.
/// </summary>
public sealed class UnhandledExceptionGuard
{
    public const int RepeatThreshold = 3;
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromSeconds(10);

    private static readonly string[] LayoutOrTemplateMarkers =
    [
        "MeasureCore",
        "ArrangeCore",
        "LoadTemplateXaml",
        "ApplyTemplate"
    ];

    private sealed class SignatureState
    {
        public DateTimeOffset WindowStart { get; set; }
        public int CountInWindow { get; set; }
        public int TotalCount { get; set; }
        public bool DialogShown { get; set; }
        public bool Logged { get; set; }
        public bool CardTriggered { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, SignatureState> _states = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock;

    public UnhandledExceptionGuard(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public static string BuildSignature(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        var typeName = ex.GetType().FullName ?? ex.GetType().Name;
        var message = ex.Message ?? string.Empty;
        var frames = ExtractTopFrames(ex, 3);
        return $"{typeName}|{message}|{string.Join(" -> ", frames)}";
    }

    public static bool HasLayoutOrTemplateFrame(Exception ex)
    {
        var stack = ex.StackTrace ?? ex.ToString();
        foreach (var marker in LayoutOrTemplateMarkers)
        {
            if (stack.Contains(marker, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public ExceptionDecision Evaluate(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        var now = _clock();
        var signature = BuildSignature(ex);
        var isLayout = HasLayoutOrTemplateFrame(ex);
        var redacted = AppLogService.Redact(ex.ToString());

        lock (_gate)
        {
            if (!_states.TryGetValue(signature, out var state))
            {
                state = new SignatureState { WindowStart = now };
                _states[signature] = state;
            }
            else if (now - state.WindowStart > RepeatWindow)
            {
                state.WindowStart = now;
                state.CountInWindow = 0;
            }

            state.CountInWindow++;
            state.TotalCount++;

            var isRepeating = state.CountInWindow > RepeatThreshold;
            var suppressDialog = isRepeating || isLayout || state.DialogShown;

            bool shouldShowDialog = !suppressDialog;
            if (shouldShowDialog)
                state.DialogShown = true;

            bool shouldShowCard = (isRepeating || isLayout) && !state.CardTriggered;
            if (shouldShowCard)
                state.CardTriggered = true;

            bool shouldLog = !state.Logged || isRepeating;
            if (!state.Logged)
                state.Logged = true;

            return new ExceptionDecision(
                Signature: signature,
                RepeatCount: state.TotalCount,
                ShouldLog: shouldLog,
                ShouldShowDialog: shouldShowDialog,
                ShouldShowPageFailureCard: shouldShowCard,
                IsLayoutOrTemplateFailure: isLayout,
                RedactedDetails: redacted);
        }
    }

    public int GetRepeatCount(string signature)
    {
        lock (_gate)
            return _states.TryGetValue(signature, out var state) ? state.TotalCount : 0;
    }

    private static IReadOnlyList<string> ExtractTopFrames(Exception ex, int maxFrames)
    {
        var result = new List<string>(maxFrames);
        var st = new StackTrace(ex, fNeedFileInfo: false);
        var frames = st.GetFrames();
        if (frames is { Length: > 0 })
        {
            foreach (var frame in frames)
            {
                var method = frame.GetMethod();
                if (method is null) continue;
                var type = method.DeclaringType?.FullName ?? "";
                result.Add(string.IsNullOrEmpty(type) ? method.Name : $"{type}.{method.Name}");
                if (result.Count >= maxFrames) break;
            }
        }

        // Fallback if Exception was never thrown (no StackTrace object frames)
        if (result.Count == 0 && !string.IsNullOrWhiteSpace(ex.StackTrace))
        {
            var lines = ex.StackTrace.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var line in lines)
            {
                result.Add(line);
                if (result.Count >= maxFrames) break;
            }
        }

        return result;
    }
}
