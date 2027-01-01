using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartDiskHub.Application;
using SmartDiskHub.Domain;
using SmartDiskHub.Infrastructure;

namespace SmartDiskHub.Desktop;

public sealed class DriveRowViewModel(DriveRow row, IReadOnlyDictionary<string, IndexedVolume> indexed)
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];
    public DriveRow Source => row;
    public BitmapImage? Artwork => null;
    public string Space => row.Disk.Volumes.Sum(v => v.Capacity) is var size && size > 0
        ? $"{Format(Math.Max(0, size - row.Disk.Volumes.Sum(v => v.FreeSpace)))} of {Format(size)}"
        : $"{Format(row.Disk.Capacity)} device";
    public string Title => row.Saved?.Name ?? row.Disk.Model;
    public bool Online => row.Online;
    public bool NeedsAttention => row.Online && row.Match.Kind == MatchKind.NeedsConfirmation;
    public string FreeSpaceLabel => row.Online ? Format(row.Disk.Volumes.Sum(v => v.FreeSpace)) + " available" : "Saved offline catalogue";
    public string UsedLabel => row.Online ? $"{UsedPercent:0}% used" : "Last observed usage";
    public bool CanBrowse => indexed.Count > 0 && row.Saved is not null;
    public string Availability => !row.Online ? "OFFLINE" : row.Match.Kind == MatchKind.NeedsConfirmation ? "CONFIRM IDENTITY" : "CONNECTED";
    public string Subtitle => $"{row.Disk.Connection} · {row.Disk.Model}";
    public string IdentityText => row.Match.Reason;
    public bool NeedsConfirmation => row.Online && row.Match.Kind == MatchKind.NeedsConfirmation;
    public bool CanIndex => row.Online && row.Saved is not null && row.Disk.Volumes.Any(v => Directory.Exists(v.MountPoint));
    public bool HasSavedDrive => row.Saved is not null;
    public string CapacityText => $"{Format(row.Disk.Capacity)} device capacity · " +
        (row.Online ? $"{Format(row.Disk.Volumes.Sum(v => v.FreeSpace))} available across readable volumes" : "Last observed capacity");
    public double UsedPercent => row.Disk.Volumes.Sum(v => v.Capacity) is var total && total > 0
        ? Math.Clamp(100.0 * (total - row.Disk.Volumes.Sum(v => v.FreeSpace)) / total, 0, 100) : 0;
    public string VolumesText => row.Disk.Volumes.Count == 0 ? "No readable, letter-mounted volumes reported." :
        string.Join(Environment.NewLine, row.Disk.Volumes.Select(VolumeText));
    public string IndexSummary => indexed.Count == 0 ? "No folder/file catalogue saved yet." :
        (indexed.Values.Any(volume => volume.IsPreview) ? "Includes a quick preview · " : "") +
        $"{indexed.Values.Sum(x => x.FileCount):N0} files · {indexed.Values.Sum(x => x.FolderCount):N0} folders · " +
        $"{indexed.Values.Sum(x => x.ExcludedCount):N0} excluded · {indexed.Values.Sum(x => x.FailedCount):N0} failed · " +
        $"{indexed.Values.Sum(x => x.PendingCount):N0} pending · indexed {indexed.Values.Max(x => x.IndexedAt).LocalDateTime:g}";

    private string VolumeText(VolumeSnapshot volume)
    {
        indexed.TryGetValue(CatalogueVolumeIdentity.From(volume), out var saved);
        return $"{volume.MountPoint}  {volume.Label} · {volume.FileSystem} · {Format(volume.Capacity)} · {Format(volume.FreeSpace)} free" +
            (row.Online ? string.Empty : " (last observed)") + (saved is null ? string.Empty : $" · {saved.EntryCount:N0} catalogued items");
    }

    public static string Format(long bytes)
    {
        double value = bytes;
        int index = 0;
        while (value >= 1000 && index < Units.Length - 1) { value /= 1000; index++; }
        return $"{value:0.#} {Units[index]}";
    }
}

public sealed record DriveFilterOption(Guid? Id, string Label) { public override string ToString() => Label; }

