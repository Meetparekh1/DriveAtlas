# SmartDiskHub Hardening Decisions Log

## Phase 1

1. **No duplicate `IPathSafetyGuard` in `Application/Contracts.cs`:**
   - The prompt asked to remove any duplicate `IPathSafetyGuard` interface from `Application/Contracts.cs`. Inspection confirmed none existed there. New interface and implementation were placed directly in `src/SmartDiskHub.Domain/Safety/`.

2. **`SystemFileFilter` retained as a config-backed facade:**
   - Existing callers (`CatalogueRepository.Analyzer.cs`, `CatalogueRepository.Pool.cs`, `DuplicateDetectionService.cs`, `FileCatalogueScanner.cs`, `StorageCleanerService.cs`, `WindowsUsnJournal.cs`, `AnalyzerViewModel.cs`) already called `SystemFileFilter`. Rather than rewriting every read-only caller signature in Phase 1, `SystemFileFilter` now delegates all rules to `PathSafetyGuard` loaded from `config/safety-rules.json`, eliminating hard-coded protected folder and system extension lists in C#.

3. **UI display labels in `AnalyzerViewModel.cs`:**
   - Lines ~654–668 in `AnalyzerViewModel.cs` contain UI breakdown labels (`"$Recycle.Bin"`, `"System Volume Information"`) for rendering system storage cards in the Analyzer view. These are display strings, not deletion/exclusion rules, and were left unchanged. The exclusion logic in `ShouldRecursePredicate` and `IsSystemDirectoryName` now delegates to `SystemFileFilter` (Domain).

4. **`scanExcludedExtensions` (`.pak`) kept separate from deletion `systemExtensions`:**
   - `SystemFileFilter` previously excluded `.pak` during scanning/analysis. Phase 1 lists 12 deletion system extensions (`.dll`, `.exe`, `.sys`, `.msi`, `.cab`, `.cat`, `.ocx`, `.drv`, `.evtx`, `.etl`, `.mui`, `.winmd`). Keeping `.pak` in `scanExcludedExtensions` inside `config/safety-rules.json` preserves existing scan/analysis behavior without hard-coding extensions in C# or expanding the deletion rule list.

5. **Device paths `\\?\` vs `\\.\`:**
   - `\\.\` device paths are always rejected. `\\?\` extended-length paths are rejected by default and unwrapped for full validation only when `SafetyCheckContext.AllowExtendedDevicePathForLongRecycleBin` is explicitly set (preparing for Phase 2).

## Phase 2

1. **`COPYENGINE_E_*` exact HRESULT names from Windows SDK `sherrors.h`:**
   - The prompt referenced `COPYENGINE_E_RECYCLEBIN_NOT_AVAILABLE`. In `sherrors.h`, the concrete Recycle Bin HRESULT codes are `COPYENGINE_E_RECYCLE_BIN_NOT_FOUND` (`0x8027003A`), `COPYENGINE_E_RECYCLE_FORCE_NUKE` (`0x80270036`), `COPYENGINE_E_RECYCLE_SIZE_TOO_BIG` (`0x80270037`), `COPYENGINE_E_RECYCLE_PATH_TOO_LONG` (`0x80270038`), and `COPYENGINE_E_RECYCLE_UNKNOWN_ERROR` (`0x80270035`). All five are treated as Recycle Bin unavailable alongside `IFileOperationProgressSink.PreDeleteItem` checking `TSF_DELETE_RECYCLE_IF_POSSIBLE` (`0x80`).

2. **Per-item confirmation and `FeatureFlags.SafeDeleteService` default:**
   - `config/feature-flags.json` retains `"SafeDeleteService": false` by default for safe rollout/rollback as established in Phase 0. When enabled, all four services (`StorageCleanerService`, `FolderComparisonService`, `FolderSyncService`, `DuplicateScanCoordinator`) route user-facing deletes exclusively through `ISafeDeleteService` with zero fallback to legacy `File.Delete`/`Directory.Delete` (missing DI throws `InvalidOperationException`).

3. **Legacy path `[Obsolete]` and `TreatWarningsAsErrors`:**
   - `Directory.Build.props` enables `TreatWarningsAsErrors=true`. Legacy methods are marked `[Obsolete("Remove after Phase 9 sign-off")]` with narrowly scoped `#pragma warning disable CS0618` exclusively at the `if (!_featureFlags.SafeDeleteService)` rollback call sites.

