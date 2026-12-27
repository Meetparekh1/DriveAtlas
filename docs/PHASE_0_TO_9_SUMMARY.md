# SmartDiskHub — Phase 0 to Phase 9 Complete Summary & Changelog

**Date:** 2026-12-27  
**Solution:** `SmartDiskHub.sln` (`Domain`, `Application`, `Infrastructure`, `Desktop`, `Tests`)  
**Final Build Status:** `0 Warning(s), 0 Error(s)`  
**Automated Test Suite:** `221/221` passed (`SmartDiskHub.Tests`)

---

## Core Goals (Priority Order)
1. **No accidental data loss.** Deletion must be recoverable by default; never claim an item was deleted when it was not.
2. **Low unnecessary disk reads & writes** (SSD/HDD health) without slowing the app noticeably.
3. **No crashes;** changes are easy to roll back (feature flags) and extend.

---

## Feature Flags & Current Defaults (`config/feature-flags.json`)

All flags default to `false` for safe rollout/rollback until Phase 9.3 manual hardware testing is signed off:

| Flag | Default | Purpose |
| :--- | :--- | :--- |
| `SafeDeleteService` | `false` | Routes Cleaner, Compare, Sync, and Duplicates deletes through `ISafeDeleteService` with Recycle Bin enforcement. |
| `ScaledVacuum` | `false` | Runs full SQLite `VACUUM` only when both freelist size (`>= 50 MB`) and ratio (`>= 25%`) thresholds are met. |
| `BatchedDeleteLog` | `false` | Logs all `SucceededPaths` in a single atomic transaction instead of per-item inserts. |
| `SinglePassVerifiedCopy` | `false` | Single-pass streaming SHA-256 copy with unbuffered readback verification and temp-file journaling. |
| `HashingIoCap` | `false` | Enables optional read-speed cap during duplicate full-file hashing (`150 MiB/s` SSD / `50 MiB/s` HDD). |
| `StartupRecoveryFirst` | `false` | Runs DB integrity checks before opening `CatalogueRepository` / `LocalStateStore` with a lightweight splash window. |

External config files (`config/feature-flags.json`, `config/safety-rules.json`) use `CopyToOutputDirectory=PreserveNewest`, `CopyToPublishDirectory=PreserveNewest`, and `ExcludeFromSingleFile=true` so they always sit beside `SmartDiskHub.exe`.

---

## Phase-by-Phase Summary of Changes

### Phase 0 — Baseline, Feature Flags & Migration Framework
- Mapped prompt names to actual repo files in `docs/baseline.md`.
- Added `FeatureFlags` (`src/SmartDiskHub.Domain/FeatureFlags.cs`) backed by `config/feature-flags.json` with safe fallback & warning when missing/corrupt.
- Added `DatabaseMigrationRunner` (`src/SmartDiskHub.Infrastructure/DatabaseMigrationRunner.cs`) supporting transactional numbered migrations, `schema_version` table, pre-migration backups (including `-wal` and `-shm` sidecars), and `DatabaseVersionTooNewException` refusal for newer DB schemas.
- Added `Phase0HardeningTests.cs`.

