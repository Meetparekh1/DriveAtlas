# Smart Disk HUB — Changelog

## v1.0.0 (2026-12-27)

### Highlights
- **Release bump to `1.0.0`**: Updated assembly/file/product version metadata in `Directory.Build.props`, removed `Beta` branding from `MainWindow.xaml`, crash dialog, and `DiagnosticReportService`, and updated tests.
- **UI & Experience Overhaul**: Added **Glass Light** default wallpaper, refined Settings gear icon and sub-navigation styling (`SubNavButton`), live notifications, multi-column search inputs, `ThemedDialog`, and faster launch ordering.
- **Phase 0–9 Hardening**:
  - External `config/feature-flags.json` and fail-closed `config/safety-rules.json`.
  - Transactional SQLite migrations (`DatabaseMigrationRunner`) with pre-migration backups.
  - Centralized `ISafeDeleteService` with Recycle Bin probing, `>260`-char staging support, and modal `DeletePreviewDialog`.
  - Low-write storage tuning (batched atomic delete log, scaled `VACUUM`, debounced atomic settings saves, throttled temperature history).
  - Optional single-pass verified copy with `temp_file_journal` startup cleanup.
  - Hardened logging (`5 × 2 MB` + `first-error-session.log`), global exception guard, and non-destructive SQLite recovery.
  - Five WCAG-checked themes (`Dark`, `Light`, `Glass`, `GlassDark`, `HighContrast`) with runtime High Contrast color population and bounded image caching.
  - Shared `HealthMonitor`, `RangeObservableCollection<T>`, optional hashing I/O cap, and `PublishReadyToRun` single-file publish settings.
- **Cleanup**: Removed legacy `releases/SmartDiskHub-v4.4-win-x64.exe` and obsolete local `.local/release-v4.4*` build folders; added `publish/` to `.gitignore`.

For the full engineering breakdown, see [`docs/PHASE_0_TO_9_SUMMARY.md`](docs/PHASE_0_TO_9_SUMMARY.md).

## Earlier Milestones
- **Core Engine & UI (pre-1.0)**: Plain `ServiceCollection` DI, `SqliteBudgetProfile` (`Low` 8 MB / `Balanced` 32 MB / `High` 128 MB), SQLite schema v10 with FTS5 trigram search, collapsible 64 px rail with Snap Layouts, Settings → Appearance, unified `ProgressStrip`, four-mode duplicate finder with COM `IFileOperation` Recycle Bin restore, and crash recovery.
