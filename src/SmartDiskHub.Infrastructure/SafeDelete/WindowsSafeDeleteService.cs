using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using SmartDiskHub.Application;
using SmartDiskHub.Domain.Safety;

namespace SmartDiskHub.Infrastructure.SafeDelete;

/// <summary>
/// Outcome of a single low-level COM <c>IFileOperation</c> delete attempt.
/// </summary>
public sealed record FileOperationDeleteOutcome(
    bool Succeeded,
    bool RecycleBinUnavailable,
    bool Aborted,
    int HResult,
    string ErrorMessage);

/// <summary>
/// Abstracts the COM <c>IFileOperation</c> execution step so pipeline ordering and
/// COPYENGINE_E_* / FOF_WANTNUKEWARNING handling can be unit-tested deterministically.
/// </summary>
public interface IFileOperationExecutor
{
    FileOperationDeleteOutcome DeleteItem(string fullPath, bool isDirectory, bool recycle);
}

/// <summary>
/// Production <see cref="ISafeDeleteService"/> backed by COM <c>IFileOperation</c>
/// with <c>IFileOperationProgressSink</c> verification so items are never silently nuked.
/// </summary>
public sealed class WindowsSafeDeleteService : ISafeDeleteService
{
    private readonly IPathSafetyGuard _safetyGuard;
    private readonly IRecycleBinProbe _recycleBinProbe;
    private readonly IFileOperationExecutor _executor;

    public WindowsSafeDeleteService(
        IPathSafetyGuard safetyGuard,
        IRecycleBinProbe? recycleBinProbe = null,
        IFileOperationExecutor? executor = null)
    {
        _safetyGuard = safetyGuard ?? throw new ArgumentNullException(nameof(safetyGuard));
        _recycleBinProbe = recycleBinProbe ?? new WindowsRecycleBinProbe();
        _executor = executor ?? new ComFileOperationExecutor();
    }

    public bool IsRecycleBinAvailable(string path, out string reason) =>
        _recycleBinProbe.IsAvailable(path, out reason);

