# SmartDiskHub — Phase-Wise Hardening & Upgrade Prompts

Use **one phase per new conversation** to keep token usage low and avoid context drift. Commit after each phase passes `dotnet build` and `dotnet test`. Do not start the next phase with failing tests.

### Recommended Model Guide

| Model | Best For | Phases |
| :--- | :--- | :--- |
| **Gemini Helium (Low)** | Cheapest tokens — straightforward setup, wiring, and test runs | Phase 0, Phase 3, Phase 9 |
| **Gemini Helium (Medium)** | Best balance — solid reasoning, fewer bugs, efficient tokens | Phase 1, Phase 4, Phase 6, Phase 7, Phase 8 |
| **Gemini Helium (High)** | Low-level Win32/COM/unbuffered I/O or when Medium gets stuck | Phase 2, Phase 5 |

---

## Shared Preamble (paste at the top of every phase)

```text
You are a senior .NET / WPF engineer working on SmartDiskHub.sln:
SmartDiskHub.Domain, SmartDiskHub.Application, SmartDiskHub.Infrastructure, SmartDiskHub.Desktop, SmartDiskHub.Tests.

Goals (priority order):
1. No accidental data loss. Deletion must be recoverable by default; never claim something was deleted when it was not.
2. Low unnecessary disk reads and writes (SSD/HDD health) without slowing the tool noticeably.
3. No crashes; changes must be easy to roll back and extend.

Ground rules:
- Dependency rules: Domain -> (none). Application -> Domain. Infrastructure -> Application/Domain. Desktop -> all, no business rules.
- If a file, interface, or reference named in this phase does not exist under that exact name, locate its current equivalent before modifying and log the mapping in docs/baseline.md.
- Do not break existing features. Run `dotnet build` and `dotnet test` at the end of this phase and stop if either fails.
- Do not add a scheduler, telemetry upload, or network call unless explicitly requested.
- External config files (config/feature-flags.json, config/safety-rules.json) must use CopyToOutputDirectory=PreserveNewest and be placed beside the .exe when running single-file publish (never assumed inside the compressed bundle).
- Record every deviation from this prompt in docs/decisions.md.
```

---

## Phase 0 — Baseline, Feature Flags, and Schema Versioning

**Recommended model:** Gemini Helium (Low)

```text
[Paste Shared Preamble]

Execute PHASE 0 only.

0.1 Baseline
- Create a git branch (e.g. feat/hardening-phase-0).
- Run `dotnet build` and `dotnet test` and record results in docs/baseline.md.
- Map any existing delete/safety/DB files that differ from names used in later phases into docs/baseline.md.

0.2 Feature Flags
- Add FeatureFlags in SmartDiskHub.Domain, loaded from config/feature-flags.json (beside the exe) with safe defaults (missing/invalid file falls back to safe defaults and logs a warning).
- Boolean flags:
  - SafeDeleteService (false — keeps legacy path until Phase 9 sign-off)
  - ScaledVacuum (false)
  - BatchedDeleteLog (false)
  - SinglePassVerifiedCopy (false)
  - HashingIoCap (false)
  - StartupRecoveryFirst (false)
- Add unit tests verifying both true and false states load cleanly and missing/corrupt JSON falls back safely.

0.3 Schema Versioning
- Add a schema_version table to hub-state.db and catalogue.db.
- Migrations are numbered C# classes executed in order, each inside a transaction.
- Before any migration, copy the DB file (and -wal/-shm if present) to backups/pre-migration-<version>-<utc>.db.
- If the DB version is newer than the app supports, refuse to open it and show a clear user message. Never migrate without a backup.

Done when: dotnet build and dotnet test pass, docs/baseline.md exists, and migrations are tested on empty, legacy, and newer-version DBs.
```

---

## Phase 1 — Path Safety Policy (Domain)

**Recommended model:** Gemini Helium (Medium)

