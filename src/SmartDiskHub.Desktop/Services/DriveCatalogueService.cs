using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Application;
using SmartDiskHub.Desktop.Stores;
using SmartDiskHub.Domain;
using SmartDiskHub.Infrastructure;

namespace SmartDiskHub.Desktop.Services;

/// <summary>
/// Focused singleton service owning drive catalogue discovery, indexing, USN journal sync,
/// SMART/NVMe drive health polling, and SQLite budget/maintenance operations.
/// Replaces the monolithic MainViewModel god object.
/// </summary>
public sealed partial class DriveCatalogueService : ObservableObject, IDisposable
{
    private readonly ICatalogueRepository _repository;
    private readonly IDriveDiscovery _discovery;
    private readonly IFileCatalogueScanner _scanner;
    private readonly WindowsDriveHealthService _healthService = new();
    private readonly WindowsUsnJournal _journal = new();
    private readonly IMessenger _messenger;
    private readonly AppLogService? _log;
    private readonly OperationProgressService? _progress;
    private readonly CancellationTokenSource _lifetime = new();

    private DriveRow[] _all = [];
    private IReadOnlyList<IndexedVolume> _indexed = [];
    private HashSet<string> _knownOnlineDriveKeys = new(StringComparer.OrdinalIgnoreCase);
    private bool _hasCompletedFirstDiscovery;
    private CancellationTokenSource? _indexCancellation;
    private bool _initialized;
    private bool _disposed;

    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _indexing;
    [ObservableProperty] private string _status = "Checking drives…";
    [ObservableProperty] private string _indexProgressText = "";
    [ObservableProperty] private string _healthStatus = "";
    [ObservableProperty] private string _activity = "";
    [ObservableProperty] private bool _cooling;
    [ObservableProperty] private DriveIndexProgress? _currentJob;
    [ObservableProperty] private DriveHealthRow? _selectedHealth;

    public ICatalogueRepository Repository => _repository;
    public IDriveDiscovery Discovery => _discovery;
    public string DatabasePath { get; }
    public LocalAppSettings Policy { get; set; } = new();
    public const long LargeDbConsentThresholdBytes = 400L * 1024 * 1024;
    public Func<string, string, string, string, string?, string?>? PromptCallback { get; set; }
    public Action<bool>? OnAllowLargeDbChanged { get; set; }
    public bool IsInitialized => _initialized;
    public IReadOnlyList<DriveRow> AllDrives => _all;
    public IReadOnlyList<IndexedVolume> IndexedVolumes => _indexed;
    public bool HasDrives => Rows.Count > 0;
    public bool HasActivity => Activity.Length > 0;
    public CancellationToken LifetimeToken
    {
        get
        {
            try { return _disposed ? new CancellationToken(canceled: true) : _lifetime.Token; }
            catch (ObjectDisposedException) { return new CancellationToken(canceled: true); }
        }
    }

    public ObservableCollection<DriveRowViewModel> Rows { get; } = [];
    public ObservableCollection<IndexedVolumeOption> BrowseVolumes { get; } = [];
    public ObservableCollection<DriveIndexProgress> IndexJobs { get; } = [];
    public ObservableCollection<DriveHealthRow> HealthRows { get; } = [];

    public IAsyncRelayCommand RefreshCommand { get; }
    public IRelayCommand CancelIndexCommand { get; }
    public IAsyncRelayCommand ReadHealthCommand { get; }

    public DriveCatalogueService(
        ICatalogueRepository repository,
        IDriveDiscovery discovery,
        IFileCatalogueScanner scanner,
        string databasePath,
        IMessenger messenger,
        AppLogService? log = null,
        OperationProgressService? progress = null)
    {
        _repository = repository;
        _discovery = discovery;
        _scanner = scanner;
        DatabasePath = databasePath;
        _messenger = messenger;
        _log = log;
        _progress = progress;

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        CancelIndexCommand = new RelayCommand(() => _indexCancellation?.Cancel());
        ReadHealthCommand = new AsyncRelayCommand(ReadHealthAsync);
    }