    public Task<SafeDeleteResult> DeleteAsync(
        IEnumerable<string> paths,
        DeletionScope scope,
        SafeDeleteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var opts = options ?? SafeDeleteOptions.Default;
        var pathList = paths.ToList();
        if (pathList.Count == 0)
            return Task.FromResult(SafeDeleteResult.Empty);

        var tcs = new TaskCompletionSource<SafeDeleteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.SetResult(ExecuteBatchOnSta(pathList, scope, opts, cancellationToken));
            }
            catch (OperationCanceledException oce)
            {
                tcs.SetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "SmartDiskHub.SafeDelete.STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private SafeDeleteResult ExecuteBatchOnSta(
        IReadOnlyList<string> paths,
        DeletionScope scope,
        SafeDeleteOptions options,
        CancellationToken cancellationToken)
    {
        var succeeded = new List<string>();
        var failed = new List<DeleteFailedItem>();
        var blocked = new List<DeleteBlockedItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requiresPermanentConfirmation = false;
        long reclaimedBytes = 0;

        var baseContext = options.SafetyContext ?? SafetyCheckContext.Default;
        var checkContext = baseContext with { AllowExtendedDevicePathForLongRecycleBin = true };

        foreach (var rawPath in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Step 1: Re-run IPathSafetyGuard.Check with the active scope.
            var decision = _safetyGuard.Check(rawPath, scope, checkContext);
            if (!decision.IsAllowed)
            {
                blocked.Add(new DeleteBlockedItem(rawPath ?? string.Empty, decision.ReasonCode, decision.Message));
                continue;
            }

            var normalizedPath = NormalizeLogicalPath(rawPath!);
            if (!seen.Add(normalizedPath))
                continue;

            var ioPath = WindowsRecycleBinProbe.ToExtendedLengthPathIfLong(normalizedPath);

            // Step 2: Re-check FileAttributes.ReparsePoint immediately before delete.
            if (!TryGetAttributes(ioPath, out var attrs))
            {
                failed.Add(new DeleteFailedItem(normalizedPath, "Item not found or inaccessible."));
                continue;
            }

            var isDirectory = (attrs & FileAttributes.Directory) != 0;
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                if (scope == DeletionScope.AutoCleaner)
                {
                    blocked.Add(new DeleteBlockedItem(
                        normalizedPath,
                        SafetyReasonCode.ReparsePointBlockedInAutoCleaner,
                        "Reparse point detected immediately before delete; blocked in AutoCleaner."));
                    continue;
                }

                // Re-verify link target protection against latest filesystem state.
                var linkCheck = _safetyGuard.Check(normalizedPath, scope, checkContext);
                if (!linkCheck.IsAllowed)
                {
                    blocked.Add(new DeleteBlockedItem(normalizedPath, linkCheck.ReasonCode, linkCheck.Message));
                    continue;
                }

                if (!checkContext.IsLinkObjectDeletion)
                {
                    blocked.Add(new DeleteBlockedItem(
                        normalizedPath,
                        SafetyReasonCode.UserConfirmationRequired,
                        "Reparse point detected immediately before delete; explicit link-object confirmation is required."));
                    continue;
                }
            }

            long itemSize = 0;
            if (!isDirectory)
            {
                itemSize = TryGetFileLength(ioPath);
            }

            // Step 3: Determine Recycle Bin availability reliably (do not rely on SHQueryRecycleBin alone).
            bool useRecycle;
            if (options.PreferPermanentDelete)
            {
                // Step 4 (explicit permanent request still requires explicit confirmation).
                if (!options.ConfirmPermanentDelete)
                {
                    requiresPermanentConfirmation = true;
                    continue;
                }
                useRecycle = false;
            }
            else
            {
                var recycleAvailable = _recycleBinProbe.IsAvailable(normalizedPath, out var unavailableReason);
                // Step 4: If no Recycle Bin and caller did not confirm permanent delete, DO NOT delete.
                if (!recycleAvailable)
                {
                    if (!options.ConfirmPermanentDelete)
                    {
                        requiresPermanentConfirmation = true;
                        continue;
                    }
                    _ = unavailableReason;
                    useRecycle = false;
                }
                else
                {
                    useRecycle = true;
                }
            }

            // Step 5: Execute delete and record per-item outcome.
            var outcome = _executor.DeleteItem(normalizedPath, isDirectory, useRecycle);

            if (outcome.RecycleBinUnavailable)
            {
                if (!options.ConfirmPermanentDelete)
                {
                    requiresPermanentConfirmation = true;
                    continue;
                }

                // Caller explicitly confirmed permanent deletion; retry this item permanently.
                outcome = _executor.DeleteItem(normalizedPath, isDirectory, recycle: false);
            }

            if (outcome.Succeeded && !ItemExists(ioPath, isDirectory))
            {
                succeeded.Add(normalizedPath);
                reclaimedBytes += itemSize;
            }
            else
            {
                var errorText = outcome.Succeeded
                    ? "Delete operation reported success, but the item still exists on disk."
                    : outcome.ErrorMessage;
                failed.Add(new DeleteFailedItem(normalizedPath, errorText, outcome.HResult));
            }
        }

