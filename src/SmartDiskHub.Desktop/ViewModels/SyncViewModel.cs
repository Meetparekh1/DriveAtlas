using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SmartDiskHub.Desktop.Converters;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;
using SmartDiskHub.Infrastructure;

namespace SmartDiskHub.Desktop.ViewModels;

public sealed record RunStripCell(string Tone);
public sealed record SyncProfileCardVm(
    SyncProfileRecord Record,
    string Name,
    string Source,
    string LocalTargetDisplay,
    string OnlineTargetDisplay,
    bool HasOnlineTarget,
    string Schedule,
    string StatusBadge,
    string StatusTone,
    IReadOnlyList<RunStripCell> Last14Runs);

public sealed partial class SyncViewModel : PageViewModelBase
{
    private readonly AppWorkspace _ws;
    private readonly FolderSyncService _syncService;
    private CancellationTokenSource? _syncCts;

    public override AppPage Page => AppPage.Sync;
    public override string PageTitle => "Sync & Backup";

    [ObservableProperty] private string _selectedTab = "Jobs";
    [ObservableProperty] private string _kpiProtectedValue = "0";
    [ObservableProperty] private string _kpiProtectedUnit = "B";
    [ObservableProperty] private string _kpiOnlineValue = "0";
    [ObservableProperty] private string _kpiOnlineUnit = "B";
    [ObservableProperty] private string _summaryText = "Every folder can keep a local and an online copy.";
    [ObservableProperty] private bool _isAddingJob;

    [ObservableProperty] private string _newJobName = "";
    [ObservableProperty] private string _newJobSource = "";
    [ObservableProperty] private string _newJobLocalTarget = "";
    [ObservableProperty] private string _newJobCloudProvider = "OneDrive";
    [ObservableProperty] private string _newJobCloudSubfolder = "SmartDiskHubBackup";
    [ObservableProperty] private bool _newJobUseCloud = true;
    [ObservableProperty] private string _newJobSchedule = "Daily · 2:00 AM";
    [ObservableProperty] private bool _newJobDeleteExtra;
    [ObservableProperty] private bool _newJobVerify = true;
    [ObservableProperty] private string? _editingProfileId;

    public ObservableCollection<DetectedCloudClient> Destinations { get; } = [];
    public ObservableCollection<SyncProfileCardVm> Profiles { get; } = [];
    public ObservableCollection<SyncRunRecord> RecentRuns { get; } = [];

    public IReadOnlyList<string> ScheduleChoices { get; } = ["Manual", "Every 6 h", "Daily · 2:00 AM", "When drive connects"];

    public IRelayCommand<string> SetTabCommand { get; }
    public IRelayCommand OpenNewJobCommand { get; }
    public IRelayCommand CancelNewJobCommand { get; }
    public IRelayCommand PickNewSourceCommand { get; }
    public IRelayCommand PickNewLocalTargetCommand { get; }
    public IAsyncRelayCommand SaveJobCommand { get; }
    public IAsyncRelayCommand<SyncProfileCardVm> RunJobCommand { get; }
    public IRelayCommand<SyncProfileCardVm> EditJobCommand { get; }
    public IAsyncRelayCommand<SyncProfileCardVm> DeleteJobCommand { get; }
    public IAsyncRelayCommand<DetectedCloudClient> ConnectCloudCommand { get; }

