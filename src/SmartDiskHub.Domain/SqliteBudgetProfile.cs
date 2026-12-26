namespace SmartDiskHub.Domain;

/// <summary>
/// Shared SQLite connection pool, cache, temp_store, and mmap budget per Performance Mode.
/// </summary>
public sealed record SqliteBudgetProfile(
    string Mode,
    int CacheBudgetMb,
    int ReadPoolSize,
    bool TempStoreMemory,
    long MmapSizeBytes)
{
    public static SqliteBudgetProfile Low { get; } = new("Low", 8, 2, false, 0);
    public static SqliteBudgetProfile Balanced { get; } = new("Balanced", 32, 3, false, 64L * 1024 * 1024);
    public static SqliteBudgetProfile High { get; } = new("High", 128, 4, true, 256L * 1024 * 1024);

    /// <summary>Total connections sharing baseline budget: writer + pooled readers + 1 reserved interactive reader.</summary>
    public int TotalConnectionCount => ReadPoolSize + 2;

    /// <summary>Baseline PRAGMA cache_size (in KiB, positive number; pass negated to SQLite).</summary>
    public int PerConnectionCacheKb => Math.Max(1024, (CacheBudgetMb * 1024) / TotalConnectionCount);

    /// <summary>Temporary cache_size (KiB) the writer may borrow during bulk indexing (up to half of total budget).</summary>
    public int WriterBorrowCacheKb => Math.Max(PerConnectionCacheKb, (CacheBudgetMb * 1024) / 2);

    public string TempStorePragma => TempStoreMemory ? "MEMORY" : "FILE";

    public static SqliteBudgetProfile ForMode(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        "low" => Low,
        "high" => High,
        _ => Balanced
    };
}