```text
[Paste Shared Preamble]

Execute PHASE 1 only.

1.1 Move/Create in Domain
- Create Domain/Safety/IPathSafetyGuard.cs and Domain/Safety/PathSafetyGuard.cs.
- Remove any duplicate interface from Application/Contracts.cs and update references.

1.2 Input Normalisation
- Pass every path through Path.GetFullPath before checking.
- Reject empty, relative, UNC-to-protected, and device paths (\\?\, \\.\) unless explicitly allowed for long-path Recycle Bin deletion (Phase 2).

1.3 Config-Driven Rules
- Create config/safety-rules.json with a version field containing protected folders, system extensions, personal folders, temp/cache allow-list, and supported DeletionScope entries.
- Load at startup; fail closed (block all deletion) if missing or invalid.
- Rule names live in JSON, not C#. Tests load the real file.

1.4 Decision API
- SafetyDecision Check(string path, DeletionScope scope)
- DeletionScope values: AutoCleaner, UserConfirmedDuplicates, UserConfirmedCompare, UserConfirmedSync.
- SafetyDecision contains: IsAllowed, ReasonCode (enum, not free text), Message. Log ReasonCode counts, not every path.

1.5 Always Blocked (every scope)
- Drive roots (e.g. C:\).
- Any path at or under: Windows, Program Files, Program Files (x86), ProgramData, Recovery, PerfLogs, $WinREAgent, $Recycle.Bin, System Volume Information, Boot, EFI, MSOCache, WinSxS.
- System extensions: .dll, .exe, .sys, .msi, .cab, .cat, .ocx, .drv, .evtx, .etl, .mui, .winmd.

1.6 Extension Exception (strict)
- Allowed ONLY when ALL hold:
  - Scope is UserConfirmedDuplicates, UserConfirmedCompare, or UserConfirmedSync.
  - File is under a user-added root in Settings for that scope.
  - File is not under any always-blocked path.
  - User confirmed that specific item in the preview list.
- AutoCleaner never gets this exception.

1.7 AutoCleaner Blocked Locations
- Documents, Desktop, Pictures, Videos, Music, Downloads, OneDrive, .ssh, .git, .gnupg, and any other path under %USERPROFILE% except %TEMP%, %LOCALAPPDATA%\Temp, and configured browser cache folders.

1.8 Reparse Points & Cloud Placeholders
- Scanning: never follow junctions, symlinks, or cloud placeholders; record as link and skip contents.
- Deleting a link object: only in user-confirmed scopes, removing only the link (open-reparse-point semantics). Never touch the target.
- Resolve real target before deleting any item; block if target is under an always-blocked path.
- OneDrive online-only placeholders: never hydrate or delete in AutoCleaner; show as "cloud file, not on this PC".

Done when: Phase 1 unit tests pass (using real safety-rules.json + missing-config fail-closed test) and no code outside Domain hard-codes protected paths.
```

---

## Phase 2 — One Safe Delete Path (Behind Feature Flag)

**Recommended model:** Gemini Helium (High) — *COM `IFileOperation`, Recycle Bin detection, and long paths*

```text
[Paste Shared Preamble]

Execute PHASE 2 only.

2.1 Single Service
- Create ISafeDeleteService in Application and implement it in Infrastructure using COM IFileOperation.
- Route user-facing deletes in StorageCleanerService, FolderComparisonService, FolderSyncService, and DuplicateScanCoordinator through ISafeDeleteService when FeatureFlags.SafeDeleteService is true.
- Keep the legacy path callable ONLY when FeatureFlags.SafeDeleteService is false so rollback works until Phase 9 sign-off. Mark the legacy path [Obsolete("Remove after Phase 9 sign-off")].
- Remove direct File.Delete / Directory.Delete calls inside those four services for the new path.

2.2 Exact Delete Pipeline (in order)
1. Re-run IPathSafetyGuard.Check with the scope. If blocked, record Blocked + ReasonCode and skip.
2. Re-check FileAttributes.ReparsePoint immediately before delete.
3. Determine Recycle Bin availability reliably:
   - Do NOT rely on SHQueryRecycleBin alone (it only reports size/count, not support).
   - Check DriveInfo.DriveType (e.g. Network, Removable/FAT/exFAT), filesystem type, and handle IFileOperation/FOF_WANTNUKEWARNING or COPYENGINE_E_RECYCLEBIN_NOT_AVAILABLE results.
4. If no Recycle Bin and caller did not explicitly confirm permanent delete, return RequiresPermanentConfirmation and do NOT delete. Never fall back silently.
5. Delete and record per-item outcome.

2.3 Long Paths
- Support deleting paths > 260 characters to the Recycle Bin. Test with > 300 characters.

2.4 Result Contract
- Return: SucceededPaths, FailedItems (path + error), BlockedItems (path + ReasonCode), RequiresPermanentConfirmation, ReclaimedBytes.
- Callers log and display ONLY SucceededPaths as deleted.

Done when: dotnet build and dotnet test pass, including tests for blocked items, no-Recycle-Bin confirmation, >300-char paths, and flag on/off behavior.
```

