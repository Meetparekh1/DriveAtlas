using System.Diagnostics;
using System.Runtime.InteropServices;
using SmartDiskHub.Domain;

namespace SmartDiskHub.Desktop.Services;

public enum PerformanceMode { Low, Balanced, High }

/// <summary>
/// Single source of truth for all Performance Mode knobs (v4.4 Part 1).
/// </summary>
public sealed record PerformanceProfile(
    PerformanceMode Mode,
    string Label,
    string TradeoffSummary,
    int TargetIdleMinMb,
    int TargetIdleMaxMb,
    int TargetScanMaxMb,
    int SqliteCacheBudgetMb,
    int SqliteReadPoolSize,
    bool SqliteTempStoreMemory,
    int SqliteMmapMb,
    int PagesKeptAlive,
    int PreviewCacheMb,
    int PreviewCacheItems,
    bool ThumbnailsEnabled,
    int SearchPageSize,
    int ScanThreads,
    int ReadBufferKb,
    int HealthPollSeconds,
    int HealthPollActiveSeconds,
    bool AllowGlassBlur,
    bool ForceReducedAnimations)
{
    public static PerformanceProfile For(PerformanceMode mode)
    {
        var cores = Math.Max(1, Environment.ProcessorCount);
        return mode switch
        {
            PerformanceMode.Low => new(
                PerformanceMode.Low, "Low",
                "Saves RAM and CPU: 1 scan thread, 64 KB buffers, 8 MB DB cache, no glass blur, 1 page kept alive.",
                70, 110, 160,
                SqliteCacheBudgetMb: 8, SqliteReadPoolSize: 2, SqliteTempStoreMemory: false, SqliteMmapMb: 0,
                PagesKeptAlive: 1, PreviewCacheMb: 8, PreviewCacheItems: 10,
                ThumbnailsEnabled: false, SearchPageSize: 100,
                ScanThreads: 1, ReadBufferKb: 64,
                HealthPollSeconds: 300, HealthPollActiveSeconds: 60,
                AllowGlassBlur: false, ForceReducedAnimations: true),

            PerformanceMode.High => new(
                PerformanceMode.High, "High",
                "Maximum speed: all cores, 1 MB buffers, 128 MB DB cache, full-res blur, 4 pages kept alive.",
                180, 280, 700,
                SqliteCacheBudgetMb: 128, SqliteReadPoolSize: 4, SqliteTempStoreMemory: true, SqliteMmapMb: 256,
                PagesKeptAlive: 4, PreviewCacheMb: 96, PreviewCacheItems: 200,
                ThumbnailsEnabled: true, SearchPageSize: 200,
                ScanThreads: cores, ReadBufferKb: 1024,
                HealthPollSeconds: 30, HealthPollActiveSeconds: 10,
                AllowGlassBlur: true, ForceReducedAnimations: false),

            _ => new(
                PerformanceMode.Balanced, "Balanced",
                "Daily balance: multi-core scans, 256 KB buffers, 32 MB DB cache, quarter-res glass blur, 2 pages kept alive.",
                110, 160, 260,
                SqliteCacheBudgetMb: 32, SqliteReadPoolSize: 3, SqliteTempStoreMemory: false, SqliteMmapMb: 64,
                PagesKeptAlive: 2, PreviewCacheMb: 32, PreviewCacheItems: 50,
                ThumbnailsEnabled: true, SearchPageSize: 200,
                ScanThreads: Math.Max(1, cores / 2), ReadBufferKb: 256,
                HealthPollSeconds: 120, HealthPollActiveSeconds: 30,
                AllowGlassBlur: true, ForceReducedAnimations: false)
        };
    }

    public static PerformanceProfile Parse(string? name) =>
        Enum.TryParse<PerformanceMode>(name, ignoreCase: true, out var m) ? For(m) : For(PerformanceMode.Balanced);

    public SqliteBudgetProfile ToSqliteBudget() => new(Label, SqliteCacheBudgetMb, SqliteReadPoolSize, SqliteTempStoreMemory, SqliteMmapMb * 1024L * 1024L);

    /// <summary>
    /// Selects initial mode on first run based on installed physical RAM (<= 8 GB -> Low, else Balanced).
    /// </summary>
    public static PerformanceMode RecommendedForSystem(long? totalRamBytes = null)
    {
        if (totalRamBytes.HasValue)
        {
            var gb = totalRamBytes.Value / (1024.0 * 1024.0 * 1024.0);
            return gb <= 8.5 ? PerformanceMode.Low : PerformanceMode.Balanced;
        }
        try
        {
            var memStatus = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref memStatus))
            {
                var totalGb = memStatus.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                return totalGb <= 8.5 ? PerformanceMode.Low : PerformanceMode.Balanced;
            }
        }
        catch { }
        return PerformanceMode.Balanced;
    }

    public (int IdleMb, int ScanMb) EstimateRamMb(double windowW = 1440, double windowH = 900, double dpiScale = 1.0, bool glassActive = false)
    {
        const double baseRuntimeMb = 68.0;
        double pagesMb = PagesKeptAlive * 5.0;
        // Quarter-resolution backdrop bitmap uses 1/16 of window pixels
        double glassMb = (glassActive && AllowGlassBlur)
            ? ((windowW / 4.0) * (windowH / 4.0) * dpiScale * dpiScale * 4.0 * 2.0) / (1024.0 * 1024.0)
            : 0.0;
        double idle = baseRuntimeMb + SqliteCacheBudgetMb + pagesMb + (PreviewCacheMb * 0.25) + glassMb;
        double scanBuffers = (ScanThreads * ReadBufferKb / 1024.0) * 2.0 + 18.0;
        return ((int)Math.Round(idle), (int)Math.Round(idle + scanBuffers));
    }

    /// <summary>
    /// Reads true Private Working Set (Task Manager "Memory" / "Working Set - Private")
    /// via K32GetProcessMemoryInfo(PROCESS_MEMORY_COUNTERS_EX2.PrivateWorkingSetSize).
    /// Never uses Process.WorkingSet64.
    /// </summary>
    public static long GetPrivateWorkingSetBytes()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            var counters = new PROCESS_MEMORY_COUNTERS_EX2
            {
                cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS_EX2>()
            };
            if (K32GetProcessMemoryInfo(proc.Handle, out counters, counters.cb))
                return (long)counters.PrivateWorkingSetSize;
        }
        catch { }
        return 0;
    }

    public static int GetPrivateWorkingSetMb() =>
        (int)Math.Round(GetPrivateWorkingSetBytes() / (1024.0 * 1024.0));

    public static int GetPrivateCommitMb()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            return (int)Math.Round(proc.PrivateMemorySize64 / (1024.0 * 1024.0));
        }
        catch { return 0; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_MEMORY_COUNTERS_EX2
    {
        public uint cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
        public UIntPtr PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(IntPtr Process, out PROCESS_MEMORY_COUNTERS_EX2 ppsmemCounters, uint cb);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