    public SyncViewModel(AppWorkspace ws)
    {
        _ws = ws;
        _syncService = new FolderSyncService(new WindowsCopyService(ws.FeatureFlags, ws.StateStore), ws.SafeDelete, ws.FeatureFlags);
        SetTabCommand = new RelayCommand<string>(t => { if (!string.IsNullOrWhiteSpace(t)) SelectedTab = t; });
        OpenNewJobCommand = new RelayCommand(() =>
        {
            EditingProfileId = null;
            NewJobName = "";
            NewJobSource = "";
            NewJobLocalTarget = "";
            NewJobCloudSubfolder = "SmartDiskHubBackup";
            IsAddingJob = true;
        });
        CancelNewJobCommand = new RelayCommand(() => IsAddingJob = false);
        PickNewSourceCommand = new RelayCommand(() =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Select source folder" };
            if (dlg.ShowDialog() == true)
            {
                NewJobSource = dlg.FolderName;
                if (string.IsNullOrWhiteSpace(NewJobName)) NewJobName = Path.GetFileName(dlg.FolderName.TrimEnd('\\'));
            }
        });
        PickNewLocalTargetCommand = new RelayCommand(() =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Select local backup folder" };
            if (dlg.ShowDialog() == true) NewJobLocalTarget = dlg.FolderName;
        });
        SaveJobCommand = new AsyncRelayCommand(SaveJobAsync);
        RunJobCommand = new AsyncRelayCommand<SyncProfileCardVm>(RunJobAsync);
        EditJobCommand = new RelayCommand<SyncProfileCardVm>(p =>
        {
            if (p is null) return;
            EditingProfileId = p.Record.Id;
            NewJobName = p.Record.Name;
            NewJobSource = p.Record.SourceFolder;
            NewJobLocalTarget = p.Record.LocalTarget ?? "";
            NewJobUseCloud = !string.IsNullOrWhiteSpace(p.Record.CloudTarget);
            NewJobCloudProvider = p.Record.CloudProvider ?? "OneDrive";
            NewJobCloudSubfolder = p.Record.CloudTarget ?? "SmartDiskHubBackup";
            NewJobSchedule = p.Record.Schedule;
            NewJobDeleteExtra = p.Record.DeleteExtra;
            NewJobVerify = p.Record.VerifyCopy;
            IsAddingJob = true;
        });
        DeleteJobCommand = new AsyncRelayCommand<SyncProfileCardVm>(async p =>
        {
            if (p is null) return;
            await _ws.StateStore.DeleteSyncProfileAsync(p.Record.Id);
            await LoadAllAsync();
        });
        ConnectCloudCommand = new AsyncRelayCommand<DetectedCloudClient>(async client =>
        {
            if (client is null || _ws.ConnectCloudCallback is null) return;
            var changed = await _ws.ConnectCloudCallback(client);
            if (changed) await LoadAllAsync();
        });

        TopBarActions.Add(new("+ New backup job", "IconPlus", OpenNewJobCommand, IsPrimary: true));
        LoadAllAsync().SafeFireAndForget(context: "SyncLoadAll");
    }

    public override void OnNavigatedTo(string? parameter = null) => LoadAllAsync().SafeFireAndForget(context: "SyncLoadAll");

    private async Task LoadAllAsync()
    {
        var manual = await _ws.StateStore.LoadCloudLinksAsync();
        Destinations.Clear();
        foreach (var d in CloudClientDetector.DetectAll(manual)) Destinations.Add(d);

        var profiles = await _ws.StateStore.LoadSyncProfilesAsync();
        var runs = await _ws.StateStore.LoadSyncRunsAsync(null, 50);

        RecentRuns.Clear();
        foreach (var r in runs.Take(15)) RecentRuns.Add(r);

        Profiles.Clear();
        foreach (var p in profiles)
        {
            var pRuns = runs.Where(r => r.ProfileId == p.Id).Take(14).Reverse().ToList();
            var cells = new List<RunStripCell>(14);
            for (int i = 0; i < 14 - pRuns.Count; i++) cells.Add(new("off"));
            foreach (var r in pRuns) cells.Add(new(r.Tone is "error" or "failed" ? "bad" : "ok"));

            var hasCloud = !string.IsNullOrWhiteSpace(p.CloudTarget);
            Profiles.Add(new(p, p.Name, p.SourceFolder,
                string.IsNullOrWhiteSpace(p.LocalTarget) ? "Not set" : p.LocalTarget,
                hasCloud ? $"{p.CloudProvider} · /{p.CloudTarget}" : "Not set · add online copy",
                hasCloud, p.Schedule, p.Enabled ? "On" : "Paused", p.Enabled ? "ok" : "warn", cells));
        }

        var totalBytes = runs.Where(r => r.Tone == "ok").Sum(r => r.SizeBytes);
        var onlineBytes = runs.Where(r => r.Tone == "ok" && (r.Destination.Contains("OneDrive") || r.Destination.Contains("Google") || r.Destination.Contains("Dropbox"))).Sum(r => r.SizeBytes);
        (KpiProtectedValue, KpiProtectedUnit) = SizeFormatter.Split(totalBytes);
        (KpiOnlineValue, KpiOnlineUnit) = SizeFormatter.Split(onlineBytes);
        SummaryText = $"{profiles.Count} job{(profiles.Count == 1 ? "" : "s")} · every folder can keep a local and an online copy.";
    }

    private async Task SaveJobAsync()
    {
        if (string.IsNullOrWhiteSpace(NewJobName) || string.IsNullOrWhiteSpace(NewJobSource))
        {
            _ws.Toasts.Show("Missing fields", "Enter a job name and source folder.", "warn");
            return;
        }
        var rec = new SyncProfileRecord(
            EditingProfileId ?? Guid.NewGuid().ToString("N"),
            NewJobName.Trim(),
            NewJobSource.Trim(),
            string.IsNullOrWhiteSpace(NewJobLocalTarget) ? null : NewJobLocalTarget.Trim(),
            NewJobUseCloud ? NewJobCloudProvider : null,
            NewJobUseCloud && !string.IsNullOrWhiteSpace(NewJobCloudSubfolder) ? NewJobCloudSubfolder.Trim().TrimStart('\\', '/') : null,
            NewJobSchedule,
            true,
            NewJobDeleteExtra,
            NewJobVerify);

        await _ws.StateStore.SaveSyncProfileAsync(rec);
        IsAddingJob = false;
        _ws.Toasts.Show("Backup job saved", rec.Name, "ok");
        await LoadAllAsync();
    }

    private async Task RunJobAsync(SyncProfileCardVm? vm)
    {
        if (vm is null) return;
        var p = vm.Record;
        if (!Directory.Exists(p.SourceFolder))
        {
            _ws.Toasts.Show("Source missing", p.SourceFolder, "error");
            return;
        }

        _syncCts?.Cancel();
        _syncCts = CancellationTokenSource.CreateLinkedTokenSource(_ws.Catalogue.LifetimeToken);
        var token = _syncCts.Token;

        IsLoading = true;
        _ws.Progress.Report(new OperationProgress("sync", AppPage.Sync, $"Syncing {p.Name}…", CancelAction: () => _syncCts?.Cancel()), force: true);
        try
        {
            if (!string.IsNullOrWhiteSpace(p.LocalTarget))
                await ExecuteSingleTargetAsync(p, p.LocalTarget, p.LocalTarget, "Done", token);

            if (!string.IsNullOrWhiteSpace(p.CloudProvider) && !string.IsNullOrWhiteSpace(p.CloudTarget))
            {
                var manual = await _ws.StateStore.LoadCloudLinksAsync();
                var client = CloudClientDetector.DetectAll(manual).FirstOrDefault(c => c.Provider == p.CloudProvider);
                if (client is { IsConnected: true, LocalFolder: not null })
                {
                    var dst = Path.Combine(client.LocalFolder, p.CloudTarget);
                    await ExecuteSingleTargetAsync(p, dst, client.DisplayName, "Uploaded", token);
                }
                else
                {
                    await _ws.StateStore.RecordSyncRunAsync(p.Id, p.Name, p.CloudProvider, 0, 0, "Client offline", "error");
                    _ws.Toasts.Show("Cloud client offline", $"{p.CloudProvider} local sync folder not found.", "warn");
                }
            }
            await _ws.RecordActivityAsync("sync", $"{p.Name} backed up",
                string.Join(" + ", new[] { p.LocalTarget, p.CloudProvider }.Where(x => !string.IsNullOrWhiteSpace(x))));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ws.Toasts.Show("Sync cancelled", p.Name, "warn");
        }
        finally
        {
            _syncCts?.Dispose();
            _syncCts = null;
            _ws.Progress.Complete("sync");
            IsLoading = false;
            await LoadAllAsync();
        }
    }

    private async Task ExecuteSingleTargetAsync(SyncProfileRecord p, string destination, string destLabel, string successWord, CancellationToken token)
    {
        try
        {
            Directory.CreateDirectory(destination);
            var plan = await _syncService.BuildPlanAsync(p.SourceFolder, destination, p.DeleteExtra, token);
            var deletes = plan.Items.Where(i => i.Action == SyncActionKind.DeleteExtra).ToList();
            var confirmDeleteExtra = false;
            var confirmPermanent = false;

            if (deletes.Count > 0)
            {
                string binReason = "Available";
                var dstHasBin = _ws.SafeDelete is not null
                    ? _ws.SafeDelete.IsRecycleBinAvailable(destination, out binReason)
                    : RecycleBinService.SupportsRecycleBin(destination);

                var previewItems = deletes
                    .Select(d => new SmartDiskHub.Desktop.Controls.DeletePreviewItem(
                        Path.GetFileName(d.DestinationPath),
                        d.DestinationPath,
                        d.Size,
                        IsFolder: false,
                        Category: "Extra in destination",
                        RecycleBinAvailable: dstHasBin,
                        RecycleBinReason: binReason,
                        InitialSelected: true))
                    .ToList();

                var warning = dstHasBin
                    ? null
                    : $"Destination '{destLabel}' has no Recycle Bin ({binReason}). Extra files will be permanently deleted and cannot be recovered.";

                var previewRes = _ws.DeletePreviewCallback?.Invoke(new SmartDiskHub.Desktop.Controls.DeletePreviewRequest(
                    $"Confirm extra file deletion ({destLabel})",
                    $"Sync to {destLabel} wants to delete {deletes.Count:N0} extra file(s) not present in source.",
                    previewItems,
                    AllowItemSelection: false,
                    RequiresPermanentConfirmation: !dstHasBin,
                    RecycleBinWarning: warning,
                    MaxDisplayedItems: 15,
                    ConfirmLabel: "Continue sync",
                    PermanentConfirmLabel: "Permanently delete & continue"))
                    ?? SmartDiskHub.Desktop.Controls.DeletePreviewResult.Cancelled;

                if (!previewRes.Confirmed || (!dstHasBin && !previewRes.PermanentConfirmed))
                    return;

                confirmDeleteExtra = true;
                confirmPermanent = previewRes.PermanentConfirmed;
            }

            var res = await _syncService.ExecutePlanAsync(plan, p.VerifyCopy, null, token, confirmPermanentDelete: confirmPermanent, confirmDeleteExtra: confirmDeleteExtra);
            var deletedPaths = res.SucceededDeletedPaths ?? [];
            if (res.RequiresPermanentConfirmation && !confirmPermanent)
            {
                var alreadyDeleted = deletedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var remainingDeletes = deletes.Where(d => !alreadyDeleted.Contains(d.DestinationPath)).ToList();
                var permPreview = _ws.DeletePreviewCallback?.Invoke(new SmartDiskHub.Desktop.Controls.DeletePreviewRequest(
                    $"Recycle Bin unavailable — Delete permanently on {destLabel}?",
                    $"One or more extra files on {destLabel} are on a volume without a Recycle Bin. This cannot be undone.",
                    remainingDeletes.Select(d => new SmartDiskHub.Desktop.Controls.DeletePreviewItem(
                        Path.GetFileName(d.DestinationPath), d.DestinationPath, d.Size, false, "Extra in destination", false, "Recycle Bin unavailable", true)).ToList(),
                    AllowItemSelection: false,
                    RequiresPermanentConfirmation: true,
                    MaxDisplayedItems: 15,
                    PermanentConfirmLabel: "Delete permanently"))
                    ?? SmartDiskHub.Desktop.Controls.DeletePreviewResult.Cancelled;

                if (permPreview.Confirmed && permPreview.PermanentConfirmed && remainingDeletes.Count > 0)
                {
                    var deleteOnlyPlan = new SyncPlan(remainingDeletes, 0, 0);
                    var permRes = await _syncService.ExecutePlanAsync(deleteOnlyPlan, p.VerifyCopy, null, token, confirmPermanentDelete: true, confirmDeleteExtra: true);
                    deletedPaths = deletedPaths.Concat(permRes.SucceededDeletedPaths ?? []).ToList();
                    res = new SyncExecutionResult(
                        res.Copied,
                        res.Updated,
                        deletedPaths.Count,
                        res.Failed + permRes.Failed,
                        res.BytesCopied,
                        permRes.Error ?? res.Error,
                        deletedPaths,
                        (res.FailedDeleteItems ?? []).Concat(permRes.FailedDeleteItems ?? []).ToList(),
                        (res.BlockedDeleteItems ?? []).Concat(permRes.BlockedDeleteItems ?? []).ToList(),
                        permRes.RequiresPermanentConfirmation);
                }
            }

            var blockedCount = res.BlockedDeleteItems?.Count ?? 0;
            var tone = res.Failed > 0 ? "error" : (blockedCount > 0 || res.RequiresPermanentConfirmation ? "warn" : "ok");
            var label = res.Failed > 0 ? $"{res.Failed} failed" : successWord;
            await _ws.StateStore.RecordSyncRunAsync(p.Id, p.Name, destLabel, res.Copied + res.Updated, res.BytesCopied, label, tone);
            var deletedNote = deletedPaths.Count > 0 ? $" · {deletedPaths.Count:N0} deleted" : "";
            var blockedNote = blockedCount > 0 ? $" · {blockedCount:N0} blocked" : "";
            _ws.Toasts.Show($"{p.Name} → {destLabel}", $"{res.Copied + res.Updated:N0} files · {SizeFormatter.Format(res.BytesCopied)}{deletedNote}{blockedNote}", tone);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            await _ws.StateStore.RecordSyncRunAsync(p.Id, p.Name, destLabel, 0, 0, "Failed", "error");
            _ws.Toasts.Show($"Sync failed ({destLabel})", ex.Message, "error");
        }
    }
}
