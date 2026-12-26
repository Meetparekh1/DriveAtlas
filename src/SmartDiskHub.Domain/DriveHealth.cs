namespace SmartDiskHub.Domain;

public enum DriveHealthState { Unavailable, NoWarning, Warning }

public sealed record NvmeHealthMetrics(byte CriticalWarning, int? TemperatureCelsius, byte AvailableSpare,
    byte SpareThreshold, byte PercentageUsed, UInt128 PowerOnHours, UInt128 MediaErrors);

public sealed record DriveHealthReading(DriveHealthState State, string Source, string Detail,
    NvmeHealthMetrics? Nvme = null);

public sealed record DriveHealthBaseline(DateTimeOffset ObservedAt,DriveHealthReading Reading);
