using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SmartDiskHub.Domain.Safety;

/// <summary>
/// Config-driven implementation of <see cref="IPathSafetyGuard"/>.
/// Fails closed (blocks every deletion) when <c>config/safety-rules.json</c> is missing or invalid.
/// </summary>
public sealed class PathSafetyGuard : IPathSafetyGuard
{
    // Windows cloud/reparse attribute flags (no content hydration when inspecting attributes).
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
    private const FileAttributes CloudPlaceholderMask = FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess;

    private readonly SafetyRulesConfig? _rules;
    private readonly string? _loadError;
    private readonly HashSet<string> _protectedFolders;
    private readonly HashSet<string> _systemExtensions;
    private readonly HashSet<string> _scanExcludedExtensions;
    private readonly HashSet<string> _personalFolders;
    private readonly HashSet<string> _dotPersonalFolders;
    private readonly HashSet<string> _supportedScopes;
    private readonly HashSet<string> _uncProtectedShares;
    private readonly string[] _systemSubpathMarkers;
    private readonly string[] _defaultScanExcludedFolders;
    private readonly HashSet<string> _defaultWindowsSystemExcludedFolders;
    private readonly string _userProfile;
    private readonly List<string> _autoCleanerAllowedUserRoots;
    private readonly ConcurrentDictionary<SafetyReasonCode, long> _reasonCounts = new();

    public bool IsFailClosed => _rules is null;
    public string CloudPlaceholderDisplayText => _rules?.CloudPlaceholderDisplayText ?? "cloud file, not on this PC";
    public IReadOnlyList<string> DefaultScanExcludedFolders => _defaultScanExcludedFolders;
    public IReadOnlyCollection<string> DefaultWindowsSystemExcludedFolders => _defaultWindowsSystemExcludedFolders;

