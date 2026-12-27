using System.Text.Json;

namespace SmartDiskHub.Domain.Safety;

/// <summary>
/// Configuration loaded from <c>config/safety-rules.json</c> beside the executable.
/// Rule names live in JSON, never hard-coded in C#.
/// </summary>
public sealed record SafetyRulesConfig
{
    public int Version { get; init; }
    public IReadOnlyList<string> ProtectedFolders { get; init; } = [];
    public IReadOnlyList<string> SystemExtensions { get; init; } = [];
    public IReadOnlyList<string> ScanExcludedExtensions { get; init; } = [];
    public IReadOnlyList<string> PersonalFolders { get; init; } = [];
    public IReadOnlyList<string> AutoCleanerAllowedUserSubpaths { get; init; } = [];
    public IReadOnlyList<string> SupportedScopes { get; init; } = [];
    public IReadOnlyList<string> UncProtectedSharePrefixes { get; init; } = [];
    public IReadOnlyList<string> SystemSubpathMarkers { get; init; } = [];
    public IReadOnlyList<string> DefaultScanExcludedFolders { get; init; } = [];
    public IReadOnlyList<string> DefaultWindowsSystemExcludedFolders { get; init; } = [];
    public string CloudPlaceholderDisplayText { get; init; } = "cloud file, not on this PC";

    public static string DefaultConfigPath =>
        Path.Combine(AppContext.BaseDirectory, "config", "safety-rules.json");

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>
    /// Loads and validates <c>config/safety-rules.json</c>.
    /// Returns <c>null</c> with a diagnostic message on any missing or invalid file (fail-closed).
    /// </summary>
    public static (SafetyRulesConfig? Config, string? Error) Load(string? path = null, Action<string>? logWarning = null)
    {
        var configPath = string.IsNullOrWhiteSpace(path) ? DefaultConfigPath : path;
        try
        {
            if (!File.Exists(configPath))
            {
                var msg = $"Safety rules file not found at '{configPath}'. Failing closed (all deletions blocked).";
                logWarning?.Invoke(msg);
                return (null, msg);
            }

            var json = File.ReadAllText(configPath);
            var parsed = JsonSerializer.Deserialize<SafetyRulesConfig>(json, SerializerOptions);
            if (parsed is null)
            {
                var msg = $"Safety rules file '{configPath}' was empty or null. Failing closed.";
                logWarning?.Invoke(msg);
                return (null, msg);
            }

            var validationError = Validate(parsed);
            if (validationError is not null)
            {
                var msg = $"Safety rules file '{configPath}' is invalid: {validationError}. Failing closed.";
                logWarning?.Invoke(msg);
                return (null, msg);
            }

            return (parsed, null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            var msg = $"Failed to load safety rules from '{configPath}': {ex.Message}. Failing closed.";
            logWarning?.Invoke(msg);
            return (null, msg);
        }
    }

    private static string? Validate(SafetyRulesConfig config)
    {
        if (config.Version < 1)
            return "version must be >= 1";
        if (config.ProtectedFolders.Count == 0)
            return "protectedFolders must not be empty";
        if (config.SystemExtensions.Count == 0)
            return "systemExtensions must not be empty";
        if (config.SupportedScopes.Count == 0)
            return "supportedScopes must not be empty";
        return null;
    }
}