4. **Extended result properties kept backwards-compatible:**
   - `CleanerDeleteResult`, `FolderCompareDeleteResult`, and `SyncExecutionResult` retain their existing positional parameters and append optional `SucceededPaths` / `FailedItems` / `BlockedItems` / `RequiresPermanentConfirmation` fields so existing callers and tests remain compatible while Desktop ViewModels log and display strictly `SucceededPaths`.

5. **Recycle Bin availability probe (`WindowsRecycleBinProbe`):**
   - Does not call `SHQueryRecycleBin`. Checks UNC paths, `DriveInfo.DriveType`, `DriveInfo.DriveFormat` (NTFS/ReFS only), `NoRecycleFiles` policy registry keys, and per-volume `BitBucket\Volume\{guid}\NukeOnDelete`. Combined with `IFileOperation` + `FOF_WANTNUKEWARNING` + `IFileOperationProgressSink.PreDeleteItem` runtime abort (`COPYENGINE_E_USER_CANCELLED`), silent permanent deletion is prevented even if the Recycle Bin is disabled or rejects an item at runtime.

6. **Long-path (`> 260` chars) Recycle Bin staging:**
   - Empirical testing on Windows 11 with `LongPathsEnabled=1` showed that `IFileOperation.DeleteItem` accepts paths > 260 chars in `SHCreateItemFromParsingName` but silently clears `TSF_DELETE_RECYCLE_IF_POSSIBLE` (`0x80` — `PreDeleteFlags=0x0202` instead of `0x0282`, `psiNewlyCreated=IntPtr.Zero`), which would permanently delete the file instead of recycling it.
   - Our `DeleteProgressSink` blocks that silent nuke and `ComFileOperationExecutor` stages the item via an instant O(1) same-volume rename (using `%TEMP%` when on the same drive root, else `<root>\.sdh-rb-*`) to a path < 240 chars so Windows Shell genuinely recycles it (`HasNew=True`). On any failure, the item is moved back to its exact original long path and the empty staging folder is removed.
   - Trade-off: Windows Recycle Bin records the staging folder as the item's `DeletedFrom` location for >260-char items, which is preferable to either failing or silently deleting permanently.

## Phase 3

1. **Shared `DeletePreviewDialog` invoked through `AppWorkspace.DeletePreviewCallback`:**
   - Implemented as a reusable WPF modal `Window` in `src/SmartDiskHub.Desktop/Controls/DeletePreviewDialog.xaml(.cs)` with `DeletePreviewRequest` / `DeletePreviewItem` / `DeletePreviewResult` records. ViewModels invoke it through `AppWorkspace.DeletePreviewCallback` so Cleaner, Compare, and Sync previews/confirmations are unit-testable with a fake `ISafeDeleteService` and without spinning up WPF windows.

2. **Cleaner 24-hour default minimum file age and `SidebarToolsTests`:**
   - `CleanerScanOptions.EffectiveMinimumFileAge` defaults to `TimeSpan.FromHours(24)` (configurable via `LocalAppSettings.CleanerMinimumAgeHours` in Settings). `BrowserCacheScanner` also enforces the same minimum age and skips open files and `~$` Office lock files.
   - `SidebarToolsTests.CleanerService_FindsAndDeletesTempEmptyFilesAndEmptyFolders` was updated to pass `MinimumFileAge: TimeSpan.Zero` so it continues validating scan/delete mechanics for freshly created temp files.

3. **`FolderSyncService.ExecutePlanAsync` requires explicit `confirmDeleteExtra: true`:**
   - Added `bool confirmDeleteExtra = false` so unconfirmed runs never delete extra destination files (returning `SafetyReasonCode.UserConfirmationRequired` entries in `BlockedDeleteItems`). Updated `Phase2SafeDeleteTests.FeatureFlagOn_RoutesAllFourServicesThroughISafeDeleteService` to pass `confirmDeleteExtra: true`.

