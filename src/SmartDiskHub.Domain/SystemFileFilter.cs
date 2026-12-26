namespace SmartDiskHub.Domain;

public static class SystemFileFilter
{
    public static IReadOnlyList<string> DefaultExcludedFolders { get; } =
    [
        ".git",
        "node_modules",
        "Windows",
        "Program Files",
        "Program Files (x86)",
        "ProgramData",
        "Recovery",
        "PerfLogs",
        "$WinREAgent"
    ];

    private static readonly string[] SystemRootPrefixes =
    [
        "Windows/",
        "Program Files/",
        "Program Files (x86)/",
        "ProgramData/",
        "Recovery/",
        "PerfLogs/",
        "$WinREAgent/",
        "$Recycle.Bin/",
        "System Volume Information/"
    ];

    private static readonly string[] SystemSubpathMarkers =
    [
        "/AppData/Local/Microsoft/Edge/",
        "/AppData/Local/Google/Chrome/",
        "/AppData/Local/Packages/",
        "/AppData/Local/Temp/"
    ];

    private static readonly HashSet<string> SystemExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".exe", ".sys", ".msi", ".cab", ".cat", ".ocx",
        ".drv", ".evtx", ".etl", ".mui", ".winmd", ".pak"
    };

    public static bool IsSystemExtension(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var ext = Path.GetExtension(name);
        return ext.Length > 0 && SystemExtensions.Contains(ext);
    }

    public static bool IsSystemPath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        foreach (var prefix in SystemRootPrefixes)
        {
            if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals(prefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        foreach (var marker in SystemSubpathMarkers)
        {
            if (normalized.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsExcludedEntry(string? name, string? relativePath, CatalogueItemKind kind)
    {
        if (IsSystemPath(relativePath)) return true;
        return kind == CatalogueItemKind.File && IsSystemExtension(name);
    }
}