public sealed class DriveIndexProgress(Guid driveId, string driveName) : ObservableObject
{
    private double _percent;
    private bool _indeterminate = true;
    private string _remaining = "Waiting to index";
    public string DriveName { get; } = driveName;
    public Guid DriveId { get; } = driveId;
    public double Percent { get => _percent; set => SetProperty(ref _percent, value); }
    public bool IsIndeterminate { get => _indeterminate; set => SetProperty(ref _indeterminate, value); }
    public string Remaining { get => _remaining; set => SetProperty(ref _remaining, value); }
}

public sealed record IndexedVolumeOption(IndexedVolume Volume, string DriveName)
{
    public string Label => $"{DriveName} · {(string.IsNullOrWhiteSpace(Volume.Label) ? Volume.LastMountPoint : Volume.Label)} · {Volume.EntryCount:N0} items";
    public override string ToString() => Label;
}

public sealed class CatalogueResultViewModel(CatalogueResult source, bool online)
{
    public CatalogueResult Source => source;
    public string Name => source.Entry.Name;
    public string Kind => source.Entry.Kind switch
    {
        CatalogueItemKind.Folder => "Folder",
        CatalogueItemKind.Issue when IsCloudOnly => "Cloud only",
        CatalogueItemKind.Issue => "Skipped",
        _ => "File"
    };
    public string Size => source.Entry.Kind is CatalogueItemKind.Folder or CatalogueItemKind.Issue ? "—" : DriveRowViewModel.Format(source.Entry.Size);
    public string Drive => source.DriveName;
    public string Location => $"{source.LastMountPoint}{source.Entry.RelativePath.Replace('/', Path.DirectorySeparatorChar)}";
    public bool Online => online;
    public string Availability => online ? "ONLINE" : "OFFLINE CATALOGUE";
    public string Modified => source.Entry.ModifiedAt.LocalDateTime.ToString("g");
    public string Details => source.Entry.IssueDetail ?? string.Empty;
    public bool IsFolder => source.Entry.Kind == CatalogueItemKind.Folder;
    private bool IsCloudOnly => source.Entry.IssueDetail?.StartsWith("Cloud only:", StringComparison.Ordinal) == true;
}

public sealed class DuplicateFileRow(string name, string location, string volumeGuid, long modifiedTicks) : ObservableObject
{
    private bool _selected;
    public string Name { get; } = name;
    public string Location { get; } = location;
    public string VolumeGuid { get; } = volumeGuid;
    public long ModifiedTicks { get; } = modifiedTicks;
    public bool Selected { get => _selected; set => SetProperty(ref _selected, value); }
}

/// <summary>
/// Holds compact duplicate group header metadata in RAM and materializes member DuplicateFileRow
/// instances lazily only when expanded/selected (v4.4 Part 1 #9).
/// </summary>
public sealed class DuplicateGroupViewModel : ObservableObject
{
    private DuplicateGroup _source;
    private readonly IReadOnlyDictionary<(string, string), string> _displayMounts;
    private ObservableCollection<DuplicateFileRow>? _files;
    private int _fileCount;

    public DuplicateGroupViewModel(DuplicateGroup source, IReadOnlyDictionary<(string, string), string> displayMounts)
    {
        _source = source;
        _displayMounts = displayMounts;
        _fileCount = source.Files.Count;
        Name = source.Files.Count > 0 ? source.Files[0].Name : string.Empty;
        Hash = source.Files.Count > 0 ? source.Files[0].Sha256 : null;
    }

    public long Size => _source.Size;
    public string SizeText => DriveRowViewModel.Format(Size);
    public string Name { get; }
    public string? Hash { get; }
    public bool Verified => _source.Verified;
    public bool Cached => _source.Cached;
    public DuplicateMode Mode => _source.Mode;
    public IReadOnlyList<DuplicateFile> SourceFiles => _source.Files;
    public int FileCount => _files?.Count ?? _fileCount;
    public long ReclaimableBytes => Size * Math.Max(0, FileCount - 1);
    public string Confidence => _source.VerificationLabel + (_source.Cached ? " · cached" : "");
    public string Summary => $"{FileCount:N0} files · {SizeText} each · " + Confidence;

    public ObservableCollection<DuplicateFileRow> Files
    {
        get
        {
            if (_files is null) EnsureFilesLoaded();
            return _files!;
        }
    }