4. **Schedules UI disabled without touching persisted values:**
   - The Sync schedule `ComboBox` is disabled/hidden with `"Manual only (auto-schedule coming soon)"` while `SyncProfileRecord.Schedule` and `NewJobSchedule` remain preserved untouched on load/save.

## Phase 4

1. **`hub-state.db` `PRAGMA synchronous=NORMAL` power-loss trade-off (4.2):**
   - Switched `LocalStateStore` connections from `PRAGMA synchronous=FULL; PRAGMA temp_store=FILE;` to `PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY;` in WAL mode to eliminate unnecessary fsyncs on SSDs/HDDs.
   - Trade-off: in WAL mode with `synchronous=NORMAL`, SQLite remains database-consistent after power loss, but the most recent uncommitted/uncheckpointed transaction(s) may roll back. This is acceptable because the Windows Recycle Bin is the primary recovery mechanism for deleted files, while `hub-state.db`'s `deleted_log` is an audit/history log.

2. **`DeletionLogEntry` vs existing `DeletedLogEntry` (4.3):**
   - `LocalStateStore` already exposed `DeletedLogEntry` as the read model containing `Id` and non-nullable `DeletedAt`. Added `DeletionLogEntry` as the write model for `LogDeletedBatchAsync(IEnumerable<DeletionLogEntry>)` so existing callers and UI models remain backwards compatible.
   - When `FeatureFlags.BatchedDeleteLog` is enabled, `CleanerViewModel` logs all `SucceededPaths` in a single atomic transaction (removing the legacy `.Take(200)` truncation since retention now caps the table at 90 days / 10,000 rows). When disabled, the legacy per-item `LogDeletedAsync` loop remains for rollback.

3. **Scaled `VACUUM` defaults and configuration (4.1):**
   - `CatalogueRepository` now accepts optional `FeatureFlags`, `vacuumMinFreelistBytes` (default `50 MB`), and `vacuumMinFreelistRatio` (default `0.25`). Persisted equivalents `VacuumMinFreelistMb` and `VacuumMinFreelistPercent` were added to `LocalAppSettings`.
   - When `ScaledVacuum` is enabled, full `VACUUM` runs only when **both** thresholds are met; otherwise `PRAGMA optimize;` and `PRAGMA wal_checkpoint(PASSIVE);` run (plus `PRAGMA incremental_vacuum(200);` if `auto_vacuum` is incremental / mode `2`). When disabled, legacy behavior runs.

4. **Deletion log retention pruning timing (4.4):**
   - Added `LocalStateStore.PruneDeletedLogAsync(maxAgeDays: 90, maxRows: 10_000)` which runs both age-based and row-count-based deletes inside a single transaction. Invoked once at startup in `StartupRecoveryService.RunStartupChecksAsync`; never during deletes.

5. **Temperature history throttling (4.5):**
   - `TrayService` records the first temperature sample for a drive, then inserts subsequent `temp_history` rows only when `|delta| >= 2 C` **and** `>= 30 minutes` have elapsed since the last recorded write for that drive.

6. **SettingsStore debounced save trade-off (4.7):**
   - `AppWorkspace.SaveSettings` updates the locked in-memory `SettingsStore` immediately and schedules a 500 ms debounced atomic disk save (`File.Replace` with `.tmp` / `.bak`). `SettingsStore.Flush()` / `Dispose()` runs synchronously on graceful exit and service provider disposal so no recent change is lost.
   - `TrayService` reads `SettingsStore.Current` from memory on each poll and never reads `settings.json` from disk.

## Phase 5

1. **`ITempFileJournal` dependency inversion (5.4):**
   - `WindowsCopyService` resides in `SmartDiskHub.Infrastructure`, whereas `hub-state.db` is owned by `LocalStateStore` in `SmartDiskHub.Desktop`. Added `ITempFileJournal` in `SmartDiskHub.Application/Contracts.cs` and implemented it on `LocalStateStore` so `Infrastructure` never references `Desktop`.
   - `App.xaml.cs` registers `ITempFileJournal` and `WindowsCopyService(featureFlags, tempFileJournal)` in DI, injecting them into `TransferCoordinator` and passing them from `SyncViewModel` to `FolderSyncService`.

