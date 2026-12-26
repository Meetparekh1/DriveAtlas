using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Desktop.Stores;

namespace SmartDiskHub.Desktop.Services;

public sealed record DriveScopeOption(Guid? DriveId, string? VolumeKey, string? MountPoint, string Label, bool Online, bool IsAll = false)
{
    public override string ToString() => Label;
}

public interface IDriveScope
{
    DriveScopeOption Current { get; }
    IReadOnlyList<DriveScopeOption> Options { get; }
    void SetOptions(IReadOnlyList<DriveScopeOption> options);
    void Select(DriveScopeOption option);
    void EnsureSingleDriveSelected();
}

public sealed class DriveScopeService(IMessenger messenger) : IDriveScope
{
    private readonly List<DriveScopeOption> _options = [new(null, null, null, "All drives", true, true)];

    public DriveScopeOption Current { get; private set; } = new(null, null, null, "All drives", true, true);
    public IReadOnlyList<DriveScopeOption> Options => _options;

    public void SetOptions(IReadOnlyList<DriveScopeOption> options)
    {
        var previousId = Current.DriveId;
        var previousMount = Current.MountPoint;
        _options.Clear();
        _options.Add(new(null, null, null, "All drives", true, true));
        foreach (var opt in options) _options.Add(opt);

        var match = _options.FirstOrDefault(o =>
            (!o.IsAll && o.DriveId == previousId && string.Equals(o.MountPoint, previousMount, StringComparison.OrdinalIgnoreCase)));
        Current = match ?? _options[0];
        messenger.Send(new DriveScopeChangedMessage(Current.DriveId, Current.MountPoint, Current.Label));
    }

    public void Select(DriveScopeOption option)
    {
        if (Equals(Current, option)) return;
        Current = option;
        messenger.Send(new DriveScopeChangedMessage(option.DriveId, option.MountPoint, option.Label));
    }

    public void EnsureSingleDriveSelected()
    {
        if (!Current.IsAll) return;
        var primary = _options.FirstOrDefault(o => !o.IsAll && o.Online) ?? _options.FirstOrDefault(o => !o.IsAll);
        if (primary is not null) Select(primary);
    }
}
