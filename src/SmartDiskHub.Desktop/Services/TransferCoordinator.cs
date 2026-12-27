using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Desktop.Stores;
using SmartDiskHub.Domain;
using SmartDiskHub.Infrastructure;

namespace SmartDiskHub.Desktop.Services;

/// <summary>
/// Focused singleton coordinator for file copy queues and transfer controls so transfers continue across page navigation.
/// </summary>
public sealed partial class TransferCoordinator : ObservableObject
{
    private readonly DriveCatalogueService _catalogue;
    private readonly WindowsCopyService _copyService;
    private readonly IMessenger _messenger;
    private readonly AppLogService? _log;
    private readonly OperationProgressService? _progress;
    private CancellationTokenSource? _cancellation;
    private ManualResetEventSlim? _gate;

    [ObservableProperty] private string _copySourcePath = "";
    [ObservableProperty] private string _copyDestinationFolder = "";
    [ObservableProperty] private bool _verifyCopy = true;
    [ObservableProperty] private string _copyConflictAction = "Ask every time";
    [ObservableProperty] private bool _copyRunning;
    [ObservableProperty] private bool _copyPaused;
    [ObservableProperty] private string _copyStatus = "Add files or folders and choose a destination.";
    [ObservableProperty] private string _copyProgressText = "";
    [ObservableProperty] private string _copyError = "";

    public bool HasCopyError => CopyError.Length > 0;
    public Func<string, string>? ResolveCopyConflict { get; set; }
    public ObservableCollection<CopyQueueItem> CopyQueue { get; } = [];

    public IAsyncRelayCommand CopyCommand { get; }
    public IRelayCommand PauseCopyCommand { get; }
    public IRelayCommand ResumeCopyCommand { get; }
    public IRelayCommand CancelCopyCommand { get; }
    public IRelayCommand ClearCopyCommand { get; }

    public TransferCoordinator(
        DriveCatalogueService catalogue,
        IMessenger messenger,
        AppLogService? log = null,
        OperationProgressService? progress = null,
        WindowsCopyService? copyService = null)
    {
        _catalogue = catalogue;
        _messenger = messenger;
        _log = log;
        _progress = progress;
        _copyService = copyService ?? new WindowsCopyService();

        CopyCommand = new AsyncRelayCommand(CopyAsync);
        PauseCopyCommand = new RelayCommand(PauseCopy);
        ResumeCopyCommand = new RelayCommand(ResumeCopy);
        CancelCopyCommand = new RelayCommand(() => _cancellation?.Cancel());
        ClearCopyCommand = new RelayCommand(ClearCopyQueue);
    }

    partial void OnCopyErrorChanged(string value) => OnPropertyChanged(nameof(HasCopyError));

    public bool AddCopySources(IEnumerable<string> sources)
    {
        if (CopyRunning) return false;
        CopyError = "";
        var valid = true;
        var added = 0;

        void QueueFile(string filePath, string? relativeSubpath)
        {
            var existing = CopyQueue.FirstOrDefault(x => x.Source.Equals(filePath, StringComparison.OrdinalIgnoreCase));
            if (existing is null) { CopyQueue.Add(new(filePath, relativeSubpath)); added++; }
            else if (existing.Status == "Cancelled" || existing.Status == "Skipped" || existing.Status.StartsWith("Failed:", StringComparison.Ordinal))
            {
                existing.Percent = 0;
                existing.Status = "Queued";
                added++;
            }
        }

        foreach (var source in sources.Where(x => !string.IsNullOrWhiteSpace(x)))
        {
            try
            {
                var path = Path.GetFullPath(source.Trim());
                if (Directory.Exists(path))
                {
                    var rootName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                    {
                        var rel = Path.Combine(rootName, Path.GetRelativePath(path, file));
                        QueueFile(file, rel);
                    }
                    continue;
                }
                if (!File.Exists(path)) throw new FileNotFoundException("Source file or folder does not exist or is unavailable.", path);
                QueueFile(path, null);
            }
            catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
            {
                CopyError = $"Source: {error.Message}";
                CopyStatus = CopyError;
                valid = false;
            }
        }

        if (valid && added > 0)
            CopyStatus = $"{CopyQueue.Count} source file{(CopyQueue.Count == 1 ? "" : "s")} ready to copy.";
        return valid;
    }

    private void ClearCopyQueue()
    {
        if (CopyRunning) return;
        CopyQueue.Clear();
        CopySourcePath = "";
        CopyProgressText = "";
        CopyError = "";
        CopyStatus = "Copy queue cleared.";
    }

    private void PauseCopy()
    {
        if (!CopyRunning || CopyPaused) return;
        _gate?.Reset();
        CopyPaused = true;
        CopyStatus = "Copy queue paused.";
    }

    private void ResumeCopy()
    {
        if (!CopyRunning || !CopyPaused) return;
        _gate?.Set();
        CopyPaused = false;
        CopyStatus = "Copy queue resumed.";
    }