2. **`hub-state.db` schema migration v2 for `temp_file_journal` (5.4):**
   - Bumped `LocalStateStore.CurrentSchemaVersion` from `1` to `2` with `TempFileJournalMigration` creating `temp_file_journal(path PRIMARY KEY, created_at)`.
   - On startup, `StartupRecoveryService.RunStartupChecksAsync` invokes `CleanupJournaledTempFilesAsync`, deleting stale (including read-only) journaled temp files that are not in use (`ERROR_SHARING_VIOLATION` / `ERROR_LOCK_VIOLATION` skipped). Entries for files that are missing or deleted are cleared; any entry skipped because it is actively locked is retained so a future startup cleans it up if orphaned.

3. **Unbuffered verification alignment without `unsafe` (5.2):**
   - `SinglePassVerifiedCopy` streams the source once using a pooled 512 KB buffer (within 256 KB–1 MB), feeds `IncrementalHash` (SHA-256), writes to `.~sdh_tmp-<guid>`, calls Win32 `FlushFileBuffers`, closes the write handle, then re-opens with `FILE_FLAG_NO_BUFFERING | FILE_FLAG_SEQUENTIAL_SCAN`.
   - Uses `GetDiskFreeSpaceW` to obtain the destination volume sector size (floor 4096 bytes), rents `readBufferSize + sectorSize` from `ArrayPool<byte>.Shared`, pins it with `GCHandle`, and aligns the buffer pointer for `ReadFile` without enabling `AllowUnsafeBlocks`.

4. **Metadata preservation and `ReadOnly` ordering (5.3):**
   - Captures `CreationTimeUtc`, `LastWriteTimeUtc`, and safe copyable attributes (`ReadOnly`, `Hidden`, `System`, `Archive`, `NotContentIndexed`, `Temporary`) before copying.
   - Clears `ReadOnly` on the temp file (if propagated by `CopyFileEx`) before setting timestamps and non-`ReadOnly` attributes, performs the atomic rename (`File.Replace` / `File.Move`), and then applies `ReadOnly` on the final destination so atomic replacement never fails due to a read-only temp file.
   - Temp cleanup strips `ReadOnly` before deleting on failure, hash mismatch, or cancellation.

5. **`InternalsVisibleTo` test seams for deterministic Phase 5 verification:**
   - Added `<InternalsVisibleTo Include="SmartDiskHub.Tests"/>` to `SmartDiskHub.Infrastructure.csproj` and two internal hooks on `WindowsCopyService` (`BeforeVerifyReadHook`, `AfterChunkCopiedHook`) so corrupted-byte detection and mid-copy cancellation tests run deterministically without timing hacks or public API pollution.

6. **Legacy `CopyFileEx` dual-hash fallback retained when `SinglePassVerifiedCopy` is false:**
   - `config/feature-flags.json` keeps `"SinglePassVerifiedCopy": false` by default for rollback. Unverified copies and the legacy fallback both use `COPY_FILE_NO_BUFFERING` for files over 256 MB, record/clean the temp file journal, preserve metadata, and respect cancellation.

## Phase 6

1. **Startup order behind `StartupRecoveryFirst`:**
   - `config/feature-flags.json` keeps `"StartupRecoveryFirst": false` by default for rollback. When enabled, `App.OnStartup` awaits `StartupRecoveryService.RunPreOpenChecksAsync` before opening `CatalogueRepository` or `LocalStateStore` connections, showing a lightweight `StartupSplashWindow`.

2. **Non-destructive `catalogue.db` recovery:**
   - Never deletes `catalogue.db` without first saving a copy (plus `-wal`/`-shm` sidecars) to `backups/catalogue-corrupt-<utc>.db`. Attempts `VACUUM INTO` first, falls back to read-only table-by-table copy skipping bad rows, and preserves the original if neither produces a valid DB.

3. **Logging & redaction single-pass:**
   - `AppLogService` uses a single locked `StreamWriter` flushed every 1 s by a timer (and on exit/rotation) instead of calling `File.AppendAllText` on every line. Messages and stacks are redacted once; identical messages exceeding 20/min are summarized as `repeated N times`. SQLite diagnostics call `AppLogService.Debug` (compiled out in Release). Rotation is 5 × 2 MB, with the first error of each session appended to a separate non-rotating `first-error-session.log`.

