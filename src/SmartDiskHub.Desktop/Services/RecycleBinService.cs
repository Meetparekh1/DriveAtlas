using System.IO;
using System.Runtime.InteropServices;

namespace SmartDiskHub.Desktop.Services;

public enum RecycleBinRestoreStatus
{
    Restored,
    NotInBin,
    TargetExists,
    Ambiguous,
    Error
}

public sealed record RecycleBinCandidate(string Name, string OriginalFolder, DateTimeOffset DateDeletedUtc, string BinItemPath);

public sealed record RecycleBinRestoreResult(
    RecycleBinRestoreStatus Status,
    string Message,
    IReadOnlyList<RecycleBinCandidate>? AmbiguousCandidates = null,
    string? RestoredPath = null);

/// <summary>
/// Sends files to the Windows Recycle Bin via COM IFileOperation (long-path safe)
/// and restores them via the Recycle Bin shell namespace using
/// System.Recycle.DeletedFrom, System.FileName, and System.Recycle.DateDeleted (+-5s UTC).
/// </summary>
public static class RecycleBinService
{
    private const int SsfBitBucket = 10;
    private const uint FofSilent = 0x0004;
    private const uint FofNoConfirmation = 0x0010;
    private const uint FofAllowUndo = 0x0040;
    private const uint FofxRecycleOnDelete = 0x00080000;

