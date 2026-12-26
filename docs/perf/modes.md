# Smart Disk HUB — Performance Modes (`docs/perf/modes.md`)

All modes are defined in a single `PerformanceProfile` record (`src/SmartDiskHub.Desktop/Services/PerformanceProfile.cs`).

| Knob | Low | Balanced (default) | High |
|---|---|---|---|
| Target RAM (idle) | 100–150 MB | 150–250 MB | 250–400 MB |
| Target RAM (scanning) | ≤ 200 MB | ≤ 350 MB | ≤ 700 MB |
| SQLite `cache_size` | 4 MB | 16 MB | 64 MB |
| SQLite `mmap_size` | 0 MB | 64 MB | 256 MB |
| Pages kept alive | 1 | 2 | All visited |
| Preview cache | 12 MB / 30 items | 48 MB / 150 items | 160 MB / 500 items |
| Thumbnails | Off (type tiles) | Visible rows | Visible + prefetch |
| Search page size | 100 rows | 200 rows | 500 rows |
| Scan threads | 1 | `cores / 2` | `cores - 1` |
| Read buffer / thread | 1 MB | 4 MB | 8 MB |
| Health / temp polling | 5 min (60 s active) | 2 min (30 s active) | 30 s (10 s active) |
| Glass blur | Solid fallback | Cached blur | Cached blur (full res) |
| Animations | Reduced | Full | Full |
| GC conserve memory | Enabled (restart) | Standard | Standard |

Live estimates are computed dynamically in `PerformanceProfile.EstimateRamMb(...)` and displayed alongside `Process.PrivateMemorySize64` in **Settings → Performance mode**.