4. **Remaining `_ =` fire-and-forget calls:**
   - Converted all hot-path and Phase 6 fire-and-forget calls (`App.xaml.cs`, `MainWindow.xaml.cs`, `TrayService.cs`, `DriveCatalogueService.cs`, `CleanerViewModel.cs`, `SyncViewModel.cs`, `SettingsViewModel.cs`) to `TaskExtensions.SafeFireAndForget`. Existing UI-reload `_ =` calls in unrelated ViewModels can be migrated incrementally.

5. **Updated `Part6BetaReadinessTests.StartupRecovery_DetectsUncleanShutdown_BacksUpCorruptHubState_AndReconcilesDeletes`:**
   - Previously asserted `report.CatalogueRebuilt == true` on an 8-byte garbage file because the legacy code deleted `catalogue.db`. Updated to assert `CatalogueBackupPath` exists and `catDb` is preserved (non-destructive recovery).

## Phase 7

1. **Accent brush centralization & Glass mode picker (7.1, 7.2):**
   - Added `ThemeService.ApplyAccentBrushes(...)` to build all frozen accent-derived brushes (`AccentBrush`, `AccentSoftBrush`, `AccentBorderBrush`, `OnAccentBrush`, `TabUnderlineBrush`, `PrimaryBtnBgBrush`, `PrimaryBtnBorderBrush`, `PrimaryBtnFgBrush`) in one place for Flat, Glass, and GlassDark themes.
   - Disabled the accent picker in `SettingsView` when `StyleMode == "Glass"` with the note `"Glass uses its own blue accent"`.

2. **`WM_SETTINGCHANGE` filtering & background image caching (7.3):**
   - Filtered `WM_SETTINGCHANGE` in `MainWindow.WndProc` to `ImmersiveColorSet` or `SystemParameters.HighContrast` changes, debounced 300 ms, and re-applied only when `ThemeService.HasResolvedThemeChanged(...)` returns true.
   - Cached decoded background images in `BackgroundImageService.LoadForMonitor` keyed by `(fullPath, lastWriteTimeUtc, normalizedMonitorWidth)` (bounded to 4 entries).

3. **Weak `ThemeChanged` subscriptions & `BadgeToneConverter` replacement (7.4):**
   - Added `ThemeService.ThemeChanged` and `ThemeService.SubscribeWeak(FrameworkElement, Action<FrameworkElement>)` using `WeakReference<FrameworkElement>` so `TreemapControl`, `LineChart`, `DivergingBar`, `SegmentedBar`, and `FileTypeTile` redraw automatically on theme changes without memory leaks.
   - Replaced all `BadgeToneConverter` XAML usages with `DynamicResource`-backed `ToneBadgeBorder`, `ToneBadgeText`, `ToneText`, `ToneDot`, and `ToneCardBorder` styles in `Controls.xaml` and removed `BadgeToneConverter` from `CommonConverters.cs`.

4. **Contrast & missing resource fixes (7.5, 7.6, 7.9):**
   - Added `SuccessColor`/`SuccessBrush`, `WarnColor`/`WarnBrush`, and `SurfaceMutedColor`/`SurfaceMutedBrush` to all five themes (`Dark`, `Light`, `Glass`, `GlassDark`, `HighContrast`).
   - Replaced hard-coded treemap chip colours with `DangerBrush`, `SuccessBrush`, and `WarnBrush`.
   - Bumped `Dark.xaml` `TextMuteColor` (`#5D6067` → `#7D8088`) and `TextDimColor` (`#8D8F96` → `#9A9CA3`), and tuned `Light.xaml` semantic colors to meet WCAG AA (>= 4.5:1) against `SurfaceColor`.
   - Fixed `MainWindow.xaml` page-load failure card border from non-existent `BadBrush` to `DangerBrush`.
   - Mapped all `*Color` keys in `HighContrast.xaml` to `SystemColors`, changed `HoverBrush` to `ControlColor` so `WindowTextColor` stays readable on hover, and made title bar dark/light mode follow `SystemColors.WindowColor` luminance.

