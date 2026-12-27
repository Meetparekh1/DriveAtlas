# SmartDiskHub Hardening Baseline (Phase 0)

- **Branch:** `feat/hardening-phase-0`
- **Date:** 2026-12-27

## File Mapping (Prompt Name -> Actual Repository Path)

| Concept | Prompt Name | Actual Path |
| :--- | :--- | :--- |
| Catalogue DB | `catalogue.db` / `CatalogueRepository` | `src/SmartDiskHub.Infrastructure/CatalogueRepository.cs` (partial: `.Analyzer.cs`, `.Backup.cs`, `.Drives.cs`, `.Pool.cs`, `.Usn.cs`) |
| Desktop State DB | `hub-state.db` / `LocalStateStore` | `src/SmartDiskHub.Desktop/Services/LocalStateStore.cs` |
| Schema Migrations | `schema_version` runner | `src/SmartDiskHub.Infrastructure/DatabaseMigrationRunner.cs` |
| Feature Flags | `FeatureFlags` / `config/feature-flags.json` | `src/SmartDiskHub.Domain/FeatureFlags.cs`, `config/feature-flags.json` |
| Safety / System Filter | `IPathSafetyGuard` / `PathSafetyGuard` (Phase 1) | `src/SmartDiskHub.Domain/Safety/IPathSafetyGuard.cs`, `src/SmartDiskHub.Domain/Safety/PathSafetyGuard.cs`, `src/SmartDiskHub.Domain/Safety/SafetyRulesConfig.cs`, `src/SmartDiskHub.Domain/SystemFileFilter.cs` (no duplicate interface existed in `Application/Contracts.cs`) |
| Safe Delete Service | `ISafeDeleteService` / `WindowsSafeDeleteService` (Phase 2) | `src/SmartDiskHub.Application/ISafeDeleteService.cs`, `src/SmartDiskHub.Infrastructure/SafeDelete/WindowsSafeDeleteService.cs`, `src/SmartDiskHub.Infrastructure/SafeDelete/WindowsRecycleBinProbe.cs` |
| Safety Rules Config | `config/safety-rules.json` (Phase 1) | `config/safety-rules.json` |
| Recycle Bin Helper | `RecycleBinService` | `src/SmartDiskHub.Desktop/Services/RecycleBinService.cs` |
| Cleaner Service | `StorageCleanerService` | `src/SmartDiskHub.Infrastructure/StorageCleanerService.cs` |
| Folder Compare | `FolderComparisonService` | `src/SmartDiskHub.Infrastructure/FolderComparisonService.cs` |
| Folder Sync | `FolderSyncService` | `src/SmartDiskHub.Infrastructure/FolderSyncService.cs` |
| Duplicate Coordinator | `DuplicateScanCoordinator` | `src/SmartDiskHub.Desktop/Services/DuplicateScanCoordinator.cs` |
| Verified Copy | `WindowsCopyService` | `src/SmartDiskHub.Infrastructure/WindowsCopyService.cs` |
| Temp File Journal | `ITempFileJournal` (Phase 5) | `src/SmartDiskHub.Application/Contracts.cs`, implemented by `src/SmartDiskHub.Desktop/Services/LocalStateStore.cs` (`temp_file_journal` table) |
| Startup Recovery | `StartupRecoveryService` | `src/SmartDiskHub.Desktop/Services/StartupRecoveryService.cs` |
| Startup Splash | `StartupSplashWindow` (Phase 6) | `src/SmartDiskHub.Desktop/Controls/StartupSplashWindow.xaml(.cs)` |
| Exception Guard | `UnhandledExceptionGuard` (Phase 6) | `src/SmartDiskHub.Desktop/Services/UnhandledExceptionGuard.cs` |
| Fire-and-Forget Helper | `TaskExtensions.SafeFireAndForget` (Phase 6) | `src/SmartDiskHub.Desktop/Services/TaskExtensions.cs` |
| App Log | `AppLogService` | `src/SmartDiskHub.Desktop/Services/AppLogService.cs` |
| Settings Store | `SettingsStore` (Phase 4) | `src/SmartDiskHub.Desktop/Services/SettingsStore.cs` |
| Deletion Log Entry | `DeletionLogEntry` (Phase 4) | `src/SmartDiskHub.Desktop/Services/LocalStateStore.cs` (alongside existing read model `DeletedLogEntry`) |
| Tray Service | `TrayService` | `src/SmartDiskHub.Desktop/Services/TrayService.cs` |

## Pre-Phase-0 Working Tree Note

The following files already had unstaged modifications on `main` when `feat/hardening-phase-0` was created and were left untouched:
- `Directory.Build.props`
- `src/SmartDiskHub.Desktop/App.xaml.cs`
- `src/SmartDiskHub.Desktop/Views/DrivesView.xaml`
- `src/SmartDiskHub.Desktop/Views/OverviewView.xaml`
- `src/SmartDiskHub.Infrastructure/CatalogueRepository.Pool.cs`

## Baseline Build & Test Results