    public PathSafetyGuard(
        SafetyRulesConfig? rules,
        string? loadError = null,
        string? userProfileOverride = null,
        IReadOnlyCollection<string>? extraAllowedUserRoots = null)
    {
        _rules = rules;
        _loadError = loadError;

        _protectedFolders = new HashSet<string>(
            rules?.ProtectedFolders ?? [],
            StringComparer.OrdinalIgnoreCase);

        _systemExtensions = new HashSet<string>(
            rules?.SystemExtensions ?? [],
            StringComparer.OrdinalIgnoreCase);

        _scanExcludedExtensions = new HashSet<string>(
            rules?.ScanExcludedExtensions ?? [],
            StringComparer.OrdinalIgnoreCase);

        _personalFolders = new HashSet<string>(
            rules?.PersonalFolders ?? [],
            StringComparer.OrdinalIgnoreCase);

        _dotPersonalFolders = _personalFolders
            .Where(static p => p.StartsWith('.'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _supportedScopes = new HashSet<string>(
            rules?.SupportedScopes ?? [],
            StringComparer.OrdinalIgnoreCase);

        _uncProtectedShares = new HashSet<string>(
            rules?.UncProtectedSharePrefixes ?? [],
            StringComparer.OrdinalIgnoreCase);

        _systemSubpathMarkers = (rules?.SystemSubpathMarkers ?? []).ToArray();
        _defaultScanExcludedFolders = (rules?.DefaultScanExcludedFolders ?? []).ToArray();
        _defaultWindowsSystemExcludedFolders = new HashSet<string>(
            rules?.DefaultWindowsSystemExcludedFolders ?? [],
            StringComparer.OrdinalIgnoreCase);

        var profile = string.IsNullOrWhiteSpace(userProfileOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userProfileOverride;
        _userProfile = TryNormalizePath(profile) ?? string.Empty;

        _autoCleanerAllowedUserRoots = BuildAllowedUserRoots(rules, extraAllowedUserRoots);
    }

    /// <summary>
    /// Loads <c>config/safety-rules.json</c> from disk. Fails closed if missing or invalid.
    /// </summary>
    public static PathSafetyGuard LoadFromFile(
        string? path = null,
        Action<string>? logWarning = null,
        string? userProfileOverride = null,
        IReadOnlyCollection<string>? extraAllowedUserRoots = null)
    {
        var (config, error) = SafetyRulesConfig.Load(path, logWarning);
        return new PathSafetyGuard(config, error, userProfileOverride, extraAllowedUserRoots);
    }

    public SafetyDecision Check(string path, DeletionScope scope) =>
        Check(path, scope, SafetyCheckContext.Default);

    public SafetyDecision Check(string path, DeletionScope scope, SafetyCheckContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var decision = Evaluate(path, scope, context);
        _reasonCounts.AddOrUpdate(decision.ReasonCode, 1, static (_, c) => c + 1);
        return decision;
    }

    public bool IsAlwaysBlockedFolderName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && _protectedFolders.Contains(name.Trim());

    public bool IsWindowsSystemExcludedFolderName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && _defaultWindowsSystemExcludedFolders.Contains(name.Trim());

    public bool IsSystemExtension(string? pathOrName)
    {
        if (string.IsNullOrEmpty(pathOrName)) return false;
        var ext = Path.GetExtension(StripAlternateDataStream(pathOrName));
        return ext.Length > 0 && _systemExtensions.Contains(ext);
    }

    public bool IsScanExcludedExtension(string? pathOrName)
    {
        if (string.IsNullOrEmpty(pathOrName)) return false;
        var ext = Path.GetExtension(StripAlternateDataStream(pathOrName));
        return ext.Length > 0 && (_systemExtensions.Contains(ext) || _scanExcludedExtensions.Contains(ext));
    }

    public bool IsSystemSubpath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var normalized = path.Replace('\\', '/').TrimStart('/');
        foreach (var protectedFolder in _protectedFolders)
        {
            if (normalized.StartsWith(protectedFolder + "/", StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals(protectedFolder, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        foreach (var marker in _systemSubpathMarkers)
        {
            if (normalized.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public bool IsCloudPlaceholder(string path)
    {
        if (!TryGetAttributesNoHydrate(path, out var attrs)) return false;
        return (attrs & CloudPlaceholderMask) != 0;
    }

    public bool IsReparsePoint(string path)
    {
        if (!TryGetAttributesNoHydrate(path, out var attrs)) return false;
        return (attrs & FileAttributes.ReparsePoint) != 0;
    }

    public bool ShouldSkipDuringScan(string path, out string? skipReason)
    {
        skipReason = null;
        if (!TryGetAttributesNoHydrate(path, out var attrs)) return false;

        if ((attrs & CloudPlaceholderMask) != 0)
        {
            skipReason = CloudPlaceholderDisplayText;
            return true;
        }

        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            skipReason = "Reparse point (link): skipped contents.";
            return true;
        }

        return false;
    }

    public IReadOnlyDictionary<SafetyReasonCode, long> GetReasonCounts() =>
        new Dictionary<SafetyReasonCode, long>(_reasonCounts);

    private SafetyDecision Evaluate(string? rawPath, DeletionScope scope, SafetyCheckContext context)
    {
        // 1.3 Fail closed when safety-rules.json is missing or invalid.
        if (_rules is null)
        {
            return SafetyDecision.Block(
                SafetyReasonCode.ConfigUnavailable,
                _loadError ?? "Safety rules configuration is unavailable. All deletions are blocked.");
        }

        if (!_supportedScopes.Contains(scope.ToString()))
        {
            return SafetyDecision.Block(
                SafetyReasonCode.UnsupportedScope,
                $"Deletion scope '{scope}' is not enabled in safety-rules.json.");
        }

        // 1.2 Input normalisation.
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return SafetyDecision.Block(SafetyReasonCode.EmptyPath, "Path is empty or whitespace.");
        }

        var candidate = rawPath.Trim();

        // Reject device paths (\\?\, \\.\) unless explicitly allowed for Phase 2 long-path Recycle Bin deletion.
        if (candidate.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return SafetyDecision.Block(
                SafetyReasonCode.DevicePathRejected,
                "Device paths (\\\\.\\) are never allowed for deletion.");
        }

        if (candidate.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            if (!context.AllowExtendedDevicePathForLongRecycleBin)
            {
                return SafetyDecision.Block(
                    SafetyReasonCode.DevicePathRejected,
                    "Extended device paths (\\\\?\\) are rejected outside long-path Recycle Bin deletion.");
            }

            candidate = UnwrapExtendedPrefix(candidate);
        }

        if (!Path.IsPathFullyQualified(candidate))
        {
            return SafetyDecision.Block(
                SafetyReasonCode.RelativePath,
                "Relative paths are rejected. An absolute path is required.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(candidate);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return SafetyDecision.Block(
                SafetyReasonCode.InvalidPath,
                $"Path could not be normalized: {ex.Message}");
        }

        // Reject NTFS Alternate Data Streams (colon after drive root prefix).
        if (HasAlternateDataStream(fullPath))
        {
            return SafetyDecision.Block(
                SafetyReasonCode.InvalidPath,
                "NTFS alternate data streams are not allowed for deletion.");
        }

        // Expand Windows 8.3 short names (e.g., WINDOW~1, PROGRA~1) only when '~' is present (zero overhead otherwise).
        if (fullPath.Contains('~'))
        {
            var longPath = TryExpandLongPath(fullPath);
            if (!string.IsNullOrEmpty(longPath))
                fullPath = longPath;
        }

        // Check UNC paths for protected shares or protected folders.
        if (IsUncPath(fullPath))
        {
            var uncDecision = CheckUncProtected(fullPath);
            if (uncDecision is not null) return uncDecision;
        }

        // 1.5 Always blocked: drive roots and protected folders (every scope).
        var alwaysBlocked = CheckAlwaysBlockedLocation(fullPath);
        if (alwaysBlocked is not null) return alwaysBlocked;

        // 1.8 Reparse points & cloud placeholders (no hydration). Fail closed if attributes cannot be read.
        var attrResult = TryGetAttributesNoHydrateDetailed(fullPath, out var attrs);
        if (attrResult == AttributeReadStatus.AccessOrIoError)
        {
            return SafetyDecision.Block(
                SafetyReasonCode.InvalidPath,
                "Item attributes could not be verified safely (access denied or I/O error).");
        }
        if (attrResult == AttributeReadStatus.Ok)
        {
            if ((attrs & CloudPlaceholderMask) != 0 && scope == DeletionScope.AutoCleaner)
            {
                return SafetyDecision.Block(
                    SafetyReasonCode.CloudPlaceholderBlocked,
                    CloudPlaceholderDisplayText);
            }

            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                var targetDecision = CheckResolvedLinkTarget(fullPath, (attrs & FileAttributes.Directory) != 0);
                if (targetDecision is not null) return targetDecision;

                if (scope == DeletionScope.AutoCleaner)
                {
                    return SafetyDecision.Block(
                        SafetyReasonCode.ReparsePointBlockedInAutoCleaner,
                        "Reparse points (links/junctions) cannot be deleted by AutoCleaner.");
                }

                if (context.IsLinkObjectDeletion)
                {
                    if (!context.UserConfirmedItem)
                    {
                        return SafetyDecision.Block(
                            SafetyReasonCode.UserConfirmationRequired,
                            "Deleting a link object requires explicit user confirmation for that item.");
                    }

                    return SafetyDecision.Allow(
                        SafetyReasonCode.AllowedLinkObjectDeletion,
                        "Link object deletion allowed in user-confirmed scope (target will not be touched).");
                }
            }
        }

        // Check if any ancestor directory is a reparse point resolving to a protected location.
        var ancestorTargetDecision = CheckAncestorReparseTargets(fullPath);
        if (ancestorTargetDecision is not null) return ancestorTargetDecision;

        // 1.7 AutoCleaner blocked locations (checked before extension exception since AutoCleaner never gets it).
        if (scope == DeletionScope.AutoCleaner)
        {
            var autoCleanerDecision = CheckAutoCleanerLocation(fullPath);
            if (autoCleanerDecision is not null) return autoCleanerDecision;
        }

        // 1.5 & 1.6 System extensions and strict user-confirmed exception.
        if (IsSystemExtension(fullPath))
        {
            if (scope == DeletionScope.AutoCleaner)
            {
                return SafetyDecision.Block(
                    SafetyReasonCode.SystemExtension,
                    $"System extension '{Path.GetExtension(fullPath)}' is always blocked in AutoCleaner.");
            }

            if (!context.UserConfirmedItem)
            {
                return SafetyDecision.Block(
                    SafetyReasonCode.UserConfirmationRequired,
                    $"System extension '{Path.GetExtension(fullPath)}' requires explicit confirmation of the specific item.");
            }

            if (!IsUnderAnyNormalizedRoot(fullPath, context.UserAddedRoots))
            {
                return SafetyDecision.Block(
                    SafetyReasonCode.NotUnderUserAddedRoot,
                    $"System extension '{Path.GetExtension(fullPath)}' is only allowed under a user-added root for this scope.");
            }

            return SafetyDecision.Allow(
                SafetyReasonCode.AllowedExtensionException,
                "System extension allowed under strict user-confirmed exception.");
        }

        return SafetyDecision.Allow(SafetyReasonCode.Allowed, "Path passed all safety checks.");
    }

    private SafetyDecision? CheckUncProtected(string fullPath)
    {
        var withoutPrefix = fullPath.TrimStart('\\');
        var segments = withoutPrefix.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length >= 2)
        {
            var share = segments[1];
            if (_uncProtectedShares.Contains(share))
            {
                return SafetyDecision.Block(
                    SafetyReasonCode.UncProtectedPath,
                    $"UNC administrative/protected share '\\\\{segments[0]}\\{share}' is blocked.");
            }

            for (var i = 2; i < segments.Length; i++)
            {
                if (_protectedFolders.Contains(segments[i]))
                {
                    return SafetyDecision.Block(
                        SafetyReasonCode.UncProtectedPath,
                        $"UNC path targets protected folder '{segments[i]}'.");
                }
            }
        }
        return null;
    }

    private SafetyDecision? CheckAlwaysBlockedLocation(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (!string.IsNullOrEmpty(root) &&
            string.Equals(TrimSeparators(fullPath), TrimSeparators(root), StringComparison.OrdinalIgnoreCase))
        {
            return SafetyDecision.Block(
                SafetyReasonCode.DriveRootBlocked,
                "Drive roots can never be deleted.");
        }

        var relativeToRoot = !string.IsNullOrEmpty(root) && fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            ? fullPath[root.Length..]
            : fullPath;

        var segments = relativeToRoot.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (_protectedFolders.Contains(segment))
            {
                return SafetyDecision.Block(
                    SafetyReasonCode.ProtectedFolder,
                    $"Path is at or under protected folder '{segment}'.");
            }
        }

        return null;
    }

    private SafetyDecision? CheckAutoCleanerLocation(string fullPath)
    {
        // Check dot-prefixed personal folders (.ssh, .git, .gnupg) anywhere in AutoCleaner.
        var segments = fullPath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (_dotPersonalFolders.Contains(segment))
            {
                return SafetyDecision.Block(
                    SafetyReasonCode.AutoCleanerPersonalFolder,
                    $"Folder '{segment}' is blocked in AutoCleaner.");
            }
        }

        if (string.IsNullOrEmpty(_userProfile) || !IsUnderDirectory(fullPath, _userProfile))
            return null;

        // Check personal folders under %USERPROFILE% before checking temp/cache allow-list.
        var rel = fullPath[_userProfile.Length..].TrimStart('\\', '/');
        var firstSegment = rel.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (!string.IsNullOrEmpty(firstSegment) && _personalFolders.Contains(firstSegment))
        {
            return SafetyDecision.Block(
                SafetyReasonCode.AutoCleanerPersonalFolder,
                $"Personal folder '{firstSegment}' under user profile is blocked in AutoCleaner.");
        }

        // Under %USERPROFILE%: allowed ONLY if inside configured temp/cache allow-list.
        foreach (var allowedRoot in _autoCleanerAllowedUserRoots)
        {
            if (IsUnderDirectory(fullPath, allowedRoot))
                return null;
        }

        return SafetyDecision.Block(
            SafetyReasonCode.AutoCleanerOutsideUserAllowList,
            "Path under user profile is outside the AutoCleaner temp/cache allow-list.");
    }

    private SafetyDecision? CheckResolvedLinkTarget(string fullPath, bool isDirectory)
    {
        try
        {
            FileSystemInfo info = isDirectory ? new DirectoryInfo(fullPath) : new FileInfo(fullPath);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is null) return null;

            var targetPath = TryNormalizePath(target.FullName);
            if (targetPath is null)
            {
                return SafetyDecision.Block(
                    SafetyReasonCode.ReparsePointTargetProtected,
                    "Link target could not be normalized safely.");
            }

            if (IsUncPath(targetPath) && CheckUncProtected(targetPath) is not null)
            {
                return SafetyDecision.Block(
                    SafetyReasonCode.ReparsePointTargetProtected,
                    "Link target resolves to a protected UNC path.");
            }

            if (CheckAlwaysBlockedLocation(targetPath) is not null)
            {
                return SafetyDecision.Block(
                    SafetyReasonCode.ReparsePointTargetProtected,
                    "Link target resolves to an always-blocked protected location.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Cannot verify target safely; fail closed for reparse points.
            return SafetyDecision.Block(
                SafetyReasonCode.ReparsePointTargetProtected,
                $"Link target could not be resolved: {ex.Message}");
        }

        return null;
    }

    private SafetyDecision? CheckAncestorReparseTargets(string fullPath)
    {
        var current = Path.GetDirectoryName(fullPath);
        while (!string.IsNullOrEmpty(current))
        {
            if (TryGetAttributesNoHydrate(current, out var attrs) && (attrs & FileAttributes.ReparsePoint) != 0)
            {
                var decision = CheckResolvedLinkTarget(current, isDirectory: true);
                if (decision is not null) return decision;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) break;
            current = parent;
        }
        return null;
    }

    private static List<string> BuildAllowedUserRoots(
        SafetyRulesConfig? rules,
        IReadOnlyCollection<string>? extraAllowedUserRoots)
    {
        var roots = new List<string>();
        if (rules is not null)
        {
            foreach (var entry in rules.AutoCleanerAllowedUserSubpaths)
            {
                if (string.IsNullOrWhiteSpace(entry)) continue;
                var expanded = Environment.ExpandEnvironmentVariables(entry);
                var normalized = TryNormalizePath(expanded);
                if (!string.IsNullOrEmpty(normalized))
                    roots.Add(normalized);
            }
        }

        if (extraAllowedUserRoots is not null)
        {
            foreach (var entry in extraAllowedUserRoots)
            {
                var normalized = TryNormalizePath(entry);
                if (!string.IsNullOrEmpty(normalized))
                    roots.Add(normalized);
            }
        }

        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsUnderAnyNormalizedRoot(string fullPath, IReadOnlyList<string>? roots)
    {
        if (roots is null || roots.Count == 0) return false;
        foreach (var root in roots)
        {
            var normalizedRoot = TryNormalizePath(root);
            if (!string.IsNullOrEmpty(normalizedRoot) && IsUnderDirectory(fullPath, normalizedRoot))
                return true;
        }
        return false;
    }

    private static bool IsUnderDirectory(string fullPath, string directoryPath)
    {
        var trimmedDir = TrimSeparators(directoryPath);
        var trimmedPath = TrimSeparators(fullPath);
        if (string.Equals(trimmedPath, trimmedDir, StringComparison.OrdinalIgnoreCase))
            return true;
        return trimmedPath.StartsWith(trimmedDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || trimmedPath.StartsWith(trimmedDir + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUncPath(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) &&
        !path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
        !path.StartsWith(@"\\.\", StringComparison.Ordinal);

    private static string UnwrapExtendedPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[@"\\?\UNC\".Length..];
        return path[@"\\?\".Length..];
    }

    private static string TrimSeparators(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string? TryNormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return Path.GetFullPath(path.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private enum AttributeReadStatus { Ok, NotFound, AccessOrIoError }

    private static bool TryGetAttributesNoHydrate(string path, out FileAttributes attributes) =>
        TryGetAttributesNoHydrateDetailed(path, out attributes) == AttributeReadStatus.Ok;

    private static AttributeReadStatus TryGetAttributesNoHydrateDetailed(string path, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(path);
            return AttributeReadStatus.Ok;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            attributes = default;
            return AttributeReadStatus.NotFound;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            attributes = default;
            return AttributeReadStatus.AccessOrIoError;
        }
    }

    private static bool HasAlternateDataStream(string fullPath)
    {
        var searchStart = fullPath.Length >= 2 && fullPath[1] == ':' ? 2 : 0;
        return fullPath.IndexOf(':', searchStart) >= 0;
    }

    private static string StripAlternateDataStream(string pathOrName)
    {
        var searchStart = pathOrName.Length >= 2 && pathOrName[1] == ':' ? 2 : 0;
        var colon = pathOrName.IndexOf(':', searchStart);
        return colon >= 0 ? pathOrName[..colon] : pathOrName;
    }

    private static string? TryExpandLongPath(string path)
    {
        try
        {
            var needed = GetLongPathNameW(path, null, 0);
            if (needed <= 0) return null;
            var buffer = new char[needed];
            var written = GetLongPathNameW(path, buffer, buffer.Length);
            if (written <= 0) return null;
            return new string(buffer, 0, written);
        }
        catch
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetLongPathNameW(
        string lpszShortPath,
        [Out] char[]? lpszLongPath,
        int cchBuffer);
}