        return new SafeDeleteResult(
            succeeded,
            failed,
            blocked,
            requiresPermanentConfirmation,
            reclaimedBytes);
    }

    private static string NormalizeLogicalPath(string rawPath)
    {
        var unwrapped = WindowsRecycleBinProbe.StripExtendedLengthPrefix(rawPath.Trim());
        try
        {
            return Path.GetFullPath(unwrapped);
        }
        catch
        {
            return unwrapped;
        }
    }

    private static bool TryGetAttributes(string ioPath, out FileAttributes attrs)
    {
        try
        {
            attrs = File.GetAttributes(ioPath);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            attrs = default;
            return false;
        }
    }

    private static long TryGetFileLength(string ioPath)
    {
        try
        {
            return new FileInfo(ioPath).Length;
        }
        catch
        {
            return 0;
        }
    }

    private static bool ItemExists(string ioPath, bool isDirectory)
    {
        try
        {
            return isDirectory ? Directory.Exists(ioPath) : File.Exists(ioPath);
        }
        catch
        {
            return false;
        }
    }

    private sealed class ComFileOperationExecutor : IFileOperationExecutor
    {
        private const uint FofSilent = 0x0004;
        private const uint FofNoConfirmation = 0x0010;
        private const uint FofAllowUndo = 0x0040;
        private const uint FofNoErrorUi = 0x0400;
        private const uint FofWantNukeWarning = 0x4000;
        private const uint FofxRecycleOnDelete = 0x00080000;

        private const uint TsfDeleteRecycleIfPossible = 0x00000080;

        // sherrors.h COPYENGINE_E_* codes
        private const int CopyEngineEUserCancelled = unchecked((int)0x80270000);
        private const int CopyEngineERecycleUnknownError = unchecked((int)0x80270035);
        private const int CopyEngineERecycleForceNuke = unchecked((int)0x80270036);
        private const int CopyEngineERecycleSizeTooBig = unchecked((int)0x80270037);
        private const int CopyEngineERecyclePathTooLong = unchecked((int)0x80270038);
        private const int CopyEngineERecycleBinNotFound = unchecked((int)0x8027003A);
        private const int HResultErrorFileNotFound = unchecked((int)0x80070002);
        private const int HResultErrorPathNotFound = unchecked((int)0x80070003);

        private static readonly Guid FileOperationClsid = new("3AD05575-8857-4850-9277-11B85BDB8E09");
        private static readonly Guid ShellItemIid = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");

        public FileOperationDeleteOutcome DeleteItem(string fullPath, bool isDirectory, bool recycle)
        {
            var primary = ExecuteSingleComDelete(fullPath, isDirectory, recycle);
            if (!recycle || primary.Succeeded || !primary.RecycleBinUnavailable || fullPath.Length < 248)
                return primary;

            // Windows Shell's IFileOperation drops TSF_DELETE_RECYCLE_IF_POSSIBLE for paths >= MAX_PATH (260),
            // even when LongPathsEnabled=1. Stage via an O(1) same-volume rename to a short path so Windows
            // places the real item into $Recycle.Bin; restore immediately on any failure.
            return TryStageAndRecycleLongPath(fullPath, isDirectory, primary);
        }

        private static FileOperationDeleteOutcome TryStageAndRecycleLongPath(
            string fullPath,
            bool isDirectory,
            FileOperationDeleteOutcome originalOutcome)
        {
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrWhiteSpace(root))
                return originalOutcome;

            string? stageBase = null;
            var tempPath = Path.GetTempPath();
            var tempRoot = Path.GetPathRoot(tempPath);
            if (!string.IsNullOrWhiteSpace(tempRoot) &&
                string.Equals(tempRoot.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                stageBase = tempPath;
            }
            else
            {
                stageBase = root;
            }

            var stageDir = Path.Combine(stageBase, $".sdh-rb-{Guid.NewGuid():N}"[..16]);
            var extStageDir = WindowsRecycleBinProbe.ToExtendedLengthPath(stageDir);
            var extFullPath = WindowsRecycleBinProbe.ToExtendedLengthPath(fullPath);

            var originalName = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var stagedPath = Path.Combine(stageDir, originalName);
            if (stagedPath.Length >= 240)
            {
                var ext = isDirectory ? string.Empty : Path.GetExtension(originalName);
                if (ext.Length > 16) ext = ext[..16];
                stagedPath = Path.Combine(stageDir, $"item_{Guid.NewGuid():N}"[..13] + ext);
            }
            var extStagedPath = WindowsRecycleBinProbe.ToExtendedLengthPath(stagedPath);

            bool movedToStage = false;
            try
            {
                Directory.CreateDirectory(extStageDir);
                TryRestrictStagingAclToCurrentUser(extStageDir);
                if (isDirectory)
                    Directory.Move(extFullPath, extStagedPath);
                else
                    File.Move(extFullPath, extStagedPath);
                movedToStage = true;

                var stagedOutcome = ExecuteSingleComDelete(stagedPath, isDirectory, recycle: true);
                if (stagedOutcome.Succeeded && !ItemExists(extStagedPath, isDirectory))
                    return stagedOutcome;

                // Failed or refused to recycle: atomically move item back to its original long path.
                var restored = TryMoveBack(extStagedPath, extFullPath, isDirectory);
                movedToStage = false;
                if (!restored)
                {
                    return new FileOperationDeleteOutcome(
                        Succeeded: false,
                        RecycleBinUnavailable: stagedOutcome.RecycleBinUnavailable,
                        Aborted: true,
                        HResult: stagedOutcome.HResult,
                        ErrorMessage: $"{stagedOutcome.ErrorMessage} Item was preserved at staging path: {stagedPath}");
                }
                return stagedOutcome;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                if (movedToStage && !TryMoveBack(extStagedPath, extFullPath, isDirectory))
                {
                    return new FileOperationDeleteOutcome(
                        Succeeded: false,
                        RecycleBinUnavailable: originalOutcome.RecycleBinUnavailable,
                        Aborted: true,
                        HResult: originalOutcome.HResult,
                        ErrorMessage: $"{originalOutcome.ErrorMessage} Item was preserved at staging path: {stagedPath}");
                }
                return originalOutcome;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(extStageDir) && !Directory.EnumerateFileSystemEntries(extStageDir).Any())
                        Directory.Delete(extStageDir, recursive: false);
                }
                catch { /* best effort cleanup of empty staging folder */ }
            }
        }

        private static void TryRestrictStagingAclToCurrentUser(string extStageDir)
        {
            try
            {
                var currentUser = WindowsIdentity.GetCurrent().User;
                if (currentUser is null) return;
                var dirInfo = new DirectoryInfo(extStageDir);
                var security = new DirectorySecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.AddAccessRule(new FileSystemAccessRule(
                    currentUser,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
                dirInfo.SetAccessControl(security);
            }
            catch
            {
                // Best effort on filesystems without ACL support (e.g., FAT32/exFAT).
            }
        }

        private static bool TryMoveBack(string extStagedPath, string extOriginalPath, bool isDirectory)
        {
            try
            {
                if (isDirectory)
                {
                    if (Directory.Exists(extStagedPath) && !Directory.Exists(extOriginalPath))
                    {
                        Directory.Move(extStagedPath, extOriginalPath);
                        return true;
                    }
                    return !Directory.Exists(extStagedPath);
                }
                else
                {
                    if (File.Exists(extStagedPath) && !File.Exists(extOriginalPath))
                    {
                        File.Move(extStagedPath, extOriginalPath);
                        return true;
                    }
                    return !File.Exists(extStagedPath);
                }
            }
            catch
            {
                // Preserve item in stageDir if rollback fails; never delete it.
                return false;
            }
        }

        private static FileOperationDeleteOutcome ExecuteSingleComDelete(string fullPath, bool isDirectory, bool recycle)
        {
            IFileOperation? op = null;
            IShellItem? item = null;
            uint cookie = 0;
            var advised = false;
            var sink = new DeleteProgressSink(recycle);

            try
            {
                var type = Type.GetTypeFromCLSID(FileOperationClsid, throwOnError: true)!;
                op = (IFileOperation)Activator.CreateInstance(type)!;

                // FOF_NOERRORUI prevents modal blocking dialogs; FOF_WANTNUKEWARNING + progress sink
                // detects nuke fallback without ever silently deleting permanently.
                uint flags = FofSilent | FofNoConfirmation | FofNoErrorUi;
                if (recycle)
                    flags |= FofAllowUndo | FofWantNukeWarning | FofxRecycleOnDelete;

                op.SetOperationFlags(flags);
                op.Advise(sink, out cookie);
                advised = true;

                int hrCreate = CreateShellItem(fullPath, out item);
                if (hrCreate < 0 || item is null)
                {
                    return new FileOperationDeleteOutcome(
                        Succeeded: false,
                        RecycleBinUnavailable: false,
                        Aborted: false,
                        HResult: hrCreate,
                        ErrorMessage: $"Could not create shell item (0x{hrCreate:X8}).");
                }

                op.DeleteItem(item, IntPtr.Zero);
                int hrPerform = op.PerformOperations();
                op.GetAnyOperationsAborted(out var aborted);

                int effectiveHr = sink.PostDeleteHr ?? hrPerform;

                if (recycle && (sink.WouldNuke || IsRecycleBinUnavailableHResult(effectiveHr) || IsRecycleBinUnavailableHResult(hrPerform)))
                {
                    return new FileOperationDeleteOutcome(
                        Succeeded: false,
                        RecycleBinUnavailable: true,
                        Aborted: true,
                        HResult: effectiveHr,
                        ErrorMessage: "Recycle Bin is unavailable for this item; permanent delete confirmation is required.");
                }

                if (aborted || hrPerform < 0 || (sink.PostDeleteHr.HasValue && sink.PostDeleteHr.Value < 0))
                {
                    return new FileOperationDeleteOutcome(
                        Succeeded: false,
                        RecycleBinUnavailable: false,
                        Aborted: aborted,
                        HResult: effectiveHr,
                        ErrorMessage: aborted
                            ? $"Delete operation was aborted (0x{effectiveHr:X8})."
                            : $"Delete operation failed (0x{effectiveHr:X8}).");
                }

                if (recycle && !sink.RecycledItemCreated)
                {
                    return new FileOperationDeleteOutcome(
                        Succeeded: false,
                        RecycleBinUnavailable: true,
                        Aborted: false,
                        HResult: effectiveHr,
                        ErrorMessage: "Windows Shell did not create a Recycle Bin item; permanent delete confirmation is required.");
                }

                return new FileOperationDeleteOutcome(
                    Succeeded: true,
                    RecycleBinUnavailable: false,
                    Aborted: false,
                    HResult: effectiveHr,
                    ErrorMessage: recycle ? "Moved to Recycle Bin." : "Deleted permanently.");
            }
            catch (COMException ex)
            {
                bool recycleUnavailable = recycle && (sink.WouldNuke || IsRecycleBinUnavailableHResult(ex.HResult));
                return new FileOperationDeleteOutcome(
                    Succeeded: false,
                    RecycleBinUnavailable: recycleUnavailable,
                    Aborted: recycleUnavailable,
                    HResult: ex.HResult,
                    ErrorMessage: recycleUnavailable
                        ? "Recycle Bin is unavailable for this item; permanent delete confirmation is required."
                        : ex.Message);
            }
            catch (Exception ex)
            {
                return new FileOperationDeleteOutcome(
                    Succeeded: false,
                    RecycleBinUnavailable: false,
                    Aborted: false,
                    HResult: ex.HResult,
                    ErrorMessage: ex.Message);
            }
            finally
            {
                if (advised && op is not null)
                {
                    try { op.Unadvise(cookie); } catch { }
                }
                if (item is not null)
                {
                    try { Marshal.ReleaseComObject(item); } catch { }
                }
                if (op is not null)
                {
                    try { Marshal.ReleaseComObject(op); } catch { }
                }
            }
        }

        private static int CreateShellItem(string fullPath, out IShellItem? item)
        {
            var iid = ShellItemIid;
            int hr = SHCreateItemFromParsingName(fullPath, IntPtr.Zero, ref iid, out item);
            if (hr >= 0 && item is not null)
                return hr;

            // Long paths (>260 chars): retry with extended-length prefix if direct parsing failed.
            if (fullPath.Length >= 248 && !fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                var extPath = WindowsRecycleBinProbe.ToExtendedLengthPath(fullPath);
                iid = ShellItemIid;
                int hrExt = SHCreateItemFromParsingName(extPath, IntPtr.Zero, ref iid, out item);
                if (hrExt >= 0 && item is not null)
                    return hrExt;

                // Last-resort fallback for environments without longPathAware: try parent shell item or 8.3 short path.
                if (hrExt is HResultErrorFileNotFound or HResultErrorPathNotFound || hr is HResultErrorFileNotFound or HResultErrorPathNotFound)
                {
                    var shortPath = TryGetShortPath(extPath);
                    if (!string.IsNullOrEmpty(shortPath))
                    {
                        iid = ShellItemIid;
                        int hrShort = SHCreateItemFromParsingName(shortPath, IntPtr.Zero, ref iid, out item);
                        if (hrShort >= 0 && item is not null)
                            return hrShort;
                    }
                }

                return hrExt;
            }

            return hr;
        }

        private static string? TryGetShortPath(string extendedPath)
        {
            try
            {
                int needed = GetShortPathNameW(extendedPath, null, 0);
                if (needed <= 0) return null;
                var buffer = new char[needed];
                int written = GetShortPathNameW(extendedPath, buffer, buffer.Length);
                if (written <= 0) return null;
                return WindowsRecycleBinProbe.StripExtendedLengthPrefix(new string(buffer, 0, written));
            }
            catch
            {
                return null;
            }
        }

        private static bool IsRecycleBinUnavailableHResult(int hr) =>
            hr is CopyEngineERecycleForceNuke
                or CopyEngineERecycleSizeTooBig
                or CopyEngineERecyclePathTooLong
                or CopyEngineERecycleBinNotFound
                or CopyEngineERecycleUnknownError;

        private sealed class DeleteProgressSink(bool expectRecycle) : IFileOperationProgressSink
        {
            public bool WouldNuke { get; private set; }
            public int? PostDeleteHr { get; private set; }
            public bool RecycledItemCreated { get; private set; }

            public int StartOperations() => 0;
            public int FinishOperations(int hrResult) => 0;
            public int PreRenameItem(uint dwFlags, IntPtr psiItem, string pszNewName) => 0;
            public int PostRenameItem(uint dwFlags, IntPtr psiItem, string pszNewName, int hrRename, IntPtr psiNewlyCreated) => 0;
            public int PreMoveItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, string pszNewName) => 0;
            public int PostMoveItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, string pszNewName, int hrMove, IntPtr psiNewlyCreated) => 0;
            public int PreCopyItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, string pszNewName) => 0;
            public int PostCopyItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, string pszNewName, int hrCopy, IntPtr psiNewlyCreated) => 0;

            public int PreDeleteItem(uint dwFlags, IntPtr psiItem)
            {
                // If caller requested Recycle Bin, refuse to proceed if Shell reports it will NOT recycle.
                if (expectRecycle && (dwFlags & TsfDeleteRecycleIfPossible) == 0)
                {
                    WouldNuke = true;
                    return CopyEngineEUserCancelled;
                }
                return 0;
            }

            public int PostDeleteItem(uint dwFlags, IntPtr psiItem, int hrDelete, IntPtr psiNewlyCreated)
            {
                PostDeleteHr = hrDelete;
                RecycledItemCreated = psiNewlyCreated != IntPtr.Zero;
                return 0;
            }

            public int PreNewItem(uint dwFlags, IntPtr psiDestinationFolder, string pszNewName) => 0;
            public int PostNewItem(uint dwFlags, IntPtr psiDestinationFolder, string pszNewName, string pszTemplateName, uint dwFileAttributes, int hrNew, IntPtr psiNewItem) => 0;
            public int UpdateProgress(uint iWorkTotal, uint iWorkSoFar) => 0;
            public int ResetTimer() => 0;
            public int PauseTimer() => 0;
            public int ResumeTimer() => 0;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(
            string pszPath,
            IntPtr pbc,
            ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int GetShortPathNameW(
            string lpszLongPath,
            [Out] char[]? lpszShortPath,
            int cchBuffer);

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            void GetDisplayName(uint sigdnName, out IntPtr ppszName);
            void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            void Compare(IShellItem psi, uint hint, out int piOrder);
        }

        [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOperation
        {
            void Advise([MarshalAs(UnmanagedType.Interface)] IFileOperationProgressSink pfops, out uint pdwCookie);
            void Unadvise(uint dwCookie);
            void SetOperationFlags(uint dwOperationFlags);
            void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
            void SetProgressDialog(IntPtr popd);
            void SetProperties(IntPtr pproparray);
            void SetOwnerWindow(IntPtr hwndOwner);
            void ApplyPropertiesToItem(IShellItem psiItem);
            void ApplyPropertiesToItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems);
            void RenameItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IntPtr pfopsItem);
            void RenameItems([MarshalAs(UnmanagedType.IUnknown)] object pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
            void MoveItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IntPtr pfopsItem);
            void MoveItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems, IShellItem psiDestinationFolder);
            void CopyItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszCopyName, IntPtr pfopsItem);
            void CopyItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems, IShellItem psiDestinationFolder);
            void DeleteItem(IShellItem psiItem, IntPtr pfopsItem);
            void DeleteItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems);
            void NewItem(IShellItem psiDestinationFolder, uint dwFileAttributes, [MarshalAs(UnmanagedType.LPWStr)] string pszName, [MarshalAs(UnmanagedType.LPWStr)] string pszTemplateName, IntPtr pfopsItem);
            [PreserveSig]
            int PerformOperations();
            void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
        }

        [ComImport, Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOperationProgressSink
        {
            [PreserveSig] int StartOperations();
            [PreserveSig] int FinishOperations([In] int hrResult);
            [PreserveSig] int PreRenameItem([In] uint dwFlags, [In] IntPtr psiItem, [In, MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
            [PreserveSig] int PostRenameItem([In] uint dwFlags, [In] IntPtr psiItem, [In, MarshalAs(UnmanagedType.LPWStr)] string pszNewName, [In] int hrRename, [In] IntPtr psiNewlyCreated);
            [PreserveSig] int PreMoveItem([In] uint dwFlags, [In] IntPtr psiItem, [In] IntPtr psiDestinationFolder, [In, MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
            [PreserveSig] int PostMoveItem([In] uint dwFlags, [In] IntPtr psiItem, [In] IntPtr psiDestinationFolder, [In, MarshalAs(UnmanagedType.LPWStr)] string pszNewName, [In] int hrMove, [In] IntPtr psiNewlyCreated);
            [PreserveSig] int PreCopyItem([In] uint dwFlags, [In] IntPtr psiItem, [In] IntPtr psiDestinationFolder, [In, MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
            [PreserveSig] int PostCopyItem([In] uint dwFlags, [In] IntPtr psiItem, [In] IntPtr psiDestinationFolder, [In, MarshalAs(UnmanagedType.LPWStr)] string pszNewName, [In] int hrCopy, [In] IntPtr psiNewlyCreated);
            [PreserveSig] int PreDeleteItem([In] uint dwFlags, [In] IntPtr psiItem);
            [PreserveSig] int PostDeleteItem([In] uint dwFlags, [In] IntPtr psiItem, [In] int hrDelete, [In] IntPtr psiNewlyCreated);
            [PreserveSig] int PreNewItem([In] uint dwFlags, [In] IntPtr psiDestinationFolder, [In, MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
            [PreserveSig] int PostNewItem([In] uint dwFlags, [In] IntPtr psiDestinationFolder, [In, MarshalAs(UnmanagedType.LPWStr)] string pszNewName, [In, MarshalAs(UnmanagedType.LPWStr)] string pszTemplateName, [In] uint dwFileAttributes, [In] int hrNew, [In] IntPtr psiNewItem);
            [PreserveSig] int UpdateProgress([In] uint iWorkTotal, [In] uint iWorkSoFar);
            [PreserveSig] int ResetTimer();
            [PreserveSig] int PauseTimer();
            [PreserveSig] int ResumeTimer();
        }
    }
}
