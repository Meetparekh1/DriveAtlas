using System.Text.Json;

namespace SmartDiskHub.Domain;

/// <summary>
/// Runtime feature flags loaded from <c>config/feature-flags.json</c> beside the executable.
/// Missing or invalid configuration safely falls back to all flags disabled.
/// </summary>
public sealed record FeatureFlags
{
    public bool SafeDeleteService { get; init; } = true;
    public bool ScaledVacuum { get; init; }
    public bool BatchedDeleteLog { get; init; }
    public bool SinglePassVerifiedCopy { get; init; }
    public bool HashingIoCap { get; init; }
    public bool StartupRecoveryFirst { get; init; }

    public static FeatureFlags Default { get; } = new();

    public static string DefaultConfigPath =>
        Path.Combine(AppContext.BaseDirectory, "config", "feature-flags.json");

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static FeatureFlags Load(string? path = null, Action<string>? logWarning = null)
    {
        var configPath = string.IsNullOrWhiteSpace(path) ? DefaultConfigPath : path;
        try
        {
            if (!File.Exists(configPath))
            {
                logWarning?.Invoke($"Feature flags file not found at '{configPath}'. Falling back to safe defaults.");
                return Default;
            }

            var json = File.ReadAllText(configPath);
            var parsed = JsonSerializer.Deserialize<FeatureFlags>(json, SerializerOptions);
            if (parsed is null)
            {
                logWarning?.Invoke($"Feature flags file '{configPath}' was empty or null. Falling back to safe defaults.");
                return Default;
            }

            return parsed;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            logWarning?.Invoke($"Failed to load feature flags from '{configPath}': {ex.Message}. Falling back to safe defaults.");
            return Default;
        }
    }
}