    public static string FormatDuration(TimeSpan value) =>
        value.TotalHours >= 1 ? value.ToString(@"h\:mm\:ss") : value.ToString(@"m\:ss");

    public void SetExcludedFolders(IEnumerable<string> folders)
    {
        if (_scanner is FileCatalogueScanner scanner) scanner.SetExcludedFolders(folders);
    }

    public void SetSqliteBudget(SqliteBudgetProfile budget) => _repository.SetBudgetProfile(budget);

    public async Task RefreshAsync()
    {
        if (Busy) return;
        Busy = true;
        try
        {
            bool starting = !_initialized;
            if (!_initialized)
            {
                Status = "Preparing the catalogue. A compact safety backup is created automatically before schema upgrades.";
                await _repository.InitializeAsync(_lifetime.Token);
                var saved = await _repository.LoadDisksAsync(_lifetime.Token);
                _all = saved.Select(s => new DriveRow(s.Evidence, s, new(MatchKind.Matched, s.Id,
                    "Saved catalogue; availability has not yet been checked.", []), false)).ToArray();
                _initialized = true;
            }
            if (starting) { await ReloadIndexMetadataAsync(); Refilter(); }
            if (starting && Policy.Profile == DriveProfile.Preservation && Policy.SkipSleeping)
            {
                Status = "Saved catalogue loaded. Refresh to discover connected drives.";
                return;
            }
            if (_discovery is WindowsDriveDiscovery windows) windows.SkipSleeping = Policy.SkipSleeping;
            // Drive letters can be reassigned across swapped external drives; drop cached volume info before re-discovering.
            WindowsStorageTopology.ClearVolumeInfoCache();
            Status = "Reading device information. Saved file catalogues remain available.";
            _all = (await new RefreshCatalogue(_discovery, _repository).ExecuteAsync(_lifetime.Token)).ToArray();
            foreach (var added in _all.Where(row => row.Online && row.Match.Kind == MatchKind.New && row.Saved is not null))
                CaptureBaselineAsync(added.Saved!.Id, added.Disk, _lifetime.Token).SafeFireAndForget(_log, context: "CaptureBaseline");
            await ReloadIndexMetadataAsync();
            Refilter();
            var onlineKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in _all.Where(x => x.Online))
            {
                var key = r.Saved?.Id.ToString() ?? r.Disk.DevicePath;
                onlineKeys.Add(key);
                if (_hasCompletedFirstDiscovery && !_knownOnlineDriveKeys.Contains(key))
                {
                    var label = r.Saved?.Name ?? r.Disk.Model ?? r.Disk.DevicePath;
                    var mounts = string.Join(", ", r.Disk.Volumes.Select(v => v.MountPoint).Where(m => !string.IsNullOrWhiteSpace(m)));
                    var detail = string.IsNullOrWhiteSpace(mounts) ? "Connected and ready to index." : $"{mounts} connected · ready to index.";
                    _messenger.Send(new ToastMessage($"New drive connected: {label}", detail, "ok"));
                }
            }
            _knownOnlineDriveKeys = onlineKeys;
            _hasCompletedFirstDiscovery = true;

            Status = $"Device information updated · {_all.Count(x => x.Online)} connected · {_indexed.Sum(x => x.EntryCount):N0} saved folders/files.";
            _messenger.Send(new DrivesUpdatedMessage());
        }
        catch (OperationCanceledException) { Status = "Cancelled."; }
        catch (Exception error)
        {
            _log?.Error("RefreshDrives", error);
            Status = "Device refresh unavailable: " + error.Message + " Saved information is retained and searchable.";
        }
        finally { Busy = false; }
    }

    public async Task<IReadOnlyList<DriveRowViewModel>> RefreshAfterDeviceChangeAsync()
    {
        await RefreshAsync();
        if (_disposed) return [];
        return _all.Where(row => row.Online && row.Match.Kind == MatchKind.New && row.Saved is not null)
            .Select(row => new DriveRowViewModel(row, new Dictionary<string, IndexedVolume>()))
            .Where(row => row.CanIndex).ToArray();
    }

    public Task<IReadOnlyList<SavedDisk>> GetSavedAsync() => _repository.LoadDisksAsync(_lifetime.Token);

    public async Task AssociateAsync(DriveRowViewModel row, Guid? existingId)
    {
        if (Busy) return;
        Busy = true;
        try
        {
            if (existingId is not null && _all.Any(x => x.Online && x.Saved?.Id == existingId))
                throw new InvalidOperationException("That catalogue is already associated with another connected drive.");
            var saved = await GetSavedAsync();
            var existing = saved.FirstOrDefault(x => x.Id == existingId);
            var entry = new SavedDisk(existing?.Id ?? Guid.NewGuid(), existing?.Name ?? row.Title, row.Source.Disk, DateTimeOffset.UtcNow);
            await _repository.SaveDiskAsync(entry, _lifetime.Token);
            if (existing is null) CaptureBaselineAsync(entry.Id, row.Source.Disk, _lifetime.Token).SafeFireAndForget(_log, context: "CaptureBaseline");
            _all = _all.Where(x => x != row.Source && x.Saved?.Id != entry.Id).Append(new(row.Source.Disk, entry,
                new(MatchKind.Matched, entry.Id, "Explicit association confirmed for this connection.", [entry.Id]), true)).ToArray();
            Refilter();
            Status = "Catalogue association saved. No files were modified.";
            _messenger.Send(new DrivesUpdatedMessage());
        }
        catch (Exception error) { _log?.Error("AssociateDrive", error); Status = "Association not saved: " + error.Message; }
        finally { Busy = false; }
    }

    public async Task ManageDriveAsync(Guid drive, string? nickname, bool forget, string? volume = null)
    {
        if (Busy || !_initialized || _repository is not CatalogueRepository catalogue)
            throw new InvalidOperationException("Wait for the current catalogue operation to finish.");
        Busy = true;
        try
        {
            if (forget)
            {
                await catalogue.ForgetCatalogueAsync(drive, volume, _lifetime.Token);
                var job = IndexJobs.FirstOrDefault(item => item.DriveId == drive);
                if (job != null) IndexJobs.Remove(job);
                if (volume is null) _all = _all.Where(row => row.Saved?.Id != drive).ToArray();
            }
            else if (nickname is not null)
            {
                await catalogue.RenameDriveAsync(drive, nickname, _lifetime.Token);
                _all = _all.Select(row => row.Saved is { } saved && saved.Id == drive ?
                    row with { Saved = saved with { Name = nickname } } : row).ToArray();
            }
            await ReloadIndexMetadataAsync();
            Refilter();
            _messenger.Send(new DrivesUpdatedMessage());
        }
        finally { Busy = false; }
    }

    public async Task<bool> IndexAsync(DriveRowViewModel row)
    {
        if (Busy || row.Source.Saved is null || !row.Source.Online) return false;
        if (!Policy.AllowLargeCatalogueDb && _repository is CatalogueRepository sizeRepo)
        {
            var currentBytes = sizeRepo.GetTotalDiskBytes();
            if (currentBytes >= LargeDbConsentThresholdBytes)
            {
                var sizeMb = currentBytes / (1024.0 * 1024.0);
                var choice = PromptCallback?.Invoke(
                    "Catalogue database is over 400 MB",
                    $"Your catalogue database is currently {sizeMb:N0} MB (including WAL).\n\n" +
                    "Allow Smart Disk HUB to grow the database beyond 400 MB to continue indexing? " +
                    "You can also run Compact Catalogue in Settings to reclaim unused space first.",
                    "Cancel",
                    "Allow 400+ MB",
                    null);
                if (choice != "Allow 400+ MB")
                {
                    Status = $"Indexing paused — database is {sizeMb:N0} MB. Run Compact in Settings or allow >400 MB.";
                    _messenger.Send(new ToastMessage("Database size limit", Status, "warn"));
                    return false;
                }
                Policy = Policy with { AllowLargeCatalogueDb = true };
                OnAllowLargeDbChanged?.Invoke(true);
            }
        }
        Busy = true;
        Indexing = true;
        bool succeeded = false;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _indexCancellation = cancellation;
        var token = cancellation.Token;
        var timer = Stopwatch.StartNew();
        long files = 0, folders = 0, issues = 0;
        var journalUpdates = 0;
        var fullScans = 0;
        var job = IndexJobs.FirstOrDefault(item => item.DriveId == row.Source.Saved.Id) ?? new DriveIndexProgress(row.Source.Saved.Id, row.Title);
        if (!IndexJobs.Contains(job)) IndexJobs.Add(job);
        job.Percent = 0;
        CurrentJob = job;
        _messenger.Send(new ToastMessage("Indexing started", $"{row.Title} · scanning folders and files…", "info"));
        job.Remaining = "Estimating remaining time…";
        var expected = _indexed.Where(item => item.DriveId == row.Source.Saved.Id).Sum(item => item.EntryCount);
        job.IsIndeterminate = expected <= 0;
        try
        {
            using var operation = BeginOperation("Index", [row.Source.Disk]);
            await operation.PollAsync().WaitAsync(token);
            await operation.Budget.WaitAsync(0, token);
            var volumes = row.Source.Disk.Volumes.Where(v => Directory.Exists(v.MountPoint)).ToArray();
            if (volumes.Length == 0) throw new IOException("No readable mounted volume is available.");
            var catalogue = _repository as CatalogueRepository;
            var exclusions = (_scanner as FileCatalogueScanner)?.FolderExclusions;
            if (catalogue is not null && exclusions is not null) await catalogue.UpdateScanPolicyAsync(exclusions, token);

            foreach (var volume in volumes)
            {
                await operation.Budget.WaitAsync(0, token);
                var key = CatalogueVolumeIdentity.From(volume);
                var header = new IndexedVolume(row.Source.Saved.Id, key, volume.Label, volume.MountPoint, DateTimeOffset.UtcNow, 0);
                IndexProgressText = $"Checking NTFS journal on {volume.MountPoint}…";
                if (catalogue is not null &&
                    await catalogue.LoadUsnCheckpointAsync(header, token) is { } previous &&
                    await _journal.ReadAsync(header, volume, previous, token, exclusions) is { } changes &&
                    await catalogue.ApplyUsnChangesAsync(header, previous, changes, token))
                {
                    journalUpdates++;
                    continue;
                }
                IndexProgressText = $"Indexing {volume.MountPoint} · elapsed {FormatDuration(timer.Elapsed)}";
                if (catalogue is not null && _scanner is FileCatalogueScanner fileScanner &&
                    !_indexed.Any(saved => saved.DriveId == header.DriveId && saved.VolumeKey == key))
                {
                    IndexProgressText = $"Building a quick preview of {volume.MountPoint}…";
                    var preview = fileScanner.ScanPreviewAsync(header.DriveId, key, volume.MountPoint, token);
                    await catalogue.ReplaceVolumeEntriesAsync(header, preview, null, token, preview: true);
                    await ReloadIndexMetadataAsync();
                    Refilter();
                    Status = $"{volume.MountPoint} quick preview is searchable. Full indexing is running.";
                }
                var progress = new Progress<CatalogueScanCount>(counts =>
                {
                    if (!ReferenceEquals(_indexCancellation, cancellation) || token.IsCancellationRequested) return;
                    IndexProgressText = $"Indexing {volume.MountPoint} · {counts.Files:N0} files · {counts.Folders:N0} folders · {counts.Issues:N0} skipped · elapsed {FormatDuration(timer.Elapsed)}";
                    if (expected > 0)
                    {
                        var done = counts.Files + counts.Folders + counts.Issues;
                        job.Percent = Math.Clamp(100.0 * done / expected, 0, 95);
                        var remaining = done > 0 ? TimeSpan.FromSeconds(Math.Max(0, timer.Elapsed.TotalSeconds * (expected - done) / done)) : TimeSpan.Zero;
                        job.Remaining = done >= expected ? "Finishing…" : done > 0 ? $"About {FormatDuration(remaining)} left" : "Estimating remaining time…";
                    }
                    else job.Remaining = $"{FormatDuration(timer.Elapsed)} elapsed · estimating";
                    _progress?.Report(new OperationProgress("index", AppPage.Drives, $"Indexing {row.Title}",
                        expected > 0 ? job.Percent : null, $"{volume.MountPoint} · {counts.Files:N0} files",
                        EtaText: job.Remaining, CancelAction: () => _indexCancellation?.Cancel()));
                });
                var scan = TrackIndexProgress(_scanner.ScanAsync(row.Source.Saved.Id, key, volume.MountPoint, token),
                    () => files++, () => folders++, () => issues++, () => files + folders + issues, progress, operation.Budget, token);
                if (catalogue is not null)
                    await catalogue.ReplaceVolumeEntriesAsync(header, scan, await _journal.CaptureAsync(volume, token), token);
                else
                    await _repository.ReplaceVolumeEntriesAsync(header, scan, token);
                fullScans++;
            }
            if (catalogue is not null && fullScans > 0) await catalogue.TrimSamplesAsync(token);
            Status = $"Catalogue updated for {row.Title} in {FormatDuration(timer.Elapsed)} · {journalUpdates} journal updates · {fullScans} full scans.";
            job.IsIndeterminate = false; job.Percent = 100; job.Remaining = $"Done in {FormatDuration(timer.Elapsed)}";
            succeeded = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Status = $"Indexing paused · {journalUpdates + fullScans} volumes published. Select Update folder/file catalogue to resume.";
            job.IsIndeterminate = false; job.Remaining = "Paused";
        }
        catch (Exception error)
        {
            _log?.Error("IndexDrive", error);
            Status = $"Indexing stopped after publishing {journalUpdates + fullScans} volumes. {error.Message}";
            job.IsIndeterminate = false; job.Remaining = "Stopped · see status";
        }
        finally
        {
            _progress?.Complete("index");
            _indexCancellation = null;
            Indexing = false;
            CurrentJob = null;
            if (!_disposed)
            {
                try { await ReloadIndexMetadataAsync(); Refilter(); _messenger.Send(new DrivesUpdatedMessage()); }
                catch (OperationCanceledException) when (_disposed) { }
                catch (Exception error)
                {
                    _log?.Error("ReloadCatalogue", error);
                    Status += " Could not reload catalogue counts: " + error.Message;
                }
            }
            Busy = false;
        }
        return succeeded;
    }

    private static async IAsyncEnumerable<CatalogueEntry> TrackIndexProgress(
        IAsyncEnumerable<CatalogueEntry> source,
        Action onFile, Action onFolder, Action onIssue, Func<long> getTotal,
        IProgress<CatalogueScanCount> progress, ScanBudget budget, [EnumeratorCancellation] CancellationToken token)
    {
        var interval = Stopwatch.StartNew();
        long f = 0, d = 0, iss = 0;
        await foreach (var entry in source.WithCancellation(token).ConfigureAwait(false))
        {
            if (getTotal() % 128 == 0) await budget.WaitAsync(0, token);
            if (entry.Kind == CatalogueItemKind.File) { onFile(); f++; }
            else if (entry.Kind == CatalogueItemKind.Folder) { onFolder(); d++; }
            else { onIssue(); iss++; }
            yield return entry;
            if (interval.ElapsedMilliseconds < 250) continue;
            progress.Report(new(f, d, iss));
            interval.Restart();
        }
        progress.Report(new(f, d, iss));
    }

    public async Task ReadHealthAsync()
    {
        var previousDevice = SelectedHealth?.Device;
        HealthRows.Clear();
        SelectedHealth = null;
        HealthStatus = "Finding connected physical drives…";
        var token = _lifetime.Token;
        try
        {
            _progress?.Report(new OperationProgress("health", AppPage.Health, "Reading drive health…"), force: true);
            var discovery = await _discovery.DiscoverAsync(token);
            foreach (var disk in discovery.Disks)
            {
                token.ThrowIfCancellationRequested();
                HealthStatus = $"Reading health for {disk.Model}…";
                var reading = await _healthService.ReadAsync(disk, token);
                DriveHealthBaseline? baseline = null;
                var saved = _all.FirstOrDefault(row => row.Online &&
                    row.Disk.DevicePath.Equals(disk.DevicePath, StringComparison.OrdinalIgnoreCase) &&
                    row.Disk.EvidenceKey.Equals(disk.EvidenceKey, StringComparison.OrdinalIgnoreCase))?.Saved;
                if (_initialized && saved is not null && _repository is CatalogueRepository catalogue)
                {
                    try
                    {
                        baseline = await catalogue.LoadHealthBaselineAsync(saved.Id, token);
                        if (baseline is null && reading.State != DriveHealthState.Unavailable)
                        {
                            baseline = new(DateTimeOffset.Now, reading);
                            SaveBaselineAsync(catalogue, saved.Id, baseline, token).SafeFireAndForget(_log, context: "SaveBaseline");
                        }
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    { Trace.TraceWarning("Could not load drive health baseline: {0}", error.Message); }
                }
                var health = new DriveHealthRow(disk, reading, baseline);
                HealthRows.Add(health);
                if (SelectedHealth == null || previousDevice == disk.DevicePath) SelectedHealth = health;
            }
            HealthStatus = HealthRows.Count == 0 ? "No connected physical drives found." :
                $"Checked {HealthRows.Count:N0} connected drives at {DateTime.Now:t}.";
            _messenger.Send(new HealthUpdatedMessage());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { _log?.Error("ReadHealth", error); HealthStatus = "Drive health unavailable: " + error.Message; }
        finally { _progress?.Complete("health"); }
    }

    public Task<(long Free, long Total)> StorageUsageAsync() =>
        _repository is CatalogueRepository repo ? repo.StorageUsageAsync(_lifetime.Token) : Task.FromResult((0L, 0L));

    public async Task CompactCatalogueAsync()
    {
        if (Busy || !_initialized) throw new InvalidOperationException("Wait for the current catalogue operation to finish.");
        Busy = true;
        try
        {
            _progress?.Report(new OperationProgress("compact", AppPage.Settings, "Compacting SQLite catalogue…"), force: true);
            using var operation = BeginOperation("Compaction");
            await _repository.OptimizeStorageAsync(_lifetime.Token);
        }
        finally { _progress?.Complete("compact"); Busy = false; }
    }

    public async Task ManageCatalogueBackupAsync(string path, bool restore)
    {
        if (Busy || !_initialized || _repository is not CatalogueRepository catalogue)
            throw new InvalidOperationException("Wait for the current catalogue operation to finish.");
        Busy = true;
        try
        {
            using var operation = BeginOperation(restore ? "Restore" : "Backup");
            if (!restore) { await catalogue.BackupAsync(path, _lifetime.Token); return; }
            await catalogue.RestoreAsync(path, _lifetime.Token);
            _initialized = false;
            _all = [];
            _indexed = [];
            Rows.Clear();
            BrowseVolumes.Clear();
            IndexJobs.Clear();
            HealthRows.Clear();
            SelectedHealth = null;
        }
        finally { Busy = false; }
        await RefreshAsync();
    }

    public async Task<StorageAnalysisResult?> AnalyzeStorageAsync(Guid? driveId, string? volumeKey, bool excludeSystemFiles, CancellationToken token)
    {
        if (!_initialized) return null;
        return await _repository.AnalyzeStorageAsync(driveId, volumeKey, excludeSystemFiles, token);
    }

    public async Task<StorageAnalysisResult?> AnalyzeDriveQuickAsync(Guid driveId)
    {
        if (!_initialized) return null;
        try { return await _repository.AnalyzeStorageAsync(driveId, null, true, _lifetime.Token); }
        catch { return null; }
    }

    public IProgress<long> CreateOperation(string name, IEnumerable<DiskSnapshot>? disks, out ScanBudget budget)
    {
        var op = BeginOperation(name, disks);
        budget = op.Budget;
        return new OpDisposableWrapper(op);
    }

    internal OperationHandle BeginOperation(string name, IEnumerable<DiskSnapshot>? disks = null) => new(this, name, disks);

    private async Task CaptureBaselineAsync(Guid drive, DiskSnapshot disk, CancellationToken token)
    {
        if (_repository is not CatalogueRepository catalogue) return;
        try
        {
            var reading = await _healthService.ReadAsync(disk, token);
            if (reading.State != DriveHealthState.Unavailable)
                await SaveBaselineAsync(catalogue, drive, new(DateTimeOffset.Now, reading), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { Trace.TraceWarning("Could not read initial drive health: {0}", error.Message); }
    }

    private static async Task SaveBaselineAsync(CatalogueRepository catalogue, Guid drive, DriveHealthBaseline baseline, CancellationToken token)
    {
        try { await catalogue.SaveHealthBaselineAsync(drive, baseline, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { Trace.TraceWarning("Could not save drive health baseline: {0}", error.Message); }
    }

    internal async Task ReloadIndexMetadataAsync()
    {
        _indexed = await _repository.LoadIndexedVolumesAsync(_lifetime.Token);
        var saved = await _repository.LoadDisksAsync(_lifetime.Token);
        var names = saved.ToDictionary(x => x.Id, x => x.Name);
        BrowseVolumes.Clear();
        foreach (var volume in _indexed) BrowseVolumes.Add(new(volume, names.GetValueOrDefault(volume.DriveId, "Saved drive")));
    }

    private void Refilter()
    {
        var byDrive = _indexed.GroupBy(x => x.DriveId).ToDictionary(x => x.Key, x => (IReadOnlyDictionary<string, IndexedVolume>)x.ToDictionary(v => v.VolumeKey));
        Rows.Clear();
        foreach (var row in _all.OrderByDescending(x => x.Online).ThenBy(x => x.Saved?.Name ?? x.Disk.Model))
            Rows.Add(new(row, row.Saved is not null && byDrive.TryGetValue(row.Saved.Id, out var found) ? found : new Dictionary<string, IndexedVolume>()));
        OnPropertyChanged(nameof(HasDrives));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _lifetime.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private sealed class OpDisposableWrapper(OperationHandle op) : IProgress<long>, IDisposable
    {
        public void Report(long value) { }
        public void Dispose() => op.Dispose();
    }

    internal sealed class OperationHandle : IDisposable
    {
        private readonly DriveCatalogueService _owner;
        private readonly LocalAppSettings _policy;
        private readonly string _name;
        private readonly DiskSnapshot[] _disks;
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
        private readonly Stopwatch _elapsed = Stopwatch.StartNew();
        private readonly (long Read, long Written)? _initial = WindowsDriveActivity.ProcessBytes();
        private readonly Dictionary<string, WindowsDriveActivity.DiskIo> _previous = new();
        private readonly Dictionary<string, int> _margins = new();
        private double _lastSeconds;
        private long _diskRead, _diskWritten, _lastRead, _atPoll;
        private int _ticks;
        private string _thermal = "checking sensors", _load = "unavailable";
        private bool _polling, _disposed;
        public ScanBudget Budget { get; }

        public OperationHandle(DriveCatalogueService owner, string name, IEnumerable<DiskSnapshot>? disks = null)
        {
            _owner = owner;
            _name = name;
            _policy = owner.Policy;
            _disks = disks?.DistinctBy(d => d.DevicePath).ToArray() ?? [];
            Budget = new(_policy.Profile, _policy.ScanLimit);
            Display(false);
            _timer.Tick += Tick;
            _timer.Start();
        }

        private void Tick(object? sender, EventArgs args) =>
            TickAsync().SafeFireAndForget(_owner._log, context: "OperationHandle.Tick");

        private async Task TickAsync()
        {
            if (_disposed) return;
            try
            {
                Display(false);
                if (++_ticks % 5 == 0) await PollAsync();
            }
            catch (OperationCanceledException) { }
        }

        public async Task PollAsync()
        {
            if (_polling || _disks.Length == 0 || _disposed) return;
            _polling = true;
            try
            {
                var samples = await Task.Run(async () =>
                {
                    var rows = new List<(string Device, int? Temp, int Threshold, WindowsDriveActivity.DiskIo? Io)>();
                    foreach (var disk in _disks)
                    {
                        if (_owner._lifetime.IsCancellationRequested) break;
                        var sensor = WindowsDriveActivity.Temperature(disk.DevicePath);
                        var temp = sensor.Temperature;
                        if (temp is null && disk.SolidState)
                            temp = (await _owner._healthService.ReadAsync(disk, _owner._lifetime.Token)).Nvme?.TemperatureCelsius;
                        var limit = Math.Min(_policy.PauseTemperature, sensor.Warning ?? int.MaxValue);
                        rows.Add((disk.DevicePath, temp, limit, WindowsDriveActivity.Activity(disk.DevicePath)));
                    }
                    return rows;
                });
                if (_disposed) return;
                double? busy = null;
                long otherBytes = 0;
                foreach (var row in samples)
                {
                    if (row.Temp is int t) _margins[row.Device] = t - row.Threshold;
                    else if (_margins.GetValueOrDefault(row.Device) < 0 && !Budget.Paused) _margins.Remove(row.Device);
                    if (row.Io is not { } io) continue;
                    if (_previous.TryGetValue(row.Device, out var prev) && io.Time > prev.Time && io.Idle >= prev.Idle)
                    {
                        var load = Math.Clamp(100d * (1 - (io.Idle - prev.Idle) / (double)(io.Time - prev.Time)), 0, 100);
                        busy = Math.Max(load, busy ?? 0);
                        _diskRead += Math.Max(0, io.Read - prev.Read);
                        _diskWritten += Math.Max(0, io.Written - prev.Written);
                        otherBytes += Math.Max(0, io.Read - prev.Read + io.Written - prev.Written);
                    }
                    _previous[row.Device] = io;
                }
                _load = busy.HasValue ? $"{busy:0}% busy · All apps ↓ {DriveRowViewModel.Format(_diskRead)} ↑ {DriveRowViewModel.Format(_diskWritten)}" : "unavailable";
                var valid = samples.Where(s => s.Temp.HasValue).ToArray();
                _thermal = valid.Length == 0 ? "sensor unavailable" : $"{valid.Max(s => s.Temp)} °C max ({valid.Length}/{_disks.Length})";
                var appActive = System.Windows.Application.Current?.MainWindow?.IsActive == true;
                var contended = busy >= 90 && otherBytes > Budget.ReadBytes - _atPoll + 32L * 1048576;
                _atPoll = Budget.ReadBytes;
                Budget.Observe(!appActive || contended, _margins.Count == 0 ? null : _margins.Values.Max(), 0);
                Display(false);
            }
            finally { _polling = false; }
        }

        private void Display(bool finished)
        {
            var seconds = _elapsed.Elapsed.TotalSeconds;
            var appRead = Math.Max(0, Budget.ReadBytes - _lastRead);
            var delta = seconds - _lastSeconds;
            _lastRead = Budget.ReadBytes;
            _lastSeconds = seconds;
            var speed = delta > 0.1 ? appRead / delta : 0;
            var process = WindowsDriveActivity.ProcessBytes();
            var io = _initial is { } start && process is { } now
                ? $"Process ↓ {DriveRowViewModel.Format(Math.Max(0, now.Read - start.Read))} ↑ {DriveRowViewModel.Format(Math.Max(0, now.Written - start.Written))}"
                : "Process I/O unavailable";
            var budgetState = Budget.Paused ? "Paused (thermal limit)" : Budget.RateMiB > 0 ? $"Throttled ({Budget.RateMiB} MiB/s)" : "Normal";
            _owner.Cooling = Budget.Paused;
            _owner.Activity = finished ? "" : $"{_name} · {DriveRowViewModel.Format((long)speed)}/s · {io} · Disk {_load} · {_thermal} · {budgetState}";
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Stop();
            _timer.Tick -= Tick;
            Display(true);
        }
    }
}