---

## Phase 3 — Feature Behaviour (Cleaner, Duplicates, Compare, Sync)

**Recommended model:** Gemini Helium (Low) *(upgrade to Medium if UI binding issues arise)*

```text
[Paste Shared Preamble]

Execute PHASE 3 only.

3.1 Shared DeletePreviewDialog
- Create one reusable DeletePreviewDialog control used by Cleaner, Compare, and Sync.
- Shows file list, sizes, totals, Recycle Bin status, and permanent-delete confirmation when required.

3.2 Cleaner (StorageCleanerService, CleanerViewModel)
- Use IPathSafetyGuard instead of any local IsProtectedFolder logic.
- Remove .bak, .old, and ~$ from automatic "Temp / Junk".
  - Move .bak and .old to "Backup & old files (review)", unchecked by default.
  - Skip ~$ (Office lock files) if open; do not auto-delete.
- Minimum file age: 24 hours since LastWriteTimeUtc (configurable in Settings). Skip files open by another process. Apply to BrowserCacheScanner too.
- "Empty folders" unchecked by default; never flag under system, Program Files, ProgramData, or AppData.
- Show per-file preview checkboxes before deleting; log only SucceededPaths.

3.3 Duplicates (DuplicatesViewModel, DuplicateScanCoordinator)
- Wire RuleSkipSystem to DuplicateScanOptions.IncludeSystemAndHidden = !RuleSkipSystem (default true). Toggling refreshes results.
- Wire RuleKeepNewest into auto-selection when groups load or refresh.

3.4 Compare (CompareViewModel, FolderComparisonService)
- Show DeletePreviewDialog before deleting from Folder A or B. Use ISafeDeleteService. Log only SucceededPaths.

3.5 Sync (SyncViewModel, FolderSyncService)
- Before DeleteExtra, show up to 15 paths and "and X more". Warn explicitly if destination has no Recycle Bin.
- Never delete extra files without explicit confirmation for that run.
- Accept a CancellationToken for per-file cancellation.

3.6 Schedules
- Disable/hide schedule controls with label "Manual only (auto-schedule coming soon)". Do not build a scheduler. Preserve any stored schedule values untouched.

Done when: Cleaner, Compare, and Sync previews/confirmations are tested using a fake ISafeDeleteService, and dotnet build / dotnet test pass.
```

---

## Phase 4 — Disk Writes & Database

**Recommended model:** Gemini Helium (Medium)

