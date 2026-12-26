# Smart Disk HUB v4.4-beta — Changes Summary

## Part 1: RAM Optimization, SQLite FTS5 & Virtualization
- Replaced `Host.CreateApplicationBuilder()` with plain `ServiceCollection` and added rolling 5 MB × 3 `AppLogService` with path redaction.
- Added shared `SqliteBudgetProfile` (`Low` 8 MB, `Balanced` 32 MB, `High` 128 MB) with reserved interactive reader and 50% index-job writer cache borrowing + `PRAGMA shrink_memory`.
- Implemented SQLite schema v10 (`name_norm`, FTS5 trigram `catalogue_nodes_fts`, materialized folder-scope CTE).
- Eliminated monolithic `MainViewModel` into focused page ViewModels + `AppWorkspace` + `ShellViewModel` LRU page cache (`1/2/4`), and removed outer `ScrollViewer`s around `DataGrid`s.
- Verified live Release RAM measurements in `docs/perf/ram.md`.

## Part 2: UI Fixes, Sidebar Rail, Snap Layouts & Contrast
- Collapsed 64 px icon rail with 3 px accent bar and 300 ms tooltips, Windows 11 Snap Layouts (`HTMAXBUTTON`), `WM_GETMINMAXINFO` work-area maximize, responsive `WrapPanel`s at 960 px, and automated WCAG 4.5:1 `ContrastEnforcementService` (`docs/layout-check/` 176 PNGs).

## Part 3: Settings → Appearance
- Background Default/Solid/Image (20 MB / 12000 px / 100 MP header check, WebP probe, EXIF 274 orientation, monitor-aware decode, `%LocalAppData%\SmartDiskHub\backgrounds\` cleanup), Dim 0–80%, Blur 0–40 px, Card Opacity 40–90%, Reset appearance, `FollowWindows`/`On`/`Off` Reduce transparency + `WM_SETTINGCHANGE`.

## Part 4: Unified ProgressStrip
- Added `OperationProgressService`, `ProgressStrip` control, `TaskbarItemInfo`, 63-char Tray tooltip, nav badges, and wired across all tools (`DriveCatalogueService`, `DuplicateScanCoordinator`, `TransferCoordinator`, `SearchViewModel`, `CompareViewModel`, `CleanerViewModel`, `AnalyzerViewModel`, `SyncViewModel`).

## Part 5: Duplicate Finder Modes & Recycle Bin Restore
- Implemented `Instant`, `Quick` (4K+4K), `Balanced` (16×64K, default), and `Exact` (full SHA-256) modes.
- Added `WindowsStorageTopology` (`StorageDeviceSeekPenaltyProperty` + `STORAGE_BUS_TYPE != BusTypeUsb`) for safe parallel reader counts.
- Added SQLite `duplicate_hash_cache` keyed by `(volume_serial, file_id)` on NTFS/ReFS and `(volume_serial, relative_path)` on FAT32/exFAT.
- Enforced non-negotiable delete safety: only full-SHA-256 verified groups can delete; kept copy is re-hashed once before group delete; each target's size and last-write time are re-checked before Recycle Bin send.
- Upgraded `RecycleBinService` to COM `IFileOperation` (`FOFX_RECYCLEONDELETE | FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT`), added `SupportsRecycleBin` volume detection, and exact Shell Recycle Bin restore (`System.Recycle.DeletedFrom`, `System.FileName`, `System.Recycle.DateDeleted` ±5 s UTC, `"undelete"` verb).

## Part 6: Beta Readiness (`0.9.0-beta.1`)
- Bumped `Directory.Build.props` to `0.9.0-beta.1`, updated window title to `Smart Disk HUB Beta`, wired `AppDomain`/`Dispatcher`/`TaskScheduler` global handlers with crash dialog, `StartupRecoveryService` (`running.lock` + `PRAGMA quick_check` / `integrity_check` + `hub-state.db` backup), `DiagnosticReportService` (redacted desktop `.zip` + GitHub feedback URL), `CheckForUpdates` toggle, and `docs/beta/` (`TEST-MATRIX.md`, `RELEASE-NOTES.md`, `KNOWN-ISSUES.md`).
- **Not packaged in this environment**: Velopack/MSIX installer bundle and Authenticode code-signing (no EV/OV/Azure Trusted Signing certificate configured in this workspace; binary is self-contained single-file `win-x64` and noted as unsigned in `RELEASE-NOTES.md`).