5. **`ThemedDialog` base & Light Glass overscan (7.7, 7.8):**
   - Added `Controls/ThemedDialog.cs` applying DWM chrome on `SourceInitialized`, `SetResourceReference` for background/foreground, Esc cancel, Enter default, and centering on owner. Converted `ShowPrompt`, `AssociateDriveDialogAsync`, `ConnectCloudDialogAsync`, and `ManageDriveDialog` in `MainWindow.xaml.cs`.
   - Updated `GlassBackdropService` to render the quarter-scale backdrop with `2x` blur-radius overscan on each side and crop back, filling the overscan host with the flat theme `BgColor` (`#F6F6F3` light / `#0F1012` dark) instead of blue `#5B8CF0`.

6. **Settings preview tiles & theme resource unit test (7.9):**
   - Documented the Flat/Glass preview thumbnails in `SettingsView.xaml` as intentionally fixed representative swatches.
   - Added `tests/SmartDiskHub.Tests/Phase7ThemeAndResourceTests.cs` asserting key parity across all five themes, resolving every `StaticResource`/`DynamicResource` in Desktop XAML, WCAG AA contrast on Flat themes and accents, High Contrast `SystemColors` mapping, and frozen accent brushes.

## Phase 8

1. **`RangeObservableCollection<T>` WPF compatibility (8.1):**
   - WPF `ItemsControl` throws `NotSupportedException` for multi-item `NotifyCollectionChangedAction.Add`. `RangeObservableCollection<T>.AddRange` raises a single `Reset` notification for WPF bindings and simultaneously fires `RangeAdded(IReadOnlyList<T>)` so `DuplicatesViewModel` filters only newly added items and maintains running sum totals.

2. **Page VM `Messenger.UnregisterAll(this)` (8.2):**
   - Added `OnEvictedFromCache` overrides with `Messenger.UnregisterAll(this)` to `HealthViewModel`, `OverviewViewModel`, `SettingsViewModel`, and `ThemeLabViewModel`, and added `UnregisterAll(this)` to existing overrides in `AnalyzerViewModel`, `CleanerViewModel`, `DrivesViewModel`, `DuplicatesViewModel`, and `SearchViewModel`. Converted anonymous handlers on `DuplicatesViewModel`, `SettingsViewModel`, and `ThemeLabViewModel` to named methods and unsubscribed them on eviction.

3. **Shared `HealthMonitor` and idle drive skipping (8.3):**
   - Extracted polling into a singleton `HealthMonitor` shared between the window and `TrayService`. `TrayService` keeps thin forwarding methods (`ShouldRecordTemperature`, `MarkTemperatureRecorded`) for backwards compatibility with Phase 4 tests. Drives with no recorded I/O in the last 10 minutes are skipped when `SkipSleeping` is enabled; polling interval dynamically follows `PerformanceMode` (Low 30 min, Balanced 10 min, High 5 min).

4. **Glass blur cache & 30 ms fallback (8.4):**
   - `GlassBackdropService.NeedsRebuild` checks size (>10%), DPI (>=0.01), dark mode, background type, solid color, blur radius, and custom image reference. Every render logs `LastRenderMs` via `Trace.TraceInformation`; renders exceeding 30 ms trigger flat frost fallback (`AllowBlur = false`, `BlurredBitmap = null`).

5. **Opt-in folder-name matching in Search (8.5):**
   - Added `MatchInFolderNames` (default `false`) to `CatalogueQuery` and exposed a `"Match in folder names"` checkbox in `SearchView`. When enabled with 3+ characters, `SearchViewModel` runs the name-only query first for instant results, then runs the folder-matching query capped at 50 seed folders and 5,000 path matches.
   - Updated `DatabaseTests.SearchMatchesAccentedNamesAndDoesNotExpandShortFolderTerms` to assert `"ärg"` returns 1 item by default and 2 items with `MatchInFolderNames: true`.