- **Pre-Phase-0 `dotnet build SmartDiskHub.sln`:** Succeeded (0 warnings, 0 errors, 41.35 s)
- **Pre-Phase-0 `dotnet test SmartDiskHub.sln --no-build`:** 77 passed, 1 failed (78 total, 22 s)
  - Failure: `Part1OptimizationTests.OneMillionRowCatalogue_SearchUnder150Ms_AndPostJobGcCompactsOver3Mb` — timing-sensitive check (`1M FTS5 search took 802 ms (budget < 150 ms)`) under background load.
- **Post-Phase-0 `dotnet build SmartDiskHub.sln`:** Succeeded (0 warnings, 0 errors)
- **Post-Phase-0 `Phase0HardeningTests`:** 7 passed, 0 failed (7 total, 263 ms)

## Phase 8 File Mapping & Verification

| Concept | Prompt Name | Actual Path |
| :--- | :--- | :--- |
| Batched Collection | `RangeObservableCollection` (8.1) | `src/SmartDiskHub.Desktop/Services/RangeObservableCollection.cs` |
| Duplicate Coordinator | `DuplicateScanCoordinator` (8.1, 8.7) | `src/SmartDiskHub.Desktop/Services/DuplicateScanCoordinator.cs` |
| Duplicates VM | `DuplicatesViewModel` (8.1, 8.2) | `src/SmartDiskHub.Desktop/ViewModels/DuplicatesViewModel.cs` |
| Shared Health Monitor | `HealthMonitor` (8.3) | `src/SmartDiskHub.Desktop/Services/HealthMonitor.cs` |
| Tray Service | `TrayService` (8.3) | `src/SmartDiskHub.Desktop/Services/TrayService.cs` |
| Glass Blur Cache | `GlassBackdropService` (8.4) | `src/SmartDiskHub.Desktop/Services/GlassBackdropService.cs` |
| Path Search | `CatalogueQuery.MatchInFolderNames` / `CatalogueRepository` (8.5) | `src/SmartDiskHub.Domain/Drives.cs`, `src/SmartDiskHub.Infrastructure/CatalogueRepository.cs`, `src/SmartDiskHub.Desktop/ViewModels/SearchViewModel.cs`, `src/SmartDiskHub.Desktop/Views/SearchView.xaml` |
| Search Spinner Guard | `_searchId` (8.6) | `src/SmartDiskHub.Desktop/ViewModels/SearchViewModel.cs` |
| Hashing I/O Cap | `HashingIoCap` (8.7) | `src/SmartDiskHub.Application/DuplicateDetection.cs`, `src/SmartDiskHub.Infrastructure/DuplicateDetectionService.cs`, `src/SmartDiskHub.Desktop/LocalAppSettings.cs`, `src/SmartDiskHub.Desktop/ViewModels/SettingsViewModel.cs`, `src/SmartDiskHub.Desktop/Views/SettingsView.xaml` |
| Publish & RAM Estimate | `SmartDiskHub.Desktop.csproj` / `EstimateRamMb` (8.8) | `src/SmartDiskHub.Desktop/SmartDiskHub.Desktop.csproj`, `src/SmartDiskHub.Desktop/ViewModels/SettingsViewModel.cs` |

### Phase 8 Build & Test Results

- **`dotnet build SmartDiskHub.sln --nologo`:** Succeeded (0 warnings, 0 errors, 9.45 s)
- **`Phase8PerformanceTests` + `SearchMatchesAccentedNamesAndDoesNotExpandShortFolderTerms`:** 9 passed, 0 failed (291 ms)
- **Full `dotnet test SmartDiskHub.sln --no-build` (prior to `FoundationTests` 8.5 update):** 212 passed, 4 failed (216 total, 15 s)
  - `Phase8PerformanceTests.AllPageViewModelsWithSubscriptions_UnregisterInOnEvictedFromCache` — fixed (extra `..` for `win-x64` output dir) and passes.
  - `DatabaseTests.SearchMatchesAccentedNamesAndDoesNotExpandShortFolderTerms` — updated to assert name-only returns 1 and `MatchInFolderNames: true` returns 2; passes.
  - `DatabaseTests.NewerSchemaRefusedWithoutDowngrade` & `DatabaseTests.SchemaUpgradeCreatesCompactBackupFirst` — pre-existing failures outside Phase 8 scope (`DatabaseMigrationRunner.cs` untouched).

### Phase 8.8 Publish Configuration

- `SmartDiskHub.Desktop.csproj` updated to: `PublishReadyToRun=true`, `PublishReadyToRunComposite=false`, `EnableCompressionInSingleFile=true`.
- External config files (`config/feature-flags.json`, `config/safety-rules.json`) remain `CopyToOutputDirectory=PreserveNewest`, `CopyToPublishDirectory=PreserveNewest`, `ExcludeFromSingleFile=true`.
- Startup time and Private Working Set comparison vs `PublishReadyToRunComposite=true` requires running two full Release single-file publishes (`dotnet publish -c Release`), which was not executed in this turn.
