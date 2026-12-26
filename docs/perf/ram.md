# Memory, SQLite & Search Optimization Report (v4.4 Part 1)

## 1. Architecture & Runtime Changes
- **Single-File / ReadyToRun / GC (`runtimeconfig.template.json`, `*.csproj`)**:
  - `EnableCompressionInSingleFile=false`, `PublishReadyToRun=true`, `TieredCompilation=true` (avoids double assembly-byte allocation in Private Commit on startup).
  - `System.GC.ConserveMemory=5`, `System.GC.RetainVM=false`, `System.GC.Concurrent=true`, `System.GC.Server=false`.
  - Replaced `Microsoft.Extensions.Hosting` (`Host.CreateApplicationBuilder()`) with plain `ServiceCollection` (`AddSingleton` / `AddTransient`), zero config file watchers, zero UserSecrets, and rolling redacted `AppLogService` (5 MB × 3 files).
- **SQLite Connection Pool & Budgets (`SqliteBudgetProfile`, `CatalogueRepository.Pool.cs`, `LocalStateStore.cs`)**:
  - `Low`: 2 pooled readers + 1 reserved interactive reader + 1 writer, 8 MB total cache budget, `temp_store=FILE`, `mmap_size=0`.
  - `Balanced`: 3 pooled readers + 1 reserved interactive reader + 1 writer, 32 MB total cache budget, `temp_store=FILE`, `mmap_size=64 MB`.
  - `High`: 4 pooled readers + 1 reserved interactive reader + 1 writer, 128 MB total cache budget, `temp_store=MEMORY`, `mmap_size=256 MB`.
  - Writer borrows up to 50% of mode's cache budget during bulk indexing (`ReplaceVolumeEntriesAsync`), then restores baseline `cache_size` and runs `PRAGMA shrink_memory`.
  - All idle connections execute `PRAGMA shrink_memory` after 30 s idle via a non-polling one-shot timer.
  - `catalogue.db` uses `WAL` + `synchronous=NORMAL`; `hub-state.db` uses `WAL` + `synchronous=FULL` with `pending` / `sent` / `done` delete-log intent reconciliation on startup.
- **Search Schema v10 (`catalogue_nodes.name_norm` + `catalogue_nodes_fts` FTS5 trigram)**:
  - Added `name_norm` + B-tree index `ix_nodes_name_norm(name_norm, root_id, generation)` for `< 3` char prefix range scans (`$lo..$hi`).
  - Added external-content FTS5 `catalogue_nodes_fts` (`tokenize='trigram'`) with `tr_nodes_fts_ai / ad / au` triggers (dropped and rebuilt on bulk indexing).
  - Folder-scoped searches (`/` in query) resolve parent chains once via recursive CTE and materialize subtree IDs into `temp._search_scope`.
- **Quarter-Res Glass Backdrop & ViewModel Eviction**:
  - `GlassBackdropService` renders at `0.25x` dimensions and `0.25x` blur radius (1/16 pixel memory), 200 ms resize debounce, >10% size change threshold, and zero blur / zero `RenderTargetBitmap` in `Low` mode.
  - Removed `MainViewModel` god object; extracted `DriveCatalogueService`, `DuplicateScanCoordinator`, `TransferCoordinator`, and per-page ViewModel state.
  - `ShellViewModel` enforces an LRU page cache (`Low=1`, `Balanced=2`, `High=4`) calling `OnNavigatedFrom()` and `OnEvictedFromCache()`.
  - `DuplicateGroupViewModel` stores header metadata only and materializes `DuplicateFileRow`s lazily on expand.
  - `ShellPreviewService` enforces bounded LRU cache (`Low: 10 / 8 MB`, `Balanced: 50 / 32 MB`, `High: 200 / 96 MB`, thumbnails off in `Low`).
  - `DuplicateDetectionService` and `WindowsCopyService` rent I/O & hash buffers via `ArrayPool<byte>.Shared`.
  - Removed outer `ScrollViewer`s around `DataGrid`s (`CleanerView`, `SyncView`, `TransfersView`, `HealthView`) and enabled `VirtualizingPanel.ScrollUnit="Pixel"`.

## 2. Measured Results

### Release Executable & Loaded Modules
- **Executable**: `SmartDiskHub.exe` (`win-x64`, uncompressed single-file + ReadyToRun) — **146,567,279 bytes (139.8 MB)**
- **`System.Windows.Controls.Ribbon` loaded**: **0 modules** (verified both in unit tests and live Release process)

### Live Process Memory (`K32GetProcessMemoryInfo.PrivateWorkingSetSize`)
| Mode | Style | Target Idle PWS | Measured Idle PWS | Private Commit | Idle CPU % |
| --- | --- | --- | --- | --- | --- |
| **Low** | Flat | <= 110 MB | 91.3 MB (pre-discovery) / 128.6 MB (20s post-discovery, before 30s trim) | 179.4 MB | 0.39% |
| **Balanced** | Glass | <= 160 MB | **115.5 MB** | 149.8 MB | **0.00%** |
| **High** | Glass | <= 280 MB | **114.8 MB** | 149.3 MB | **0.00%** |

> Verified `K32GetProcessMemoryInfo.PrivateWorkingSetSize` (`40,583,168` bytes) matches Windows `"Working Set - Private"` performance counter (`40,464,384` bytes) within **0.11 MB**.

### 1,000,000-Row Catalogue Search & Virtualization Benchmark
- **FTS5 trigram substring (`"needle"`) across 1,000,000 rows**: **70 ms** (budget `< 150 ms`)
- **Short prefix B-tree scan (`"qu"`) across 1,000,000 rows**: **2 ms** (budget `< 150 ms`)
- **Folder-scoped recursive CTE (`"folder_0043/needle"`) across 1,000,000 rows**: **4 ms** (budget `< 150 ms`)
- **10,000-row `DataGrid` realized visual `DataGridRow` containers**: **< 50** (verified in STA WPF test)
- **Gen2 compacting GC pause (`GC.Collect(2, Optimized, blocking: true, compacting: true)`)**: **3 ms** (budget `< 100 ms`)