### Phase 1 — Centralized Path Safety Guard (`config/safety-rules.json`)
- Added `IPathSafetyGuard`, `PathSafetyGuard`, and `SafetyRulesConfig` under `src/SmartDiskHub.Domain/Safety/`.
- Moved protected folders, system extensions, scan-excluded extensions (`.pak`), personal folders, UNC protected share prefixes, and auto-cleaner user allow-lists into `config/safety-rules.json`.
- Missing, corrupt, or invalid config **fails closed** (blocks all deletion scopes).
- Blocks relative paths, `\\.\` device paths, UNC protected shares, drive roots, system folders, system extensions in `AutoCleaner`, and personal folders (`Documents`, `Desktop`, `Pictures`, `OneDrive`, `.ssh`, `.git`, `.gnupg`, etc.).
- Supports explicit 4-condition extension exception for user-confirmed non-cleaner scopes.
- Reparse points (junctions/symlinks) are skipped during scan, blocked in `AutoCleaner`, and target-checked even for user-confirmed link deletion.
- Converted `SystemFileFilter` into a config-backed facade.
- Added `Phase1SafetyGuardTests.cs`.

### Phase 2 — Safe Delete Service & Recycle Bin Enforcement
- Added `ISafeDeleteService` (`src/SmartDiskHub.Application/ISafeDeleteService.cs`), `WindowsSafeDeleteService`, and `WindowsRecycleBinProbe` (`src/SmartDiskHub.Infrastructure/SafeDelete/`).
- Checks UNC paths, `DriveType`, filesystem (`NTFS`/`ReFS`), `NoRecycleFiles` policies, and per-volume `NukeOnDelete` without calling `SHQueryRecycleBin`.
- Uses COM `IFileOperation` + `FOF_WANTNUKEWARNING` + `IFileOperationProgressSink.PreDeleteItem` (`TSF_DELETE_RECYCLE_IF_POSSIBLE` check) to block silent permanent deletion.
- Handles all five `COPYENGINE_E_RECYCLE_*` HRESULT codes as Recycle Bin unavailable.
- Handles >260-char paths via O(1) same-volume staging rename so Windows Shell genuinely recycles them; restores original path on any failure.
- Wired `StorageCleanerService`, `FolderComparisonService`, `FolderSyncService`, and `DuplicateScanCoordinator` to route deletes exclusively through `ISafeDeleteService` when `SafeDeleteService` flag is enabled (no silent fallback if DI is missing).
- Extended delete result records with `SucceededPaths`, `FailedItems`, `BlockedItems`, and `RequiresPermanentConfirmation`.
- Added `Phase2SafeDeleteTests.cs`.

### Phase 3 — Delete Preview Dialog, Cleaner Safety & Sync Confirmation
- Added shared modal `DeletePreviewDialog` (`src/SmartDiskHub.Desktop/Controls/DeletePreviewDialog.xaml(.cs)`) invoked via `AppWorkspace.DeletePreviewCallback`.
- Cleaner enforces 24-hour default minimum file age (`CleanerScanOptions.EffectiveMinimumFileAge`), skips open/locked files and `~$` Office lock files, separates `.bak`/`.old` into a review category unchecked by default, and leaves empty folders unchecked by default.
- `FolderSyncService.ExecutePlanAsync` requires explicit `confirmDeleteExtra: true` before deleting extra destination files; preview truncates display at 15 items with Recycle Bin warnings.
- Disabled Sync schedule UI (`"Manual only (auto-schedule coming soon)"`) while preserving persisted schedule values.
- Wired `DuplicatesViewModel` rules (`RuleSkipSystem`, `RuleKeepNewest`).
- Added `Phase3PreviewAndHardeningTests.cs`.

### Phase 4 — Low Disk-Write Storage & State Store Optimization
- Switched `LocalStateStore` (`hub-state.db`) to `PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY;` in WAL mode (reduced SSD/HDD fsyncs; Recycle Bin remains primary recovery mechanism).
- Added atomic `LocalStateStore.LogDeletedBatchAsync(IEnumerable<DeletionLogEntry>)` (rolls back entire batch on mid-batch error; removed legacy `.Take(200)` truncation).
- Added `CatalogueRepository.OptimizeStorageWithResultAsync` gated on `ScaledVacuum`: runs full `VACUUM` only when both byte (`50 MB`) and ratio (`25%`) thresholds are met; otherwise runs `PRAGMA optimize;`, `PRAGMA wal_checkpoint(PASSIVE);`, and incremental vacuum when mode `2`.
- Added `LocalStateStore.PruneDeletedLogAsync(maxAgeDays: 90, maxRows: 10_000)` invoked at startup.
- Throttled `TrayService` temperature history writes (`|delta| >= 2°C` **and** `>= 30 min`).
- Added in-memory `SettingsStore` with 500 ms debounced atomic disk save (`File.Replace` with `.tmp`/`.bak`).
- Added `Phase4StorageAndStateTests.cs`.

### Phase 5 — Single-Pass Verified Copy & Temp File Journal
- Added `ITempFileJournal` (`src/SmartDiskHub.Application/Contracts.cs`) implemented by `LocalStateStore` (`temp_file_journal` table, `hub-state.db` schema migration v2).
- `SinglePassVerifiedCopy` streams source once with a pooled 512 KB buffer into `.~sdh_tmp-<guid>`, computes incremental SHA-256, flushes with `FlushFileBuffers`, and verifies via unbuffered sector-aligned `FILE_FLAG_NO_BUFFERING` readback (no `unsafe`).
- Preserves `CreationTimeUtc`, `LastWriteTimeUtc`, and attributes (`ReadOnly` applied after atomic rename so replace never fails).
- Cleans up temp files (stripping `ReadOnly`) and journal entries on failure, hash mismatch, or cancellation.
- `StartupRecoveryService` cleans orphaned journaled temp files on next startup while skipping actively locked files.
- Added `Phase5CopyAndJournalTests.cs`.

### Phase 6 — Startup Recovery, Logging & Exception Hardening
- Added `StartupSplashWindow` and non-destructive `catalogue.db` recovery (backs up original + sidecars to `backups/catalogue-corrupt-<utc>.db` before attempting `VACUUM INTO` or table-by-table copy; never deletes without backup).
- Upgraded `AppLogService` to a single locked `StreamWriter` flushed every 1 s, single-pass redaction, 20/min identical-message rate limiting, 5 × 2 MB rotation, and non-rotating `first-error-session.log`.
- Added `UnhandledExceptionGuard` and `TaskExtensions.SafeFireAndForget` across hot-path background calls.
- Added `Phase6HardeningTests.cs`.

### Phase 7 — Themes, Contrast, High Contrast & Dialog Unification
- Centralized accent brush generation in `ThemeService.ApplyAccentBrushes(...)` with frozen brushes.
- Disabled accent picker in Glass mode (`"Glass uses its own blue accent"`).
- Filtered `WM_SETTINGCHANGE` (`ImmersiveColorSet` / High Contrast) with 300 ms debounce and resolved-theme change check.
- Added bounded decoded image caching in `BackgroundImageService.LoadForMonitor` (4 entries).
- Added weak `ThemeService.ThemeChanged` / `SubscribeWeak` so custom controls redraw without memory leaks.
- Replaced `BadgeToneConverter` with `DynamicResource`-backed styles in `Controls.xaml`.
- Added `SuccessColor`/`Brush`, `WarnColor`/`Brush`, `SurfaceMutedColor`/`Brush` to all 5 themes (`Dark`, `Light`, `Glass`, `GlassDark`, `HighContrast`).
- Fixed contrast on `Dark.xaml` and `Light.xaml` to meet WCAG AA (`>= 4.5:1`), fixed missing `BadBrush` -> `DangerBrush` in `MainWindow.xaml`.
- Added `ThemedDialog` base window (DWM chrome, resource-bound bg/fg, Esc/Enter, owner centering).
- Added 2× blur-radius overscan and crop in `GlassBackdropService`.
- Added `Phase7ThemeAndResourceTests.cs`.

### Phase 8 — Performance, Memory & Publish Tuning
- Added `RangeObservableCollection<T>` emitting a single `Reset` for WPF and `RangeAdded` for incremental `DuplicatesViewModel` updates.
- Added `Messenger.UnregisterAll(this)` in `OnEvictedFromCache` across all page ViewModels with subscriptions.
- Extracted singleton `HealthMonitor` shared between window and `TrayService`; skips idle drives (>10 min) when `SkipSleeping` is enabled; dynamic intervals (`Low` 30 min, `Balanced` 10 min, `High` 5 min).
- Added `GlassBackdropService.NeedsRebuild` cache checks and 30 ms render budget tracking.
- Made Search folder-name matching opt-in (`CatalogueQuery.MatchInFolderNames`, default `false`).
- Applied optional hashing I/O cap strictly inside `DuplicateDetectionService.FullHashAsync`.
- Configured `SmartDiskHub.Desktop.csproj` (`PublishReadyToRun=true`, `PublishReadyToRunComposite=false`, `EnableCompressionInSingleFile=true`).
- Added `Phase8PerformanceTests.cs`.

### Phase 9 — Automated Verification, Benchmarks, Manual Checklist & Gating
- **9.1 Automated Tests (`Phase9VerificationTests.cs`):**
  - Added explicit `Documents\report.bak` and `%TEMP%` >24h tests.
  - Added runtime STA WPF test loading all 5 themes × all 13 views (65 layout passes) with `PresentationTraceSources=Error` — **zero binding or resource errors**.
- **9.2 Non-Blocking Benchmark & Profiling Scripts:**
  - `tools/Run-Phase9Benchmarks.ps1`, `tools/Profile-IdleLowMode.ps1`, and `tests/SmartDiskHub.Tests/Phase9Benchmarks.cs` (gated by `SDH_RUN_PHASE9_BENCHMARKS=1`).
- **9.3 Manual Hardware Checklist (`docs/manual-test-results.md`):**
  - All 9 physical hardware / OS scenarios recorded as **`PENDING`** (USB stick without Recycle Bin, network share & external HDD, drive pulled mid-copy, OneDrive online-only files, Win10 & Win11 4K @ 150% scaling).
- **9.4 Legacy Cleanup:**
  - **Deferred** per gate requirement (`ONLY after 9.1–9.3 pass`). Legacy `Microsoft.VisualBasic` / `RecycleBinService` fallback remains until 9.3 hardware sign-off.

---

## Bugs Found & Fixed During Phase 9 & Post-Phase Testing

1. **Migration Version Check Ignored Higher `PRAGMA user_version`:**
   - *Cause:* `DatabaseMigrationRunner.GetCurrentVersion` returned `schema_version` `MAX(version)` even if `PRAGMA user_version` was higher.
   - *Fix:* Changed to return `Math.Max(tableVersion, pragmaVersion)`. Updated `FoundationTests.NewerSchemaRefusedWithoutDowngrade` (`DatabaseVersionTooNewException`) and `SchemaUpgradeCreatesCompactBackupFirst` (drop `schema_version`, match `pre-migration-3-*.db`).
2. **High Contrast Runtime Crash (`XamlParseException` on `SearchView`):**
   - *Cause:* `HighContrast.xaml` placed `{x:Static SystemColors.*Color}` inside `<Color>` element text, which WPF BAML does not evaluate.
   - *Fix:* Kept empty `<Color x:Key="..."/>` declarations in `HighContrast.xaml` and added `ThemeService.PopulateHighContrastColors(ResourceDictionary)` to populate live `SystemColors.*Color` at runtime.
3. **Order-Dependent Ribbon Assembly Test:**
   - *Cause:* Loading all 13 views across 5 themes caused WPF (`PresentationFramework.Aero2`) to transitively load `System.Windows.Controls.Ribbon` into the shared xUnit `AppDomain`.
   - *Fix:* Confirmed zero Ribbon references in `src/`, updated `Part1OptimizationTests.PrivateWorkingSetApiIsValidBoundedAndNoRibbonLoaded` to inspect `GetReferencedAssemblies()` on all 4 SmartDiskHub assemblies.
4. **Update Script Missing `config\` Folder (`MSB3030`):**
   - *Cause:* `tools/Update-App.ps1` only copied `src`, `tests`, `tools` into `.local\build\run-...\source\`, skipping `config\feature-flags.json` and `config\safety-rules.json`.
   - *Fix:* Added `'config'` to `Get-SourceInputs`.
5. **Single-File Compression on Framework-Dependent Publish (`NETSDK1176`):**
   - *Cause:* `SmartDiskHub.Desktop.csproj` enabled `EnableCompressionInSingleFile=true` unconditionally, while `Update-App.ps1` publishes with `--self-contained false`.
   - *Fix:* Conditioned `<EnableCompressionInSingleFile Condition="'$(SelfContained)' == 'true'">true</EnableCompressionInSingleFile>`.
6. **Glass Theme Falling Back to Solid Blue Slabs:**
   - *Cause:* `GlassBackdropService.BuildNow` timed one-time WPF layout + blur against `30 ms`, permanently setting `AllowBlur = false` on a cold-start spike.
   - *Fix:* Timed only `overscanRtb.Render(host)` and required consecutive slow renders before disabling blur; softened the fallback frost tint in `GlassBehavior.cs`; clamped `ScaleViewbox` to cached bitmap bounds.
7. **Collapsing Main Sidebar Also Collapsed Settings Sub-Menu:**
   - *Cause:* Global `NavButton` style had a `DataTrigger` on `Window.DataContext.SidebarCollapsed` that shrank Settings buttons to 40px (`Ge`, `Ap`, `Sc`, ...).
   - *Fix:* Added `SubNavButton` style in `Controls.xaml` without the `SidebarCollapsed` trigger and switched `SettingsView.xaml` to use it.
8. **Search Box Caret/Icon Offset Across Entire App:**
   - *Cause:* Overlaid `TextBox` with large left `Padding` doubled padding in WPF and pushed the caret far past the icon.
   - *Fix:* Converted `SearchView.xaml` (`QueryBox`), `OverviewView.xaml` (`InlineSearchBox`), and `MainWindow.xaml` (`PaletteInput`) to clean multi-column `[Icon | Borderless TextBox | Enter badge]` borders with focus highlights, and set `Padding="0"` on `PART_ContentHost` in `Controls.xaml`.
9. **Slow App Launch Time:**
   - *Cause:* `App.OnStartup` ran tray creation, health monitor startup, startup registration, and recovery checks before calling `OpenMainWindow()`, and `Update-App.ps1` used slow per-file `Get-FileHash` across `tests/` and `tools/`.
   - *Fix:* Moved `OpenMainWindow()` **before** background initialization (`DispatcherPriority.Background`) in `App.xaml.cs`. Switched `Update-App.ps1` to direct `[System.Security.Cryptography.SHA256]` stream hashing and app-only inputs (`src`, `config`) while keeping `tests/` copy for `-Verify`.

---

## Remaining Action Before Phase 9.4
Complete the 9 physical hardware / OS checks listed in `docs/manual-test-results.md`. Once signed off, enable `SafeDeleteService` by default and remove the legacy `Microsoft.VisualBasic` / `RecycleBinService` fallback path.