    private async Task CopyAsync()
    {
        if (_catalogue.Busy || CopyRunning) return;
        CopyError = "";
        if (!string.IsNullOrWhiteSpace(CopySourcePath) && !AddCopySources([CopySourcePath])) return;
        var pending = CopyQueue.Where(x => x.Status == "Queued").ToArray();
        if (pending.Length == 0) { CopyError = "Add a source file to the queue first."; CopyStatus = CopyError; return; }

        string folder;
        try
        {
            if (string.IsNullOrWhiteSpace(CopyDestinationFolder)) throw new DirectoryNotFoundException("Choose a destination folder.");
            folder = Path.GetFullPath(CopyDestinationFolder.Trim());
            if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("Choose an available destination folder.");
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            CopyError = "Destination: " + error.Message;
            CopyStatus = CopyError;
            return;
        }

        var conflictAction = CopyConflictAction;
        var verify = VerifyCopy;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_catalogue.LifetimeToken);
        using var running = new ManualResetEventSlim(true);
        _cancellation = cancellation;
        _gate = running;
        var token = cancellation.Token;
        _catalogue.Busy = true;
        CopyRunning = true;
        CopyProgressText = "";
        int copied = 0, skipped = 0, failed = 0;

        try
        {
            using var operation = _catalogue.BeginOperation("Copy");
            foreach (var item in pending)
            {
                await Task.Run(() => running.Wait(token), token);
                var fileName = Path.GetFileName(item.Source);
                var action = conflictAction;
                try
                {
                    var destination = Path.Combine(folder, item.RelativeSubpath ?? fileName);
                    var destinationDir = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(destinationDir)) Directory.CreateDirectory(destinationDir);
                    if (string.Equals(item.Source, destination, StringComparison.OrdinalIgnoreCase) && action != "Keep both")
                        throw new IOException("The source is already in this folder. Choose another folder or select Keep both.");
                    if (Directory.Exists(destination))
                    {
                        if (action == "Keep both") destination = NextAvailablePath(destination);
                        else throw new IOException("A folder with this file name already exists at the destination.");
                    }
                    if (File.Exists(destination))
                    {
                        if (action == "Ask every time") action = ResolveCopyConflict?.Invoke(destination) ?? "Skip";
                        if (action == "Cancel queue") { cancellation.Cancel(); token.ThrowIfCancellationRequested(); }
                        if (action == "Skip") { item.Status = "Skipped"; skipped++; continue; }
                        if (action == "Keep both") destination = NextAvailablePath(destination);
                    }
                    var copyDestination = destination;
                    item.Status = verify ? "Copying and verifying" : "Copying";
                    CopyStatus = $"{copied + skipped + failed + 1:N0} / {pending.Length:N0} · {item.Name}";
                    var fileWatch = System.Diagnostics.Stopwatch.StartNew();
                    var progress = new Progress<CopyProgress>(p =>
                    {
                        if (CopyRunning && !CopyPaused && item.Status.StartsWith("Copying", StringComparison.Ordinal))
                        {
                            item.Percent = p.TotalBytes > 0 ? 100d * p.BytesCopied / p.TotalBytes : 0;
                            var sec = fileWatch.Elapsed.TotalSeconds;
                            var speed = sec > 0.25 && p.BytesCopied > 0 ? p.BytesCopied / sec : 0;
                            var eta = speed > 0 && p.TotalBytes > p.BytesCopied ? TimeSpan.FromSeconds((p.TotalBytes - p.BytesCopied) / speed) : (TimeSpan?)null;
                            var speedText = speed > 0 ? $" · {DriveRowViewModel.Format((long)speed)}/s" : "";
                            var etaText = eta is { } e ? $" · ~{DriveCatalogueService.FormatDuration(e)} left" : "";
                            CopyProgressText = $"{DriveRowViewModel.Format(p.BytesCopied)} / {DriveRowViewModel.Format(p.TotalBytes)}{speedText}{etaText}";
                            _progress?.Report(new OperationProgress("transfers", AppPage.Transfers, CopyStatus, item.Percent, item.Name,
                                speed > 0 ? $"{DriveRowViewModel.Format((long)speed)}/s" : null,
                                eta is { } e2 ? $"~{DriveCatalogueService.FormatDuration(e2)} left" : null,
                                CancelAction: () => _cancellation?.Cancel()));
                        }
                    });
                    var result = await Task.Run(() => _copyService.CopyFileAsync(item.Source, copyDestination, action == "Replace", verify, progress, running, token), token);
                    item.Percent = 100;
                    item.Status = result.Verified ? "Copied · SHA-256 verified" : "Copied";
                    copied++;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    if (item.Status != "Queued") item.Status = "Cancelled";
                    throw;
                }
                catch (Exception error)
                {
                    _log?.Error("CopyFile", error);
                    item.Status = "Failed: " + error.Message;
                    CopyError = $"{fileName}: {error.Message}";
                    failed++;
                }
            }
            CopyStatus = $"Queue finished · {copied} copied · {skipped} skipped · {failed} failed.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            CopyStatus = $"Queue cancelled · {copied} copied · remaining queued files can be started again.";
        }
        catch (Exception error)
        {
            _log?.Error("RunCopyQueue", error);
            CopyError = "Copy stopped: " + error.Message;
            CopyStatus = CopyError;
        }
        finally
        {
            _progress?.Complete("transfers");
            CopyPaused = false;
            CopyRunning = false;
            _catalogue.Busy = false;
            _cancellation = null;
            _gate = null;
            _messenger.Send(new TransfersUpdatedMessage());
        }
    }

    private static string NextAvailablePath(string destination)
    {
        var folder = Path.GetDirectoryName(destination)!;
        var name = Path.GetFileNameWithoutExtension(destination);
        var extension = Path.GetExtension(destination);
        for (int i = 2; i <= 100_000; i++)
        {
            var path = Path.Combine(folder, $"{name} ({i}){extension}");
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
        }
        throw new IOException("Could not find an available filename for copying.");
    }
}