```text
[Paste Shared Preamble]

Execute PHASE 4 only.

4.1 VACUUM (CatalogueRepository.OptimizeStorageAsync, behind ScaledVacuum)
- Run full VACUUM only when freelist bytes >= 50 MB AND freelist pages >= 25% of total pages (both configurable settings).
- Otherwise run PRAGMA optimize; and PRAGMA wal_checkpoint(PASSIVE); (plus PRAGMA incremental_vacuum(200); if auto_vacuum is incremental).

4.2 hub-state.db Pragmas (LocalStateStore)
- PRAGMA synchronous=NORMAL in WAL mode. Document power-loss trade-off in docs/decisions.md (Recycle Bin is recovery, deletion log is audit).
- PRAGMA temp_store=MEMORY.
- Implement IDisposable to dispose locks cleanly.

4.3 Batched Deletion Log (behind BatchedDeleteLog)
- Add LogDeletedBatchAsync(IEnumerable<DeletionLogEntry>) writing all rows in a single transaction.
- Replace per-item loops in Cleaner and Compare.

4.4 Deletion Log Retention
- Keep 90 days and at most 10,000 rows. Prune once at startup in one batched transaction, never during deletes.

4.5 Temperature History (TrayService)
- Insert a temp_history row only when |delta| >= 2 C AND >= 30 minutes since last write for that drive.

4.6 Remove Cleaner Rescan
- After deletion, remove SucceededPaths from in-memory lists, recalculate totals, update summary. Do not re-walk the drive.

4.7 SettingsStore Singleton
- One locked in-memory SettingsStore with 500 ms debounced atomic save. Tray and window read from memory, never from disk.

Done when: migration, VACUUM threshold, atomic batch logging, and retention tests pass.
```

---

## Phase 5 — Verified Copy (WindowsCopyService)

**Recommended model:** Gemini Helium (High) — *`FILE_FLAG_NO_BUFFERING` sector-aligned I/O & crash-safe journaling*

```text
[Paste Shared Preamble]

Execute PHASE 5 only.

5.1 Unverified Copy
- Keep CopyFileEx; use COPY_FILE_NO_BUFFERING for files over 256 MB.

5.2 Verified Copy (behind SinglePassVerifiedCopy)
- Read source once in streaming loop with pooled 256 KB–1 MB buffer.
- Feed each chunk to IncrementalHash (SHA-256) and write to temp file in destination folder.
- Call FlushFileBuffers and close temp file.
- Re-open temp file with FILE_FLAG_NO_BUFFERING (sector-aligned buffer) and hash it from disk (bypassing Windows cache).
- Compare hashes. On mismatch, delete temp file and report failure.
- Rename temp file to final name only after hash match.

5.3 Preserve Metadata
- Copy creation time, last write time, attributes, and read-only flag. Add explicit test.

5.4 Temp File Journal & Cleanup
- Name temp files .~sdh_tmp-<guid>.
- Record each temp path in a journal table in hub-state.db before writing.
- On startup, delete journaled temp files that still exist and are not in use, then clear journal.

5.5 Cancellation
- Check CancellationToken between chunks. On cancel, close handles, delete temp file, and report cancelled (not failed).

Done when: corrupted destination byte test fails verification, metadata is preserved, and cancellation leaves no .~sdh_tmp files.
```

---

## Phase 6 — Startup, Crashes, and Logging

**Recommended model:** Gemini Helium (Medium)