    public void EnsureFilesLoaded()
    {
        if (_files is not null) return;
        _files = new ObservableCollection<DuplicateFileRow>(_source.Files.Select(file =>
            new DuplicateFileRow(
                file.Name,
                Path.Combine(_displayMounts.GetValueOrDefault((file.DriveId, file.VolumeKey), file.MountPoint),
                    file.RelativePath.Replace('/', Path.DirectorySeparatorChar)),
                file.MountPoint,
                file.IndexedSeconds is long unixSec ? DateTimeOffset.FromUnixTimeSeconds(unixSec).UtcTicks : 0)));
    }

    public void ReleaseFiles()
    {
        if (_files is null) return;
        _fileCount = _files.Count;
        _files = null;
        OnPropertyChanged(nameof(Files));
    }

    internal void RemoveDeleted(HashSet<string> removedLocations)
    {
        if (_files is not null)
        {
            for (int i = _files.Count - 1; i >= 0; i--)
            {
                if (removedLocations.Contains(_files[i].Location))
                    _files.RemoveAt(i);
            }
            _fileCount = _files.Count;
        }
        else
        {
            _fileCount = Math.Max(0, _fileCount - removedLocations.Count);
        }
        var remaining = _source.Files.Where(f => !removedLocations.Contains(
            Path.Combine(_displayMounts.GetValueOrDefault((f.DriveId, f.VolumeKey), f.MountPoint),
                f.RelativePath.Replace('/', Path.DirectorySeparatorChar)))).ToArray();
        _source = _source with { Files = remaining };
        NotifyFilesChanged();
    }

    internal void NotifyFilesChanged()
    {
        OnPropertyChanged(nameof(FileCount));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(ReclaimableBytes));
    }
}

public sealed class DuplicateDriveOption(Guid id, string label, bool selected) : ObservableObject
{
    private bool _selected = selected;
    public Guid Id { get; } = id;
    public string Label { get; } = label;
    public bool Selected { get => _selected; set => SetProperty(ref _selected, value); }
}

public sealed record DuplicateModeOption(DuplicateMode Mode, string Label) { public override string ToString() => Label; }
public sealed record DuplicateSizeOption(string Label, long Bytes) { public override string ToString() => Label; }

public sealed class DriveHealthRow(DiskSnapshot disk, DriveHealthReading reading, DriveHealthBaseline? baseline = null)
{
    public DiskSnapshot Disk => disk;
    public DriveHealthReading Reading => reading;
    public BitmapImage? Artwork => null;
    public string Temperature => (reading.Nvme?.TemperatureCelsius ?? reading.Ata?.TemperatureCelsius ?? reading.TemperatureCelsius) is int c ? $"{c} °C" : "—";
    public string Endurance => reading.Nvme is { } nv ? $"{nv.PercentageUsed}%" : "—";
    public string Hours => reading.Nvme?.PowerOnHours.ToString("N0") ?? reading.Ata?.PowerOnHours.ToString("N0") ?? "—";
    public string Errors => reading.Nvme?.MediaErrors.ToString("N0") ?? "—";
    public string Name => disk.Model;
    public override string ToString() => Name;
    public string Device => disk.DevicePath;
    public string State => reading.State switch
    {
        DriveHealthState.Warning => "Warning",
        DriveHealthState.NoWarning => "No warning reported",
        _ => "Unavailable"
    };
    public string Source => reading.Source;
    public string Detail => reading.Detail;
    public string Warnings => reading.Nvme?.CriticalWarning.ToString() ?? "—";
    public double TemperatureLevel => Math.Clamp(reading.Nvme?.TemperatureCelsius ?? reading.Ata?.TemperatureCelsius ?? reading.TemperatureCelsius ?? 0, 0, 100);
    public string FirstReading => baseline == null ? "First reading" : $"First reading · {baseline.ObservedAt.LocalDateTime:g}";
    public record Metric(string Label, string First, string Latest);
    public IEnumerable<Metric> Comparison
    {
        get
        {
            var first = baseline?.Reading.Nvme;
            var last = reading.Nvme;
            static string Spare(NvmeHealthMetrics? n) => n == null ? "—" : $"{n.AvailableSpare}% (threshold {n.SpareThreshold}%)";
            yield return new("Temperature", first?.TemperatureCelsius is int c ? $"{c} °C" : "—", Temperature);
            yield return new("Endurance used", first == null ? "—" : $"{first.PercentageUsed}%", Endurance);
            yield return new("Power-on hours", first?.PowerOnHours.ToString("N0") ?? "—", Hours);
            yield return new("Media errors", first?.MediaErrors.ToString("N0") ?? "—", Errors);
            yield return new("Critical warnings", first?.CriticalWarning.ToString() ?? "—", Warnings);
            yield return new("Available spare", Spare(first), Spare(last));
            if (baseline != null && first == null) yield return new("Details", baseline.Reading.Detail, Detail);
        }
    }
}

