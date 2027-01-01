using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Application;
using SmartDiskHub.Desktop.Stores;
using SmartDiskHub.Domain;
using SmartDiskHub.Domain.Safety;
using SmartDiskHub.Infrastructure;

namespace SmartDiskHub.Desktop.Services;

/// <summary>
/// Focused singleton coordinator for Duplicate Finder scans, group verification, and safe Recycle Bin cleanup.
/// Stores compact DuplicateGroupViewModel headers in RAM; file rows are materialized lazily when a group is selected.
/// </summary>
public sealed partial class DuplicateScanCoordinator : ObservableObject
{
    private readonly DriveCatalogueService _catalogue;
    private readonly IMessenger _messenger;
    private readonly AppLogService? _log;
    private readonly OperationProgressService? _progress;
    private readonly ISafeDeleteService? _safeDelete;
    private readonly FeatureFlags _featureFlags;
    private readonly SettingsStore? _settingsStore;
    private IReadOnlyDictionary<(string DriveId, string VolumeKey), string>? _displayMounts;
    private CancellationTokenSource? _cancellation;
    private bool _pausing;
    private bool _paused;

    public const int PublishBatchSize = 500;
    public const int PublishBatchIntervalMs = 250;

    [ObservableProperty] private bool _duplicateBusy;
    [ObservableProperty] private bool _duplicateHasScanned;
    [ObservableProperty] private string _duplicateStatus = "Choose drives to check for duplicate files.";
    [ObservableProperty] private string _duplicateProgress = "";
    [ObservableProperty] private string _duplicateCurrentPath = "";
    [ObservableProperty] private bool _duplicateCrossDriveOnly;
    [ObservableProperty] private bool _skipSystemAndHidden = true;
    [ObservableProperty] private bool _autoKeepNewest = true;
    [ObservableProperty] private DuplicateSizeOption _duplicateMinimumSize = new("Non-empty files", 1);
    [ObservableProperty] private DuplicateMode _selectedDuplicateMode = DuplicateMode.Balanced;
    [ObservableProperty] private DuplicateGroupViewModel? _selectedDuplicateGroup;

    public ObservableCollection<DuplicateDriveOption> DuplicateDrives { get; } = [];
    public RangeObservableCollection<DuplicateGroupViewModel> Groups { get; } = [];

    public IReadOnlyList<DuplicateModeOption> DuplicateModes { get; } =
    [
        new(DuplicateMode.Instant, "Instant"),
        new(DuplicateMode.Quick, "Quick"),
        new(DuplicateMode.Balanced, "Balanced"),
        new(DuplicateMode.Exact, "Exact")
    ];

    public IReadOnlyList<DuplicateSizeOption> DuplicateSizeOptions { get; } =
    [
        new("Non-empty files", 1),
        new("At least 1 MB", 1_000_000),
        new("At least 10 MB", 10_000_000),
        new("Include empty files", 0)
    ];

    public string DuplicateModeDescription => SelectedDuplicateMode switch
    {
        DuplicateMode.Instant => "Saved fingerprints + catalogue only, no disk reads. Results may be outdated.",
        DuplicateMode.Quick => "Size groups, then first 4 KB + last 4 KB. Groups labelled Possible duplicates.",
        DuplicateMode.Balanced => "Quick, then 16 x 64 KB samples (up to 1 MB). Default. Groups labelled Possible duplicates.",
        _ => "Full SHA-256 of remaining candidates. Groups labelled Duplicates and safe to delete."
    };

    public bool HasDuplicateSelection => SelectedDuplicateGroup is not null;
    public long TotalWastedBytes => Groups.Sum(g => g.ReclaimableBytes);
    public int TotalDuplicateFileCount => Groups.Sum(g => Math.Max(0, g.FileCount - 1));
    public string DuplicateStartLabel => _paused ? "Resume scan" : "Find duplicates";

    public IAsyncRelayCommand FindDuplicatesCommand { get; }
    public IAsyncRelayCommand VerifySelectedGroupCommand { get; }
    public IRelayCommand CancelDuplicateCommand { get; }

