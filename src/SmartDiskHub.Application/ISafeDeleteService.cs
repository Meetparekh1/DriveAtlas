using SmartDiskHub.Domain.Safety;

namespace SmartDiskHub.Application;

/// <summary>
/// Options controlling <see cref="ISafeDeleteService.DeleteAsync"/> execution.
/// </summary>
public sealed record SafeDeleteOptions
{
    public static SafeDeleteOptions Default { get; } = new();

    /// <summary>
    /// True only when the caller has explicitly confirmed permanent deletion
    /// (required when the Recycle Bin is unavailable or when <see cref="PreferPermanentDelete"/> is true).
    /// </summary>
    public bool ConfirmPermanentDelete { get; init; }

    /// <summary>
    /// Requests permanent deletion instead of moving items to the Recycle Bin.
    /// Still requires <see cref="ConfirmPermanentDelete"/> to be true.
    /// </summary>
    public bool PreferPermanentDelete { get; init; }

    /// <summary>
    /// Optional additional safety guard context (e.g. <see cref="SafetyCheckContext.UserConfirmedItem"/>,
    /// <see cref="SafetyCheckContext.UserAddedRoots"/>, <see cref="SafetyCheckContext.IsLinkObjectDeletion"/>).
    /// </summary>
    public SafetyCheckContext? SafetyContext { get; init; }
}

/// <summary>
/// Per-item failure detail returned by <see cref="ISafeDeleteService"/>.
/// </summary>
public sealed record DeleteFailedItem(string Path, string Error, int? HResult = null);

/// <summary>
/// Per-item safety block detail returned by <see cref="ISafeDeleteService"/>.
/// </summary>
public sealed record DeleteBlockedItem(string Path, SafetyReasonCode ReasonCode, string Message);

/// <summary>
/// Structured outcome contract for <see cref="ISafeDeleteService.DeleteAsync"/>.
/// Callers must log and display ONLY <see cref="SucceededPaths"/> as deleted.
/// </summary>
public sealed record SafeDeleteResult(
    IReadOnlyList<string> SucceededPaths,
    IReadOnlyList<DeleteFailedItem> FailedItems,
    IReadOnlyList<DeleteBlockedItem> BlockedItems,
    bool RequiresPermanentConfirmation,
    long ReclaimedBytes)
{
    public static SafeDeleteResult Empty { get; } = new([], [], [], false, 0);
}

/// <summary>
/// Central deletion service enforcing safety guard checks, reparse-point re-checks,
/// reliable Recycle Bin availability detection, explicit permanent-delete confirmation,
/// and long-path COM IFileOperation execution.
/// </summary>
public interface ISafeDeleteService
{
    /// <summary>
    /// Evaluates whether the volume hosting <paramref name="path"/> reliably supports the Recycle Bin.
    /// </summary>
    bool IsRecycleBinAvailable(string path, out string reason);

    /// <summary>
    /// Deletes the specified paths under <paramref name="scope"/> following the exact safe-delete pipeline.
    /// </summary>
    Task<SafeDeleteResult> DeleteAsync(
        IEnumerable<string> paths,
        DeletionScope scope,
        SafeDeleteOptions? options = null,
        CancellationToken cancellationToken = default);
}