    /// <summary>
    /// Detects whether the volume hosting <paramref name="fullPath"/> has an active Recycle Bin.
    /// Network shares and removable drives without a Recycle Bin return false.
    /// </summary>
    public static bool SupportsRecycleBin(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal)) return false;

        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(root)) return false;
        try
        {
            var drive = new DriveInfo(root);
            if (drive.DriveType is DriveType.Network or DriveType.CDRom or DriveType.Ram or DriveType.Unknown or DriveType.NoRootDirectory)
                return false;
        }
        catch
        {
            return false;
        }

        var info = new ShQueryRbInfo { cbSize = Marshal.SizeOf<ShQueryRbInfo>() };
        int hr = SHQueryRecycleBinW(root, ref info);
        return hr >= 0;
    }

    public static Task<(bool Ok, string Message)> MoveToRecycleBinAsync(string fullPath) =>
        RunFileOperationAsync(fullPath, recycle: true);

    public static Task<(bool Ok, string Message)> DeletePermanentlyAsync(string fullPath) =>
        RunFileOperationAsync(fullPath, recycle: false);

    private static Task<(bool Ok, string Message)> RunFileOperationAsync(string fullPath, bool recycle)
    {
        var tcs = new TaskCompletionSource<(bool Ok, string Message)>();
        var thread = new Thread(() =>
        {
            try
            {
                var clsid = new Guid("3AD05575-8857-4850-9277-11B85BDB8E09");
                var type = Type.GetTypeFromCLSID(clsid, throwOnError: true)!;
                var op = (IFileOperation)Activator.CreateInstance(type)!;
                try
                {
                    uint flags = FofNoConfirmation | FofSilent | (recycle ? FofAllowUndo | FofxRecycleOnDelete : 0);
                    op.SetOperationFlags(flags);

                    var shellItemIid = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
                    int hr = SHCreateItemFromParsingName(fullPath, IntPtr.Zero, ref shellItemIid, out var item);
                    if (hr < 0 || item is null)
                    {
                        tcs.SetResult((false, $"Could not locate shell item (0x{hr:X8})."));
                        return;
                    }

                    try
                    {
                        op.DeleteItem(item, IntPtr.Zero);
                        op.PerformOperations();
                        op.GetAnyOperationsAborted(out var aborted);
                        tcs.SetResult(aborted
                            ? (false, "Delete operation was aborted.")
                            : (true, recycle ? "Moved to Recycle Bin." : "Deleted permanently."));
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(item);
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(op);
                }
            }
            catch (Exception ex)
            {
                tcs.SetResult((false, ex.Message));
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    public static Task<HashSet<string>> GetRecycleBinOriginalPathsAsync() => RunStaAsync(() =>
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType is null) return paths;
            dynamic shell = Activator.CreateInstance(shellType)!;
            try
            {
                dynamic bin = shell.NameSpace(SsfBitBucket);
                if (bin is null) return paths;
                foreach (dynamic item in bin.Items())
                {
                    try
                    {
                        var props = ReadItemProperties((object)bin, (object)item);
                        if (!string.IsNullOrWhiteSpace(props.OrigFolder) && !string.IsNullOrWhiteSpace(props.Name))
                            paths.Add(Path.Combine(props.OrigFolder, props.Name));
                    }
                    catch { }
                }
            }
            finally
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }
        catch { }
        return paths;
    });

    public static Task<RecycleBinRestoreResult> RestoreAsync(
        string originalFullPath,
        DateTimeOffset? sentUtc = null,
        bool restoreAlongsideIfExists = false,
        int? chosenMatchIndex = null) => RunStaAsync(() =>
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType is null)
                return new RecycleBinRestoreResult(RecycleBinRestoreStatus.Error, "Shell automation is unavailable.");

            dynamic shell = Activator.CreateInstance(shellType)!;
            try
            {
                dynamic bin = shell.NameSpace(SsfBitBucket);
                if (bin is null)
                    return new RecycleBinRestoreResult(RecycleBinRestoreStatus.Error, "Could not open Recycle Bin.");

                var targetDir = (Path.GetDirectoryName(originalFullPath) ?? "").TrimEnd('\\');
                var targetName = Path.GetFileName(originalFullPath);
                var matches = new List<(dynamic Item, RecycleBinCandidate Candidate, double DeltaSeconds)>();

                foreach (dynamic item in bin.Items())
                {
                    var props = ReadItemProperties((object)bin, (object)item);
                    var name = props.Name;
                    var origFolder = props.OrigFolder;
                    var dateDeletedUtc = props.DateDeletedUtc;
                    var itemPath = props.ItemPath;
                    if (!string.Equals(origFolder.TrimEnd('\\'), targetDir, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!string.Equals(name, targetName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    double delta = 0;
                    if (sentUtc.HasValue)
                    {
                        if (!dateDeletedUtc.HasValue) continue;
                        delta = Math.Abs((dateDeletedUtc.Value - sentUtc.Value).TotalSeconds);
                        if (delta > 5.0) continue;
                    }

                    matches.Add((item, new RecycleBinCandidate(name, origFolder, dateDeletedUtc ?? DateTimeOffset.MinValue, itemPath), delta));
                }

                if (matches.Count == 0)
                    return new RecycleBinRestoreResult(
                        RecycleBinRestoreStatus.NotInBin,
                        "This file is no longer in the Recycle Bin (it was emptied or deleted there).");

                matches.Sort((a, b) => a.DeltaSeconds.CompareTo(b.DeltaSeconds));

                int selectedIdx = 0;
                if (matches.Count > 1)
                {
                    if (chosenMatchIndex is >= 0 && chosenMatchIndex < matches.Count)
                    {
                        selectedIdx = chosenMatchIndex.Value;
                    }
                    else if (Math.Abs(matches[0].DeltaSeconds - matches[1].DeltaSeconds) < 0.1)
                    {
                        return new RecycleBinRestoreResult(
                            RecycleBinRestoreStatus.Ambiguous,
                            "Multiple matching items were found in the Recycle Bin with the same timestamp.",
                            matches.Select(m => m.Candidate).ToList());
                    }
                }

                var chosen = matches[selectedIdx];

                if (File.Exists(originalFullPath))
                {
                    if (!restoreAlongsideIfExists)
                    {
                        return new RecycleBinRestoreResult(
                            RecycleBinRestoreStatus.TargetExists,
                            $"A file already exists at {originalFullPath}.");
                    }

                    var dir = Path.GetDirectoryName(originalFullPath) ?? "";
                    var stem = Path.GetFileNameWithoutExtension(originalFullPath);
                    var ext = Path.GetExtension(originalFullPath);
                    var altPath = Path.Combine(dir, $"{stem} (restored){ext}");
                    int n = 2;
                    while (File.Exists(altPath))
                    {
                        altPath = Path.Combine(dir, $"{stem} (restored {n++}){ext}");
                    }

                    if (!string.IsNullOrWhiteSpace(chosen.Candidate.BinItemPath) && File.Exists(chosen.Candidate.BinItemPath))
                    {
                        File.Copy(chosen.Candidate.BinItemPath, altPath, overwrite: false);
                        return new RecycleBinRestoreResult(
                            RecycleBinRestoreStatus.Restored,
                            $"Restored alongside as {Path.GetFileName(altPath)}.",
                            RestoredPath: altPath);
                    }
                    return new RecycleBinRestoreResult(
                        RecycleBinRestoreStatus.Error,
                        "Could not access Recycle Bin item data to restore alongside.");
                }

                // Invoke "undelete" verb (locale-independent) or fallback to "Restore" display verb
                bool invoked = false;
                try
                {
                    chosen.Item.InvokeVerb("undelete");
                    invoked = true;
                }
                catch
                {
                    dynamic verbs = chosen.Item.Verbs();
                    foreach (dynamic verb in verbs)
                    {
                        string vName = (verb.Name as string ?? "").Replace("&", "");
                        if (vName.Contains("Restore", StringComparison.OrdinalIgnoreCase))
                        {
                            verb.DoIt();
                            invoked = true;
                            break;
                        }
                    }
                }

                if (!invoked)
                    return new RecycleBinRestoreResult(RecycleBinRestoreStatus.Error, "Restore verb was unavailable for this Recycle Bin item.");

                // Wait briefly for Shell undelete to materialize the file
                for (int i = 0; i < 20 && !File.Exists(originalFullPath); i++)
                    Thread.Sleep(50);

                return File.Exists(originalFullPath)
                    ? new RecycleBinRestoreResult(RecycleBinRestoreStatus.Restored, $"Restored {targetName}.", RestoredPath: originalFullPath)
                    : new RecycleBinRestoreResult(RecycleBinRestoreStatus.Restored, $"Requested restore for {targetName}.", RestoredPath: originalFullPath);
            }
            finally
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }
        catch (Exception ex)
        {
            return new RecycleBinRestoreResult(RecycleBinRestoreStatus.Error, ex.Message);
        }
    });

    private static (string Name, string OrigFolder, DateTimeOffset? DateDeletedUtc, string ItemPath) ReadItemProperties(object binObj, object itemObj)
    {
        dynamic bin = binObj;
        dynamic item = itemObj;
        string name = "";
        string origFolder = "";
        string itemPath = "";
        DateTimeOffset? dateDeletedUtc = null;

        try { itemPath = item.Path as string ?? ""; } catch { }

        try
        {
            var extName = item.ExtendedProperty("System.FileName") as string;
            if (!string.IsNullOrWhiteSpace(extName)) name = extName;
        }
        catch { }
        if (string.IsNullOrWhiteSpace(name))
        {
            try { name = bin.GetDetailsOf(item, 0) as string ?? ""; } catch { }
        }

        try
        {
            var extDir = item.ExtendedProperty("System.Recycle.DeletedFrom") as string;
            if (!string.IsNullOrWhiteSpace(extDir)) origFolder = extDir;
        }
        catch { }
        if (string.IsNullOrWhiteSpace(origFolder))
        {
            try { origFolder = bin.GetDetailsOf(item, 1) as string ?? ""; } catch { }
        }

        try
        {
            var extDate = item.ExtendedProperty("System.Recycle.DateDeleted");
            if (extDate is DateTime dt)
            {
                // Shell property System.Recycle.DateDeleted (FILETIME) is returned as VT_DATE in UTC (Kind == Unspecified).
                var utc = dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : DateTime.SpecifyKind(dt, DateTimeKind.Utc);
                dateDeletedUtc = new DateTimeOffset(utc, TimeSpan.Zero);
            }
        }
        catch { }

        if (!dateDeletedUtc.HasValue)
        {
            try
            {
                var dateText = (bin.GetDetailsOf(item, 2) as string ?? "").Replace("\u200E", "").Replace("\u200F", "").Trim();
                if (DateTime.TryParse(dateText, out var parsed))
                {
                    var utc = DateTime.SpecifyKind(parsed, DateTimeKind.Local).ToUniversalTime();
                    dateDeletedUtc = new DateTimeOffset(utc, TimeSpan.Zero);
                }
            }
            catch { }
        }

        return (name, origFolder, dateDeletedUtc, itemPath);
    }

    private static Task<T> RunStaAsync<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>();
        var thread = new Thread(() =>
        {
            try { tcs.SetResult(func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShQueryRbInfo
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string pszRootPath, ref ShQueryRbInfo pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv);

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
        void Advise(IntPtr pfops, out uint pdwCookie);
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
        void PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
    }
}