    public DuplicateScanCoordinator(
        DriveCatalogueService catalogue,
        IMessenger messenger,
        AppLogService? log = null,
        OperationProgressService? progress = null,
        ISafeDeleteService? safeDelete = null,
        FeatureFlags? featureFlags = null,
        SettingsStore? settingsStore = null)
    {
        _catalogue = catalogue;
        _messenger = messenger;
        _log = log;
        _progress = progress;
        _safeDelete = safeDelete;
        _featureFlags = featureFlags ?? FeatureFlags.Default;
        _settingsStore = settingsStore;

        FindDuplicatesCommand = new AsyncRelayCommand(() => RunScanAsync(false), () => _catalogue.IsInitialized && !DuplicateBusy);
        VerifySelectedGroupCommand = new AsyncRelayCommand(() => RunScanAsync(true), () => _catalogue.IsInitialized && !DuplicateBusy);
        CancelDuplicateCommand = new RelayCommand(PauseScan, () => DuplicateBusy && !_pausing);

        _messenger.Register<DuplicateScanCoordinator, DrivesUpdatedMessage>(this, (r, _) => r.RefreshDuplicateDrives());
        Groups.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(TotalWastedBytes));
            OnPropertyChanged(nameof(TotalDuplicateFileCount));
        };
    }

    partial void OnSelectedDuplicateModeChanged(DuplicateMode value)
    {
        OnPropertyChanged(nameof(DuplicateModeDescription));
        RefreshDuplicateDrives();
    }

    partial void OnSelectedDuplicateGroupChanged(DuplicateGroupViewModel? oldValue, DuplicateGroupViewModel? newValue)
    {
        oldValue?.ReleaseFiles();
        newValue?.EnsureFilesLoaded();
        if (AutoKeepNewest && newValue is not null && newValue.Files.All(f => !f.Selected))
            SelectKeepRule(KeepRule.Newest);
        OnPropertyChanged(nameof(HasDuplicateSelection));
    }

    public void RefreshDuplicateDrives()
    {
        var indexed = _catalogue.IndexedVolumes.Select(v => (v.DriveId, v.VolumeKey)).ToHashSet();
        var previous = DuplicateDrives.ToDictionary(d => d.Id, d => d.Selected);
        DuplicateDrives.Clear();
        foreach (var row in _catalogue.AllDrives
                     .Where(r => (r.Online || SelectedDuplicateMode == DuplicateMode.Instant) && r.Saved is not null)
                     .OrderBy(r => r.Saved!.Name))
        {
            var drive = row.Saved!;
            var mounts = row.Disk.Volumes
                .Where(v => v.VolumeGuid.Length > 0 && v.FileSystemSerial.Length > 0 &&
                            indexed.Contains((drive.Id, CatalogueVolumeIdentity.From(v))))
                .Select(v => v.MountPoint).ToArray();
            if (mounts.Length > 0)
            {
                DuplicateDrives.Add(new(drive.Id,
                    $"{drive.Name} · {string.Join(", ", mounts)}{(row.Online ? "" : " · cached")}",
                    previous.GetValueOrDefault(drive.Id, true)));
            }
        }
    }

    public void ClearResults()
    {
        SelectedDuplicateGroup = null;
        Groups.Clear();
        DuplicateStatus = "Find candidates in the catalogue.";
        DuplicateProgress = "";
        _messenger.Send(new DuplicatesUpdatedMessage());
    }

    public void SelectDuplicateOlderCopies() => SelectKeepRule(KeepRule.Newest);

    public enum KeepRule { Newest, Oldest, ShortestPath }

    public void SelectKeepRule(KeepRule rule, string? preferredDriveMount = null)
    {
        if (SelectedDuplicateGroup is not { } group) return;
        group.EnsureFilesLoaded();
        if (group.Files.Count <= 1) return;

        long ModifiedOf(DuplicateFileRow f) => File.Exists(f.Location) ? File.GetLastWriteTimeUtc(f.Location).Ticks : f.ModifiedTicks;
        DuplicateFileRow keep;
        if (!string.IsNullOrWhiteSpace(preferredDriveMount))
        {
            keep = group.Files.FirstOrDefault(f => f.Location.StartsWith(preferredDriveMount, StringComparison.OrdinalIgnoreCase))
                ?? group.Files.OrderByDescending(ModifiedOf).First();
        }
        else
        {
            keep = rule switch
            {
                KeepRule.Oldest => group.Files.OrderBy(ModifiedOf).First(),
                KeepRule.ShortestPath => group.Files.OrderBy(f => f.Location.Length).ThenByDescending(ModifiedOf).First(),
                _ => group.Files.OrderByDescending(ModifiedOf).First()
            };
        }
        foreach (var file in group.Files) file.Selected = !ReferenceEquals(file, keep);
    }

    public async Task<(int Deleted, int Failed, string? Error)> DeleteSelectedDuplicatesAsync(bool permanent, LocalStateStore? stateStore = null)
    {
        var result = await DeleteSelectedDuplicatesSafeAsync(permanent, stateStore);
        var error = result.FailedItems.FirstOrDefault()?.Error ?? result.BlockedItems.FirstOrDefault()?.Message;
        return (result.SucceededPaths.Count, result.FailedItems.Count + result.BlockedItems.Count, error);
    }

    public async Task<SafeDeleteResult> DeleteSelectedDuplicatesSafeAsync(bool permanent, LocalStateStore? stateStore = null)
    {
        if (SelectedDuplicateGroup is not { } group)
            return new SafeDeleteResult([], [new DeleteFailedItem(string.Empty, "No duplicate group is selected.")], [], false, 0);
        group.EnsureFilesLoaded();
        var targets = group.Files.Where(f => f.Selected).ToArray();
        if (targets.Length == 0)
            return new SafeDeleteResult([], [new DeleteFailedItem(string.Empty, "Select at least one duplicate file to delete.")], [], false, 0);
        if (targets.Length >= group.Files.Count)
            return new SafeDeleteResult([], [new DeleteFailedItem(string.Empty, "Keep at least one copy unchecked so you don't delete every copy.")], [], false, 0);

        // Non-negotiable delete safety: group MUST be verified by full SHA-256.
        if (!group.Verified || string.IsNullOrWhiteSpace(group.Hash))
            return new SafeDeleteResult([], targets.Select(t => new DeleteFailedItem(t.Location, "Group must be verified with full SHA-256 before deleting. Click Verify group first.")).ToList(), [], false, 0);

        var kept = group.Files.First(f => !f.Selected);
        if (!File.Exists(kept.Location))
            return new SafeDeleteResult([], targets.Select(t => new DeleteFailedItem(t.Location, $"Kept copy no longer exists: {kept.Location}")).ToList(), [], false, 0);
        try
        {
            var keptInfo = new FileInfo(kept.Location);
            if (keptInfo.Length != group.Size)
                return new SafeDeleteResult([], targets.Select(t => new DeleteFailedItem(t.Location, "Kept copy size changed since verification. Aborting group delete.")).ToList(), [], false, 0);
            var keptSha = await DuplicateDetectionService.ComputeFullSha256Async(kept.Location);
            if (!string.Equals(keptSha, group.Hash, StringComparison.OrdinalIgnoreCase))
                return new SafeDeleteResult([], targets.Select(t => new DeleteFailedItem(t.Location, "Kept copy contents changed since verification. Aborting group delete.")).ToList(), [], false, 0);
        }
        catch (Exception ex)
        {
            return new SafeDeleteResult([], targets.Select(t => new DeleteFailedItem(t.Location, $"Could not re-verify kept copy: {ex.Message}")).ToList(), [], false, 0);
        }

        // Map expected LastWriteTimeUtc.Ticks from verified SourceFiles using display mounts matching DuplicateFileRow.Location
        var expectedTicksByPath = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var sf in group.SourceFiles)
        {
            var mount = _displayMounts is not null && _displayMounts.TryGetValue((sf.DriveId, sf.VolumeKey), out var displayMount)
                ? displayMount
                : sf.MountPoint;
            var p = Path.Combine(mount, sf.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (sf.LastWriteUtcTicks > 0) expectedTicksByPath[p] = sf.LastWriteUtcTicks;
        }

        var succeeded = new List<string>();
        var failed = new List<DeleteFailedItem>();
        var blocked = new List<DeleteBlockedItem>();
        var requiresPerm = false;
        long reclaimed = 0;

        if (_featureFlags.SafeDeleteService)
        {
            if (_safeDelete is null)
                throw new InvalidOperationException("FeatureFlags.SafeDeleteService is enabled, but no ISafeDeleteService was provided.");

            var verifiedTargets = new List<(DuplicateFileRow Row, long? IntentId)>();
            foreach (var item in targets)
            {
                try
                {
                    var info = new FileInfo(item.Location);
                    if (!info.Exists)
                    {
                        failed.Add(new DeleteFailedItem(item.Location, "File not found: " + item.Location));
                        continue;
                    }
                    if (info.Length != group.Size ||
                        (expectedTicksByPath.TryGetValue(item.Location, out var expTicks) && info.LastWriteTimeUtc.Ticks != expTicks))
                    {
                        failed.Add(new DeleteFailedItem(item.Location, $"File changed since verification ({item.Name}). Skipped remaining files in this group."));
                        break;
                    }

                    long? intentId = null;
                    if (stateStore is not null)
                    {
                        intentId = await stateStore.BeginDeleteIntentAsync(item.Location, group.Size, info.LastWriteTimeUtc.Ticks, "Duplicates");
                        await stateStore.MarkDeleteSentAsync(intentId.Value);
                    }
                    verifiedTargets.Add((item, intentId));
                }
                catch (Exception error)
                {
                    failed.Add(new DeleteFailedItem(item.Location, error.Message, error.HResult));
                }
            }

            if (verifiedTargets.Count > 0)
            {
                var safeRes = await _safeDelete.DeleteAsync(
                    verifiedTargets.Select(v => v.Row.Location),
                    DeletionScope.UserConfirmedDuplicates,
                    new SafeDeleteOptions
                    {
                        ConfirmPermanentDelete = permanent,
                        PreferPermanentDelete = permanent,
                        SafetyContext = new SafetyCheckContext { UserConfirmedItem = true }
                    },
                    CancellationToken.None);

                var succeededSet = safeRes.SucceededPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (stateStore is not null)
                {
                    foreach (var (row, intentId) in verifiedTargets)
                    {
                        if (!intentId.HasValue) continue;
                        if (succeededSet.Contains(row.Location))
                            await stateStore.MarkDeleteDoneAsync(intentId.Value);
                        else
                            await stateStore.AbortDeleteIntentAsync(intentId.Value);
                    }
                }

                succeeded.AddRange(safeRes.SucceededPaths);
                failed.AddRange(safeRes.FailedItems);
                blocked.AddRange(safeRes.BlockedItems);
                requiresPerm = safeRes.RequiresPermanentConfirmation;
                reclaimed = safeRes.ReclaimedBytes;
            }
        }
        else
        {
            foreach (var item in targets)
            {
                long? intentId = null;
                try
                {
                    var info = new FileInfo(item.Location);
                    if (!info.Exists)
                    {
                        failed.Add(new DeleteFailedItem(item.Location, "File not found: " + item.Location));
                        continue;
                    }
                    if (info.Length != group.Size ||
                        (expectedTicksByPath.TryGetValue(item.Location, out var expTicks) && info.LastWriteTimeUtc.Ticks != expTicks))
                    {
                        failed.Add(new DeleteFailedItem(item.Location, $"File changed since verification ({item.Name}). Skipped remaining files in this group."));
                        break;
                    }

                    if (stateStore is not null)
                    {
                        intentId = await stateStore.BeginDeleteIntentAsync(item.Location, group.Size, info.LastWriteTimeUtc.Ticks, "Duplicates");
                        await stateStore.MarkDeleteSentAsync(intentId.Value);
                    }

#pragma warning disable CS0618
                    var (ok, msg) = await DeleteDuplicateItemLegacyAsync(item.Location, permanent);
#pragma warning restore CS0618

                    if (ok)
                    {
                        if (stateStore is not null && intentId.HasValue)
                            await stateStore.MarkDeleteDoneAsync(intentId.Value);
                        succeeded.Add(item.Location);
                        reclaimed += group.Size;
                    }
                    else
                    {
                        if (stateStore is not null && intentId.HasValue)
                            await stateStore.AbortDeleteIntentAsync(intentId.Value);
                        failed.Add(new DeleteFailedItem(item.Location, msg));
                    }
                }
                catch (Exception error)
                {
                    if (stateStore is not null && intentId.HasValue)
                        await stateStore.AbortDeleteIntentAsync(intentId.Value);
                    failed.Add(new DeleteFailedItem(item.Location, error.Message, error.HResult));
                }
            }
        }

        // Only remove and report SucceededPaths as deleted.
        var removed = succeeded.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (removed.Count > 0) group.RemoveDeleted(removed);

        if (group.FileCount < 2)
        {
            var idx = Groups.IndexOf(group);
            Groups.Remove(group);
            SelectedDuplicateGroup = Groups.Count == 0 ? null : Groups[Math.Min(idx, Groups.Count - 1)];
        }

        if (succeeded.Count > 0)
            DuplicateStatus = $"{succeeded.Count:N0} duplicate file{(succeeded.Count == 1 ? "" : "s")} {(permanent ? "permanently deleted" : "moved to Recycle Bin")} ({DriveRowViewModel.Format(reclaimed)} reclaimed).";

        _messenger.Send(new DuplicatesUpdatedMessage());
        return new SafeDeleteResult(succeeded, failed, blocked, requiresPerm, reclaimed);
    }

    [Obsolete("Remove after Phase 9 sign-off")]
    private static Task<(bool Ok, string Message)> DeleteDuplicateItemLegacyAsync(string fullPath, bool permanent) =>
        permanent
            ? RecycleBinService.DeletePermanentlyAsync(fullPath)
            : RecycleBinService.MoveToRecycleBinAsync(fullPath);

    private void PauseScan()
    {
        _pausing = true;
        DuplicateStatus = "Pausing duplicate detection…";
        CancelDuplicateCommand.NotifyCanExecuteChanged();
        _cancellation?.Cancel();
    }

    private static int ReaderCount(DiskSnapshot disk, string perfMode = "Balanced")
    {
        var mount = disk.Volumes.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v.MountPoint))?.MountPoint;
        if (string.IsNullOrWhiteSpace(mount)) return 1;
        return WindowsStorageTopology.GetRecommendedReaderCount(mount, perfMode);
    }

    private async Task RunScanAsync(bool verify)
    {
        if (!_catalogue.IsInitialized || _catalogue.Busy || DuplicateBusy) return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_catalogue.LifetimeToken);
        _cancellation = cancellation;
        var token = cancellation.Token;
        var elapsed = Stopwatch.StartNew();
        var stageElapsed = Stopwatch.StartNew();
        double smoothedRate = 0, lastSeconds = 0;
        long lastCount = 0;
        var current = new DuplicateScanProgress(DuplicateScanStage.Grouping, 0, 0, string.Empty);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };

        _catalogue.Busy = true;
        DuplicateBusy = true;
        FindDuplicatesCommand.NotifyCanExecuteChanged();
        VerifySelectedGroupCommand.NotifyCanExecuteChanged();
        CancelDuplicateCommand.NotifyCanExecuteChanged();

        var target = verify ? SelectedDuplicateGroup : null;
        var mode = verify ? DuplicateMode.Full : SelectedDuplicateMode;
        if (!verify) { SelectedDuplicateGroup = null; Groups.Clear(); }
        DuplicateCurrentPath = "";
        DuplicateStatus = "Grouping indexed files by size…";

        void UpdateTime()
        {
            var timing = $"Elapsed {DriveCatalogueService.FormatDuration(elapsed.Elapsed)}";
            if (current.Total > 0) timing += $" · {current.Completed:N0} / {current.Total:N0} files";
            var seconds = stageElapsed.Elapsed.TotalSeconds;
            if (seconds - lastSeconds >= 1 && current.Completed > lastCount)
            {
                var rate = (current.Completed - lastCount) / (seconds - lastSeconds);
                smoothedRate = smoothedRate == 0 ? rate : 0.75 * smoothedRate + 0.25 * rate;
                lastCount = current.Completed;
                lastSeconds = seconds;
            }
            if (current.Completed >= 100 && seconds >= 5 && smoothedRate > 0 && current.Completed < current.Total)
            {
                var estimate = (current.Total - current.Completed) / smoothedRate;
                timing += $" · About {DriveCatalogueService.FormatDuration(TimeSpan.FromSeconds(Math.Min(estimate, TimeSpan.FromDays(7).TotalSeconds)))} remaining";
            }
            if (current.Skipped > 0) timing += $" · {current.Skipped:N0} skipped";
            DuplicateProgress = timing;
            double? pct = current.Total > 0 ? Math.Clamp(current.Completed * 100.0 / current.Total, 0, 100) : null;
            string? eta = current.Completed >= 100 && stageElapsed.Elapsed.TotalSeconds >= 5 && smoothedRate > 0 && current.Completed < current.Total
                ? $"~{DriveCatalogueService.FormatDuration(TimeSpan.FromSeconds(Math.Min((current.Total - current.Completed) / smoothedRate, TimeSpan.FromDays(7).TotalSeconds)))}"
                : null;
            _progress?.Report(new OperationProgress(
                "duplicates",
                Stores.AppPage.Duplicates,
                DuplicateStatus,
                pct,
                DuplicateCurrentPath,
                current.Total > 0 ? $"{current.Completed:N0} / {current.Total:N0}" : null,
                eta,
                CancelAction: PauseScan));
        }
        timer.Tick += (_, _) => UpdateTime();
        UpdateTime();
        timer.Start();

        var failed = false;
        try
        {
            var selected = DuplicateDrives.Where(d => d.Selected).Select(d => d.Id).ToHashSet();
            if (selected.Count == 0 || (DuplicateCrossDriveOnly && selected.Count < 2))
            {
                var msg = DuplicateDrives.Count == 0
                    ? "No connected indexed drives are available. Index at least one drive first."
                    : DuplicateCrossDriveOnly
                        ? "Select at least two drives for a cross-drive comparison."
                        : "Select a drive to check.";
                DuplicateStatus = msg;
                DuplicateProgress = "";
                if (DuplicateDrives.Count == 0)
                    _messenger.Send(new ToastMessage("Indexing required", msg, "warn"));
                return;
            }

            var disks = _catalogue.AllDrives
                .Where(row => row.Online && row.Saved is not null && selected.Contains(row.Saved.Id) &&
                    (target is null || target.SourceFiles.Any(f => f.DriveId == row.Saved.Id.ToString())))
                .Select(row => row.Disk);

            if (mode == DuplicateMode.Instant && !verify && _catalogue.Repository is CatalogueRepository catRepo)
            {
                var hasFingerprints = await catRepo.HasSavedFingerprintsAsync(selected.Select(id => id.ToString()).ToArray(), token);
                if (!hasFingerprints)
                {
                    DuplicateStatus = "No saved fingerprints for this drive yet. Run Quick or Balanced once.";
                    DuplicateProgress = "";
                    return;
                }
            }

            using var operation = _catalogue.BeginOperation(verify ? "Verify group" : mode.ToString(), mode == DuplicateMode.Instant ? null : disks);
            var service = new DuplicateDetectionService(_catalogue.Repository, _catalogue.DatabasePath, operation.Budget, _featureFlags);
            var workers = _catalogue.AllDrives.Where(r => r.Online && r.Saved is not null)
                .GroupBy(r => r.Saved!.Id.ToString())
                .ToDictionary(g => g.Key, g => operation.Budget.Readers(ReaderCount(g.First().Disk)));
            var currentSettings = _settingsStore?.Current;
            var limitHashing = _featureFlags.HashingIoCap && (currentSettings?.LimitHashingReadSpeed ?? false);
            var maxBpsByDrive = limitHashing
                ? _catalogue.AllDrives.Where(r => r.Online && r.Saved is not null)
                    .GroupBy(r => r.Saved!.Id.ToString())
                    .ToDictionary(
                        g => g.Key,
                        g => (g.First().Disk.SolidState
                            ? Math.Clamp(currentSettings!.HashingMaxReadMiBpsSsd, 1, 10_000)
                            : Math.Clamp(currentSettings!.HashingMaxReadMiBpsHdd, 1, 10_000)) * 1024 * 1024)
                : null;
            var options = new DuplicateScanOptions(
                DuplicateMinimumSize.Bytes,
                DuplicateCrossDriveOnly,
                mode,
                workers,
                IncludeSystemAndHidden: !SkipSystemAndHidden,
                LimitHashingReadSpeed: limitHashing,
                MaxHashingBytesPerSecondByDrive: maxBpsByDrive);
            var indexed = _catalogue.IndexedVolumes.Select(v => (v.DriveId, v.VolumeKey)).ToHashSet();
            var volumes = _catalogue.AllDrives
                .Where(row => (row.Online || mode == DuplicateMode.Instant) && row.Saved is not null && selected.Contains(row.Saved.Id))
                .SelectMany(row => row.Disk.Volumes.Select(volume => (Drive: row.Saved!.Id, Key: CatalogueVolumeIdentity.From(volume), Volume: volume)))
                .Where(item => indexed.Contains((item.Drive, item.Key)) && item.Volume.VolumeGuid.Length > 0 && item.Volume.FileSystemSerial.Length > 0)
                .GroupBy(item => (item.Drive.ToString(), item.Key))
                .ToDictionary(g => g.Key, g => g.First().Volume);

            if (volumes.Count == 0)
            {
                DuplicateStatus = "No connected indexed volumes are available. Refresh drives or index a connected drive.";
                DuplicateProgress = "";
                return;
            }

            var live = volumes.ToDictionary(item => item.Key, item => item.Value.VolumeGuid);
            var display = volumes.ToDictionary(item => item.Key, item => item.Value.MountPoint);
            _displayMounts = display;
            var scanFinished = false;
            var streamedGroups = new HashSet<DuplicateGroup>();
            var pendingPublish = new List<DuplicateGroupViewModel>(PublishBatchSize);
            var publishTimer = Stopwatch.StartNew();

            void FlushPendingGroups(bool force = false)
            {
                if (pendingPublish.Count == 0) return;
                if (!force && pendingPublish.Count < PublishBatchSize && publishTimer.ElapsedMilliseconds < PublishBatchIntervalMs)
                    return;
                Groups.AddRange(pendingPublish);
                pendingPublish.Clear();
                publishTimer.Restart();
            }

            var progress = new Progress<DuplicateScanProgress>(update =>
            {
                if (scanFinished || !ReferenceEquals(_cancellation, cancellation) || token.IsCancellationRequested) return;
                if (current.Stage != update.Stage || current.Pass != update.Pass)
                {
                    stageElapsed.Restart(); smoothedRate = lastSeconds = 0; lastCount = 0;
                }
                if (!verify && update.Results is not null)
                {
                    foreach (var match in update.Results)
                        if (streamedGroups.Add(match)) pendingPublish.Add(new(match, display));
                    FlushPendingGroups(force: false);
                }
                current = update;
                DuplicateCurrentPath = update.CurrentPath;
                DuplicateStatus = update.Stage switch
                {
                    DuplicateScanStage.Sampling when mode == DuplicateMode.Instant => "Comparing indexed sizes and cached fingerprints…",
                    DuplicateScanStage.Sampling when update.Pass == 3 => "Checking first 4 KB…",
                    DuplicateScanStage.Sampling => "Checking sample blocks…",
                    DuplicateScanStage.Verifying => "Checking full SHA-256…",
                    _ => "Grouping indexed files by size…"
                };
                UpdateTime();
            });

            await operation.PollAsync().WaitAsync(token);
            await operation.Budget.WaitAsync(0, token);
            IReadOnlyList<DuplicateGroup> groups;
            if (verify)
            {
                if (target is null || target.SourceFiles.Any(f => !live.ContainsKey((f.DriveId, f.VolumeKey))))
                {
                    DuplicateStatus = "Select a group and connect all its drives.";
                    DuplicateProgress = "";
                    return;
                }
                var files = target.SourceFiles.Select(f => f with { MountPoint = live[(f.DriveId, f.VolumeKey)] }).ToArray();
                groups = await service.VerifyGroupsAsync([new(target.Size, files, false)], progress, token);
                scanFinished = true;
                token.ThrowIfCancellationRequested();
                if (DuplicateCrossDriveOnly) groups = groups.Where(g => g.Files.Any(f => f.DriveId != g.Files[0].DriveId)).ToArray();

                int index = Groups.IndexOf(target);
                if (index >= 0)
                {
                    Groups.RemoveAt(index);
                    foreach (var group in groups.Reverse()) Groups.Insert(index, new(group, display));
                    SelectedDuplicateGroup = groups.Count > 0 ? Groups[index] : null;
                }
                else
                {
                    foreach (var group in groups) Groups.Add(new(group, display));
                    SelectedDuplicateGroup = groups.Count > 0 ? Groups[^1] : null;
                }
            }
            else
            {
                groups = await service.ScanAsync(live, progress, token, options);
                scanFinished = true;
                token.ThrowIfCancellationRequested();
                foreach (var group in groups)
                    if (streamedGroups.Add(group)) pendingPublish.Add(new(group, display));
                FlushPendingGroups(force: true);
                SelectedDuplicateGroup ??= Groups.FirstOrDefault();
                if (AutoKeepNewest && SelectedDuplicateGroup is not null)
                    SelectKeepRule(KeepRule.Newest);
            }

            DuplicateStatus = groups.Count == 0
                ? "No matching duplicates found."
                : $"{groups.Count:N0} {mode switch { DuplicateMode.Instant => "potential", DuplicateMode.Quick => "likely", DuplicateMode.Fast => "very likely", _ => "verified" }} duplicate groups · {groups.Sum(g => (long)g.Files.Count):N0} files";
            if (verify) DuplicateStatus = "Selected group · " + DuplicateStatus;
            DuplicateProgress = $"Completed in {DriveCatalogueService.FormatDuration(elapsed.Elapsed)}" +
                (current.Skipped > 0 ? $" · {current.Skipped:N0} files skipped" : "");
            if (!verify) DuplicateHasScanned = true;
            _paused = false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _paused = !verify;
            DuplicateStatus = verify ? "Verification paused." : "Scan paused.";
            DuplicateProgress = $"Paused after {DriveCatalogueService.FormatDuration(elapsed.Elapsed)}";
        }
        catch (Exception error)
        {
            failed = true;
            _log?.Error("DuplicateScan", error);
            DuplicateStatus = "Duplicate detection could not finish. " + error.Message;
            DuplicateProgress = "";
            _progress?.ReportError("duplicates", Stores.AppPage.Duplicates, "Duplicate scan failed", error.Message, error.ToString());
        }
        finally
        {
            timer.Stop();
            if (!failed) _progress?.Complete("duplicates");
            DuplicateCurrentPath = "";
            _cancellation = null;
            _pausing = false;
            _catalogue.Busy = false;
            DuplicateBusy = false;
            FindDuplicatesCommand.NotifyCanExecuteChanged();
            VerifySelectedGroupCommand.NotifyCanExecuteChanged();
            CancelDuplicateCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(DuplicateStartLabel));
            OnPropertyChanged(nameof(DuplicateModeDescription));
            _messenger.Send(new DuplicatesUpdatedMessage());
        }
    }
}