```text
[Paste Shared Preamble]

Execute PHASE 6 only.

6.1 Startup Order (behind StartupRecoveryFirst)
- Run integrity checks before opening repository or LocalStateStore connections. Show a small splash while checks run. Use await in OnStartup, not background priority.

6.2 Non-Destructive Recovery
- Never delete catalogue.db. On integrity failure:
  1. Copy catalogue.db (and -wal/-shm) to backups/catalogue-corrupt-<utc>.db.
  2. Try VACUUM INTO a new file.
  3. If that fails, open bad file read-only and copy table-by-table, skipping bad rows.
  4. Swap in recovered file and notify user which drives need re-indexing when plugged in.
- Catch IOException and SqliteException and show a toast; nothing fails silently.

6.3 Single-Instance Safety
- Use _ownsSession flag set only after mutex creation and session marker write. Only the owning instance clears the marker on exit.

6.4 Window / Tray Close Behaviour
- Setting: "When I close the window" -> keep running in tray (default) or exit.
- If OperationProgressService.HasActive, prompt: "N tasks are running: Keep running in tray / Stop tasks and exit / Cancel."
- Exit only after cancellation completes and catalogue writer commits. Tray Exit uses the same check.

6.5 Unhandled Exceptions
- Build signature from exception type, message, and top 3 stack frames.
- If same signature repeats >3 times in 10s, or stack includes MeasureCore / ArrangeCore / LoadTemplateXaml / ApplyTemplate: log once with repeat counter, suppress repeated crash dialogs, show "This page failed to load" card ("Copy details"), navigate to Overview.
- Crash dialog shown at most once per signature per session.

6.6 Async Handlers
- Convert async void handlers (IndexDriveDialog, AssociateDriveDialog, OperationHandle.Tick, Click handlers) to Task-returning methods with try/catch.
- Add TaskExtensions.SafeFireAndForget(this Task, AppLogService?, Action<Exception>?) in Desktop/Services and use for every `_ = SomeAsync();`.
- Record "Index updated" only on success. Unsubscribe timer ticks in Dispose.

6.7 Cancellation Tokens
- Replace CancellationToken.None in Cleaner, Sync, and Compare with a token linked to Catalogue.LifetimeToken. Cancel between files, never mid-file delete. Report partial results.

6.8 Logging
- One log call per error (remove duplicate logging in App.LogError and handlers).
- Single locked StreamWriter, flushed every 1s and on exit.
- Redact message; redact stack once.
- Rate-limit: same message >20/min becomes "repeated N times".
- SQLite diagnostics at DBG only, off in Release.
- Rotate 5 x 2 MB; keep first error of each session in a separate non-rotating file.
- Add "Export diagnostics" button in Settings (creates local zip; zero auto-upload).

Done when: forced repeating exception produces one log entry with counter and no repeated dialogs, and dotnet build / dotnet test pass.
```

---

## Phase 7 — UI Threading and Theming

**Recommended model:** Gemini Helium (Medium)

```text
[Paste Shared Preamble]

Execute PHASE 7 only.

7.1 Accent Colours
- Build every accent-derived brush in one place (frozen). Remove duplicate accent keys from theme XAML or alias them in code.

7.2 Glass Accent
- Apply accent overrides in Glass, or disable the accent picker in Glass with note "Glass uses its own blue accent".

7.3 Theme Reloads
- React to WM_SETTINGCHANGE only for ImmersiveColorSet or SystemParameters.HighContrast changes. Debounce 300 ms. Re-apply only if resolved theme changed. Cache decoded background images by (path, lastWriteTime, monitorWidth).

7.4 Redraw on Theme Change
- Add ThemeService.ThemeChanged raised at end of Apply. Treemap, charts, file-type tiles, and badges subscribe weakly and call InvalidateVisual. Replace BadgeToneConverter with DynamicResource data triggers. Store tone strings in VMs, not brushes.

7.5 Contrast
- Replace hard-coded treemap colours with DangerBrush, SuccessBrush, WarnBrush. Add SuccessBrush to all five themes. Check foreground/background pairs against WCAG AA (4.5:1 for text).

7.6 High Contrast
- Map all *Color keys to SystemColors. Pair backgrounds with matching foregrounds. Hover must not hide text. Danger uses icon/border + colour. Title bar mode follows SystemColors.WindowColor brightness (including HC White). Check HC when toggled on.

7.7 ThemedDialog Base
- Create one ThemedDialog base (chrome / ApplyWindowChrome on SourceInitialized, SetResourceReference, Esc cancel, Enter default, centred on owner). Convert ShowPrompt, Associate, Connect cloud, and fourth dialog.

7.8 Light Glass
- Render backdrop with 2x blur radius overscan on each side and crop back. Use flat theme BgColor as fill, never blue.

7.9 Settings Preview Tiles & Missing Resource
- Bind preview tiles deliberately or note as fixed.
- Define SurfaceMutedBrush in all five themes.
- Add a UNIT TEST (not a fragile MSBuild task) asserting every StaticResource/DynamicResource key used in XAML exists in all five theme dictionaries.

Done when: theme resource unit test passes and switching all five themes updates Analyzer treemap without reload.
```

---

## Phase 8 — Performance

**Recommended model:** Gemini Helium (Medium)

