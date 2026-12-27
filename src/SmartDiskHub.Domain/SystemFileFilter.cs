using SmartDiskHub.Domain.Safety;

namespace SmartDiskHub.Domain;

/// <summary>
/// Read-only scan/analysis filter backed by <see cref="PathSafetyGuard"/> and <c>config/safety-rules.json</c>.
/// No protected folder or system extension names are hard-coded in C#.
/// </summary>
public static class SystemFileFilter
{
    private static readonly Lazy<PathSafetyGuard> DefaultGuard =
        new(() => PathSafetyGuard.LoadFromFile());

    private static PathSafetyGuard? _overrideGuard;

    public static PathSafetyGuard Guard => _overrideGuard ?? DefaultGuard.Value;

    public static void Configure(PathSafetyGuard guard)
    {
        ArgumentNullException.ThrowIfNull(guard);
        _overrideGuard = guard;
    }

    public static IReadOnlyList<string> DefaultExcludedFolders =>
        Guard.DefaultScanExcludedFolders;

    public static bool IsProtectedFolderName(string? name) =>
        Guard.IsAlwaysBlockedFolderName(name);

    public static bool IsWindowsSystemExcludedFolderName(string? name) =>
        Guard.IsWindowsSystemExcludedFolderName(name);

    public static string CloudPlaceholderDisplayText =>
        Guard.CloudPlaceholderDisplayText;

    public static bool IsSystemExtension(string? name) =>
        Guard.IsScanExcludedExtension(name);

    public static bool IsSystemPath(string? relativePath) =>
        Guard.IsSystemSubpath(relativePath);

    public static bool IsExcludedEntry(string? name, string? relativePath, CatalogueItemKind kind)
    {
        if (IsSystemPath(relativePath)) return true;
        return kind == CatalogueItemKind.File && IsSystemExtension(name);
    }
}