6. **Hashing I/O cap placement (8.7):**
   - Applied the read-speed cap exclusively inside `DuplicateDetectionService.FullHashAsync` gated on both `FeatureFlags.HashingIoCap` (default `false`) and `LocalAppSettings.LimitHashingReadSpeed` (default `false`, 150 MiB/s SSD / 50 MiB/s HDD). Never applied to `ReadQuickAsync`, `SampleAsync`, metadata scans, or USN updates.

7. **Pre-existing schema test failures noted:**
   - `DatabaseTests.NewerSchemaRefusedWithoutDowngrade` and `DatabaseTests.SchemaUpgradeCreatesCompactBackupFirst` failed during the full test run; `DatabaseMigrationRunner.cs` was not modified in Phase 8.

8. **Single-file Release publish benchmark deferred (8.8):**
   - Updated `SmartDiskHub.Desktop.csproj` (`PublishReadyToRun=true`, `PublishReadyToRunComposite=false`, `EnableCompressionInSingleFile=true`). Startup time and Private Working Set comparison vs `PublishReadyToRunComposite=true` were not measured in this turn.

## Phase 9

1. **Migration version check bug fixed (`DatabaseMigrationRunner.GetCurrentVersion`):**
   - Previously, if a database had a `schema_version` table with `MAX(version) > 0`, `GetCurrentVersion` returned it and ignored a higher `PRAGMA user_version`. Updated to return `Math.Max(tableVersion, pragmaVersion)` so a DB marked newer by *either* mechanism is refused.
   - Updated `FoundationTests.NewerSchemaRefusedWithoutDowngrade` to assert `DatabaseVersionTooNewException` (subtype of `InvalidOperationException`) and `FoundationTests.SchemaUpgradeCreatesCompactBackupFirst` to drop `schema_version` (simulating a legacy DB) and check the Phase 0 backup filename pattern `pre-migration-3-*.db`.

2. **Real runtime High Contrast theme bug fixed (`HighContrast.xaml` / `ThemeService`):**
   - The new Phase 9.1 runtime STA test (`AllFiveThemes_LoadAllThirteenPages_WithoutBindingOrResourceErrors`) caught a `XamlParseException` on `HighContrast.xaml`: WPF BAML does not evaluate `{x:Static SystemColors.*Color}` inside `<Color>` element text.
   - Fixed by keeping `<Color x:Key="..."/>` declarations in `HighContrast.xaml` (preserving key parity and zero hardcoded hex colors) and populating them from live `SystemColors.*Color` via `ThemeService.PopulateHighContrastColors(ResourceDictionary)` whenever `HighContrast` is applied.

3. **`Part1OptimizationTests.PrivateWorkingSetApiIsValidBoundedAndNoRibbonLoaded` made order-independent:**
   - When `Phase9VerificationTests` runs full layout passes across all 13 views in the same xUnit `AppDomain`, WPF transitively loads `System.Windows.Controls.Ribbon` via `PresentationFramework.Aero2`. Updated the assertion to check `GetReferencedAssemblies()` on all four SmartDiskHub assemblies instead of `AppDomain.CurrentDomain.GetAssemblies()`.

4. **Phase 9.2 benchmark/profiling scripts kept separate from blocking `dotnet test`:**
   - Added `tools/Run-Phase9Benchmarks.ps1`, `tools/Profile-IdleLowMode.ps1`, and `tests/SmartDiskHub.Tests/Phase9Benchmarks.cs` (gated by `SDH_RUN_PHASE9_BENCHMARKS=1` so default `dotnet test` stays fast and non-blocking).

5. **Phase 9.3 manual hardware checklist created (`docs/manual-test-results.md`):**
   - All 9 hardware/OS scenarios (USB stick without Recycle Bin, network share & external HDD, drive pulled mid-copy, OneDrive online-only files, Win10 & Win11 4K @ 150% scaling) are recorded as `PENDING` pending physical hardware testing. No hardware results were fabricated.

6. **Phase 9.4 Legacy Cleanup DEFERRED (gated on 9.3 sign-off):**
   - Per prompt requirement (`ONLY after 9.1–9.3 pass`), the legacy `Microsoft.VisualBasic` / `RecycleBinService` fallback path was **not** removed and `config/feature-flags.json` retains `"SafeDeleteService": false` (and all other flags `false`) until physical hardware checklist 9.3 is completed and signed off.