public sealed class CopyQueueItem(string source, string? relativeSubpath = null) : ObservableObject
{
    private string _status = "Queued";
    private double _percent;
    public double Percent { get => _percent; internal set => SetProperty(ref _percent, value); }
    public string Name => RelativeSubpath ?? Path.GetFileName(Source);
    public string Source { get; } = source;
    public string? RelativeSubpath { get; } = relativeSubpath;
    public string Status { get => _status; internal set => SetProperty(ref _status, value); }
}

public sealed record FolderCompareModeOption(FolderCompareMode Mode, string Label, string Description)
{
    public override string ToString() => Label;
}

public sealed partial class FolderCompareItemViewModel : ObservableObject
{
    private bool _selected;
    public FolderCompareItem Source { get; }
    public bool Selected { get => _selected; set => SetProperty(ref _selected, value); }
    public FolderCompareMatchKind Kind => Source.Kind;
    public string DisplayName => Source.DisplayName;
    public string RelativePath => Source.RelativePathA ?? Source.RelativePathB ?? Source.DisplayName;
    public string RelativePathA => Source.RelativePathA ?? "—";
    public string RelativePathB => Source.RelativePathB ?? "—";
    public string? FullPathA => Source.FullPathA;
    public string? FullPathB => Source.FullPathB;
    public bool HasFileA => !string.IsNullOrWhiteSpace(Source.FullPathA);
    public bool HasFileB => !string.IsNullOrWhiteSpace(Source.FullPathB);
    public bool IsDuplicate => Source.Kind == FolderCompareMatchKind.Duplicate;
    public string StatusText => BadgeText;
    public string SizeAText => Source.SizeA is long a ? DriveRowViewModel.Format(a) : "—";
    public string SizeBText => Source.SizeB is long b ? DriveRowViewModel.Format(b) : "—";
    public string SizeText
    {
        get
        {
            if (Source.Kind == FolderCompareMatchKind.DifferentContent && Source.SizeA is long a && Source.SizeB is long b && a != b)
                return $"{DriveRowViewModel.Format(a)} vs {DriveRowViewModel.Format(b)}";
            return DriveRowViewModel.Format(Source.SizeA ?? Source.SizeB ?? 0);
        }
    }
    public string BadgeText => Source.Kind switch
    {
        FolderCompareMatchKind.Duplicate when Source.RenamedOrMoved => "Moved dup",
        FolderCompareMatchKind.Duplicate when Source.VerifiedContent => "Duplicate",
        FolderCompareMatchKind.Duplicate => "Match (size)",
        FolderCompareMatchKind.DifferentContent => "Different",
        FolderCompareMatchKind.OnlyInA => "Only in A",
        _ => "Only in B"
    };
    public string Subtitle => Source.Kind switch
    {
        FolderCompareMatchKind.Duplicate when Source.RenamedOrMoved => $"A: {Source.RelativePathA}   ↔   B: {Source.RelativePathB}  ·  SHA-256 verified",
        FolderCompareMatchKind.Duplicate when Source.VerifiedContent => $"{Source.RelativePathA}  ·  Identical content (SHA-256 verified)",
        FolderCompareMatchKind.Duplicate => $"{Source.RelativePathA}  ·  Same name & size (not content-verified)",
        FolderCompareMatchKind.DifferentContent => $"{Source.RelativePathA}  ·  Same path, different file content",
        FolderCompareMatchKind.OnlyInA => $"A: {Source.RelativePathA}",
        _ => $"B: {Source.RelativePathB}"
    };

    public FolderCompareItemViewModel(FolderCompareItem source) => Source = source;
}
