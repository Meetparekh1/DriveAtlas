namespace SmartDiskHub.Domain.Safety;

/// <summary>
/// Scope identifying which workflow is requesting a deletion safety check.
/// </summary>
public enum DeletionScope
{
    AutoCleaner,
    UserConfirmedDuplicates,
    UserConfirmedCompare,
    UserConfirmedSync
}

/// <summary>
/// Machine-readable reason codes for <see cref="SafetyDecision"/>.
/// Used for aggregate counting in logs instead of logging every path.
/// </summary>
public enum SafetyReasonCode
{
    Allowed,
    AllowedExtensionException,
    AllowedLinkObjectDeletion,
    ConfigUnavailable,
    UnsupportedScope,
    EmptyPath,
    RelativePath,
    InvalidPath,
    DevicePathRejected,
    UncProtectedPath,
    DriveRootBlocked,
    ProtectedFolder,
    SystemExtension,
    AutoCleanerPersonalFolder,
    AutoCleanerOutsideUserAllowList,
    ReparsePointBlockedInAutoCleaner,
    ReparsePointTargetProtected,
    CloudPlaceholderBlocked,
    UserConfirmationRequired,
    NotUnderUserAddedRoot
}

/// <summary>
/// Outcome returned by <see cref="IPathSafetyGuard.Check(string, DeletionScope)"/>.
/// </summary>
public sealed record SafetyDecision(bool IsAllowed, SafetyReasonCode ReasonCode, string Message)
{
    public static SafetyDecision Allow(SafetyReasonCode reasonCode, string message) =>
        new(true, reasonCode, message);

    public static SafetyDecision Block(SafetyReasonCode reasonCode, string message) =>
        new(false, reasonCode, message);
}

/// <summary>
/// Optional contextual flags for strict exception and link-deletion checks.
/// </summary>
public sealed record SafetyCheckContext
{
    public static SafetyCheckContext Default { get; } = new();

    /// <summary>
    /// Allows extended-length device prefix (<c>\\?\</c>) solely for Phase 2 long-path Recycle Bin deletion.
    /// Underlying target path is still normalized and checked against all safety rules.
    /// </summary>
    public bool AllowExtendedDevicePathForLongRecycleBin { get; init; }

    /// <summary>
    /// True only when the user explicitly confirmed this specific item in the preview list.
    /// </summary>
    public bool UserConfirmedItem { get; init; }

    /// <summary>
    /// User-added roots configured in Settings for the active scope.
    /// Required for the strict system-extension exception.
    /// </summary>
    public IReadOnlyList<string>? UserAddedRoots { get; init; }

    /// <summary>
    /// True when deleting only the reparse-point link object itself (never its target).
    /// </summary>
    public bool IsLinkObjectDeletion { get; init; }
}

/// <summary>
/// Central, config-driven safety gate for filesystem deletion and scan exclusion decisions.
/// </summary>
public interface IPathSafetyGuard
{
    /// <summary>
    /// True when <c>config/safety-rules.json</c> was missing or invalid and all deletions are blocked.
    /// </summary>
    bool IsFailClosed { get; }

    /// <summary>
    /// Evaluates whether <paramref name="path"/> may be deleted under <paramref name="scope"/>.
    /// </summary>
    SafetyDecision Check(string path, DeletionScope scope);

    /// <summary>
    /// Evaluates whether <paramref name="path"/> may be deleted under <paramref name="scope"/>
    /// with explicit exception/link context.
    /// </summary>
    SafetyDecision Check(string path, DeletionScope scope, SafetyCheckContext context);

    /// <summary>
    /// Returns true if <paramref name="name"/> is a protected folder name defined in safety rules.
    /// </summary>
    bool IsAlwaysBlockedFolderName(string? name);

    /// <summary>
    /// Returns true if <paramref name="pathOrName"/> carries a protected system extension.
    /// </summary>
    bool IsSystemExtension(string? pathOrName);

    /// <summary>
    /// Returns true if <paramref name="path"/> is a cloud-only placeholder (without hydrating it).
    /// </summary>
    bool IsCloudPlaceholder(string path);

    /// <summary>
    /// Returns true if <paramref name="path"/> is a reparse point (junction, symlink, etc.).
    /// </summary>
    bool IsReparsePoint(string path);

    /// <summary>
    /// Returns true when scanning should record <paramref name="path"/> as a link/placeholder
    /// and skip descending into its contents.
    /// </summary>
    bool ShouldSkipDuringScan(string path, out string? skipReason);

    /// <summary>
    /// Snapshot of aggregate <see cref="SafetyReasonCode"/> counts recorded by this guard.
    /// </summary>
    IReadOnlyDictionary<SafetyReasonCode, long> GetReasonCounts();
}