```text
[Paste Shared Preamble]

Execute PHASE 8 only.

8.1 Duplicates Freeze
- Coordinator publishes groups in batches every 250 ms or 500 items via RangeObservableCollection.
- DuplicatesViewModel filters only new items, rebuilds fully only on tab/filter change, and keeps running sum totals.

8.2 Memory Leaks
- Use named event handlers. Unsubscribe and call Messenger.UnregisterAll(this) in OnEvictedFromCache for every page VM that subscribes in its constructor.

8.3 Tray Polling
- Share one HealthMonitor between window and tray. Poll only awake drives (check power state or skip no-I/O in last 10 min). Interval by profile: Low 30 min, Balanced 10 min, High 5 min. Read settings from memory.

8.4 Glass Blur Cache
- Rebuild only when size changes >10%, DPI changes, background/blur radius changes, or image changes. Log LastRenderMs; fall back to flat frost if >30 ms.

8.5 Path Search
- Make folder-name matching opt-in ("Match in folder names"). Cap seed folders at 50 and path matches at 5,000 rows. Run name-only query first for instant results.

8.6 Search Spinner
- Assign an ID to each search; only the newest search may clear IsLoading or complete the progress strip.

8.7 Hashing I/O Cap (behind HashingIoCap)
- Apply read-speed cap ONLY to full content hashing (never metadata scans / USN updates). Off by default; configurable setting "Limit disk read speed during hashing" (suggested: 150 MiB/s SSD, 50 MiB/s HDD).

8.8 Executable Size & RAM Estimate
- PublishReadyToRun=true, PublishReadyToRunComposite=false, EnableCompressionInSingleFile=true. Record startup time and private working set vs composite in docs/baseline.md.
- Pass real window size and DPI to EstimateRamMb instead of 1440x900 @ 1.0.

Done when: dotnet build / dotnet test pass and benchmark results are recorded in docs/baseline.md.
```

---

## Phase 9 — Tests, Benchmarks, Manual Checklist & Legacy Cleanup

**Recommended model:** Gemini Helium (Low) *(use Medium if fixing complex test failures)*

```text
[Paste Shared Preamble]

Execute PHASE 9 only.

9.1 Automated Unit & Integration Tests (dotnet test)
- PathSafetyGuard (real safety-rules.json, missing config fail-closed, junctions/symlinks, Documents\report.bak, %TEMP% >24h, extension exception).
- SafeDeleteService (RequiresPermanentConfirmation, >300 char paths, never claims blocked as succeeded).
- StorageCleanerService (.bak/.old/~$ excluded, 24h min age, empty folders unchecked).
- DuplicatesViewModel (RuleSkipSystem, RuleKeepNewest).
- CatalogueRepository.OptimizeStorageAsync (no VACUUM below thresholds).
- LocalStateStore (atomic LogDeletedBatchAsync rollback on mid-batch failure).
- Migrations (empty, legacy, newer-version refused).
- WindowsCopyService (byte/timestamp match, corrupted byte fails, cancel leaves no temp file).
- Feature flags (both states).
- Theme test (all 5 themes load every page with PresentationTraceSources=Error; no binding/resource errors).

9.2 Benchmark / Profiling Scripts (separate from blocking dotnet test)
- 20,000-group duplicate scan frame-time target (<50 ms).
- 50 navigations WeakReference leak check.
- 10-minute idle minimized Low-mode check (<0.5% CPU, no WMI starts).

9.3 Manual Hardware Checklist (record in docs/manual-test-results.md)
- USB stick without Recycle Bin (Cleaner, Compare, Sync confirmation).
- Network share & external HDD (with and without Recycle Bin).
- Drive pulled mid-copy (clean failure, temp file cleaned next start).
- OneDrive online-only files (not hydrated or deleted by Cleaner).
- Windows 10 & Windows 11, 4K @ 150% scaling.

9.4 Legacy Cleanup (ONLY after 9.1–9.3 pass)
- Remove legacy Microsoft.VisualBasic / RecycleBinService fallback path and mark SafeDeleteService default true (or remove flag).

9.5 Final Report
- Run dotnet build and dotnet test. Summarize modified/added files, feature flags and defaults, test results, manual checklist status, and deviations logged in docs/decisions.md.
```
