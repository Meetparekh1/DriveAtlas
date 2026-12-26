# Smart Disk HUB — v0.0.2 development build

Windows desktop app using C# / .NET 10, WPF / XAML, MVVM and SQLite.
Includes a persistent metadata catalogue, filtered search, offline browsing, duplicate detection, drive health, a copy queue and catalogue backup and restore.

Double-click Start_SmartDiskHub.cmd in this project folder. It opens a local v0.0.2 build under `.local`. The launcher builds a separate copy when source files change and reuses that copy on later launches. Build files stay in `.local\build`. The launcher uses the .NET 10 SDK and runtime already installed on this PC.

Close the app before applying a source update. The first launch after code changes takes longer while it builds; unchanged launches skip the build. Source builds may restore missing development packages from nuget.org. The updater never removes the catalogue in LocalAppData.

## Save and use an offline catalogue

1. Connect the drive. Windows device notifications trigger a refresh. Use **Refresh drives** whenever you need to check again. When several new drives appear, the app asks which to catalogue and shows a progress row for each selected drive.
2. Accept the catalogue prompt for a newly detected drive, or select **Update folder/file catalogue** on its card. The first scan publishes a preview of up to two levels and 5,000 entries while the full scan continues.
3. Open **Catalogue search** to search all saved drives, filter files/folders or a specific drive, and browse indexed folders.
4. Disconnect the drive and restart the app. Its results remain available with the **OFFLINE CATALOGUE** status.

Index updates are transactional. If access fails or indexing is cancelled, the preceding saved catalogue is retained.
Full indexing reads each directory once and shows running file, folder and skipped-location counts. A single metadata scan runs at a time. The scanner uses Windows background thread priority for its filesystem reads.
The scan bar estimates time remaining when a previous catalogue supplies a file count. A new drive shows an animated bar and “Estimating remaining time” because a reliable total is unavailable without reading the drive twice.

Catalogue size scales with the number of folders/files and name lengths, not the drive's byte capacity. Schema version 3 stores a compact hierarchy: integer volume/parent references, one copy of each name and integer timestamps. Older Phase 2 catalogues remain searchable and are converted on the next index update; the app then reclaims unused database pages. This avoids repeating full and parent paths in every row.

The current catalogue schema is version 9. A full scan commits batches of 10,000 entries into a pending generation. Search reads the previous saved generation until the scan publishes. A resumed scan reuses committed entries and removes paths it does not see during that run. On NTFS, the app tries the USN journal before starting a full scan. The first complete scan establishes a checkpoint when Windows exposes the journal. Permission failures, journal wrap or reset, and changes the app cannot safely reconcile cause a full scan. Before a schema upgrade, SQLite creates a compact `VACUUM INTO` backup under `%LocalAppData%\SmartDiskHub\backups`.

The catalogue records unreadable locations with their error reason and marks default Windows system folders as excluded. Search is loaded in 500-result keyset pages; use **Load more results** to continue.

Exact file and folder names appear before partial matches. Search runs 400 ms after typing stops. Queries shorter than three characters match names without expanding matching folders. Search, paging and saved-folder browsing show a spinner and elapsed time while loading. After a comparable request completes, the app can estimate remaining time on a later request. You can cancel or submit a new search while a request is active.

For development validation and updating without opening a window:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools/Update-App.ps1 -Verify
```

Build artifacts stay under the ignored `.local` project folder. The ZIP is only a backup/export option.

## Read drive health

Open **Drive health** and select **Read drive health**. NVMe drives can expose their controller SMART / Health log, including temperature, spare capacity, estimated endurance used, power on hours and media errors. Other supported devices can report Windows SMART failure prediction. Drives without usable telemetry show **Unavailable**. Health readings are from the current check and are kept in memory.

## Copy files and manage the catalogue

Open **Duplicates**, select the indexed drives and minimum file size, then choose a mode.

| Mode | What you get |
|---|---|
| ⚡ Instant | Potential matches from indexed sizes and cached first blocks. No live file checks. Refresh the catalogue if files have changed. |
| 🚀 Quick | Likely matches after comparing the first 4 KiB and up to five 16 KiB samples from remaining candidates. |
| 🔍 Fast | Greater confidence with up to sixteen more 64 KiB samples. |
| 🛡️ Full | Verified groups after reading every byte of remaining candidates with SHA-256. |

Use **Verify selected group** before acting on a potential match. Other groups stay in the list. **Only matches across different drives** hides groups found on just one drive.

### Drive protection

In **Settings → Protection**, choose a profile and save. The next scan uses the new settings.

| Profile | Default duplicate payload limit | Readers per internal SSD |
|---|---|---:|
| Balanced (default) | Uncapped in foreground, 48 MiB/s in background or under competing disk activity | 4 |
| Performance | Uncapped | 6 |
| Eco | 64 MiB/s | 2 |
| Preservation | 16 MiB/s | 1 |

Rotating and unknown media use one reader in path order. External SSDs use at most two. A custom read limit overrides the profile rate. Thermal and background limits can lower it. Limits are shared across duplicate readers with short bursts possible. Metadata enumeration is paced in batches. The payload rate does not cap SQLite, copies, Windows caching or other applications.

- **Temperature** is checked at scan start and about every five seconds while scanning live files. The configured pause point defaults to 60 °C, lowered if a readable device warning is lower. This is an app preference. Check your model's operating specifications. Within 5 °C of the limit the app caps payload reads at 16 MiB/s. At the limit it pauses cooperatively and waits for a reading at least 5 °C cooler. A missing sensor cannot trigger a new stop. If evidence of cooling is lost while stopped, use Pause to cancel. Device calls and catalogue transactions already in progress can finish first.
- **Sleep protection** skips drives Windows reports asleep during discovery. Windows and device drivers may still wake devices while enumerating hardware. Preservation with this option loads the saved catalogue on startup and leaves discovery to manual Refresh. Instant can use saved offline volumes. Starting a live scan, navigating to a file or refreshing devices can access the drive.
- **Drive activity** at the bottom shows elapsed time and process I/O during the latest operation, including overlapping app activity. Duplicate payload counters exclude metadata and database operations. Cache hits count lookups across passes. Displayed device totals count all applications on selected disks between available polls. They are not NAND wear measurements. Missing counters appear as unavailable. The activity panel retains the last summary until the next operation.
- **Indexing** is metadata-only by default. Performance can prepare first-block fingerprints after a full index. NTFS journal updates invalidate changed and deleted paths without rereading unrelated file contents. Full catalogue updates check a rotating slice of up to 1,024 fingerprint rows for obsolete entries. SQLite can reuse released pages. Manual compaction previews reusable space and asks before rewriting.
- **Verification** reuses a saved large-file digest only with a matching NTFS journal identity, file reference and change number on a supported live volume. If that evidence is unavailable, Full reads surviving files again. Selected-group verification always reads every byte. Resume reuses completed samples and restarts grouping. A size and timestamp match alone can leave stale screening samples when timestamps are preserved.

- Open **Copy**, select **Add files**, choose a destination and set the conflict action. The source address stays visible; all selected files appear in the queue. Invalid or unavailable source and destination paths show an error beside the controls before copying starts. Select **Start queue** to copy in order. **Pause**, **Resume** and **Cancel** apply to the current run. A file becomes visible at its final path after its copy and any requested SHA-256 verification succeeds. Files already published stay in the destination when the queue stops.
- Open **Settings** to create a catalogue backup or restore a schema 9 backup. Restore checks database integrity and takes a safety backup of the current catalogue first. Catalogue backups contain the indexed database. The app password and theme are stored separately.
- Open **Settings → App lock** to set or change a PIN (at least four digits) or password (at least eight characters). Existing passwords continue to work through **Use password**. The keypad accepts keyboard and number-pad input. A correct entry unlocks automatically after typing stops; Enter and Unlock still work. Use **Lock now** for manual locking.
- **Settings → Appearance** lets you select a theme, a normal or blurred background, or a local image. Custom images are blurred and shaded for text readability. It also controls Windows sign-in startup and the inactivity timeout. Automatic locking defaults to Never. It waits for busy operations and modal dialogs to finish. The lock controls access through the app. The SQLite catalogue remains readable to software with access to the underlying file.
- Unexpected errors and tool failures are recorded in `%LocalAppData%\SmartDiskHub\errors.log` (or beside a custom catalogue). The log rotates after 2 MB. The app attempts one restart after a fatal exception; a second failure stops recovery to avoid a restart loop. Settings retain a backup copy for recovery after an interrupted write.
- Edit excluded folder names or run **Compact catalogue** in **Settings**. The initial exclusion list includes `.git` and `node_modules`. Windows system directories remain excluded, and cloud placeholders keep their saved metadata without downloading contents.
- Expand **Drive details** and select **Manage catalogue** to set a nickname or forget a saved volume or drive catalogue.

## Release package and benchmarks

For a PC without .NET, use `SmartDiskHub-Setup-v<version>-win-x64.exe`. The setup wizard includes the .NET Desktop Runtime and defaults to `%LocalAppData%\Programs\Smart Disk HUB`. It creates desktop and Start menu shortcuts. Re-run a newer setup to update the app. The catalogue and settings are stored separately in `%LocalAppData%\SmartDiskHub`.

To build the setup on a development machine with Inno Setup installed, run `tools/Build-Installer.ps1`. Use `-Compiler` to supply the path to `ISCC.exe` if it is outside the default locations.

Extract the Windows x64 ZIP and open `SmartDiskHub.exe`. The package uses the installed .NET 10 Desktop Runtime and the usual LocalAppData catalogue. To build a ZIP and SHA-256 checksum locally, run `tools/Package-App.ps1`. The workload and measured timings are in [BENCHMARKS.md](BENCHMARKS.md).

## Included

- Domain / Application / Infrastructure / Desktop / Tests boundaries.
- Reference-inspired light and dark themes, blue navigation, rounded storage cards and a themed catalogue table. Theme buttons remain available alongside Settings.
- Internal, External, All and saved/offline catalogue views.
- Read-only drive/volume metadata discovery through Windows APIs and WMI.
- Conservative evidence-based identity matching; ambiguous identities require explicit association.
- Local SQLite database, first migration, WAL, bounded single-writer queue and independent reader connections.
- Persistent disk records and retained volume incarnations. Discovery failures do not delete catalogues.
- Transactional folder/file metadata indexing that does not open file contents.
- Search filters for files, folders and saved drives, with up to 2,000 browse results or 500 search results per query.
- Folder browsing and clearly marked offline results after disconnecting or restarting.
- Tests for identity changes, ambiguity, concurrent writes, schema refusal and catalogue recovery.

## Build and run

Requirements: Windows, .NET SDK 10.0.405 (or compatible 10.0 patch), Visual Studio Community with .NET desktop development if using the IDE.

```powershell
dotnet restore SmartDiskHub.sln
dotnet build SmartDiskHub.sln -c Release --no-restore -m:1
dotnet test SmartDiskHub.sln -c Release --no-build --no-restore
dotnet run --project src/SmartDiskHub.Desktop -c Release --no-build
```

Open SmartDiskHub.sln in Visual Studio, or run the commands from this folder.
The SDK is pinned to .NET 10; .NET 11 can remain installed.

For an isolated preview, pass a data folder:
```powershell
dotnet run --project src/SmartDiskHub.Desktop -c Release --no-build -- --data-dir .local\preview-data
```

Default live catalogue: %LOCALAPPDATA%\SmartDiskHub\catalogue.db.
The app reads hardware metadata on launch or refresh. Catalogue updates read file and folder metadata. Duplicate detection and copying read file contents when requested.
Keep the database outside actively synced folders. Source files may live in this project folder.

## Current limits

Content search remains outside this release. USN updates fall back for unsupported journal formats, directory structure changes, hard links and paths that cannot be resolved safely. A full fallback still builds an isolated generation so it can be paused and published safely.
Search covers saved names and paths. Index updates are manual and currently catalogue every readable letter-mounted volume on the selected drive.
The hardware illustration is a vector placeholder for the final product thumbnails.
Connection type may be Unknown when Windows does not establish bus ancestry.
Only readable letter-mounted volumes are discovered in this first adapter; mounted-folder-only, dynamic/spanned/virtual layouts and unmounted partitions need a richer adapter.
An explicit manual association updates the selected hardware catalogue; review it before confirming.
A stable full-drive identity cannot be guaranteed for hardware that supplies duplicate or unreliable identifiers.
Weak identities require confirmation again after refresh. Device notifications are debounced, and manual refresh is also available.

## Verification

See PHASE_1_STATUS.md, PHASE_2_STATUS.md and V0_0_2_IMPLEMENTATION.md for build results and remaining validation.

## Working on an 8 GB PC

Build with `-m:1` and avoid running multiple build hosts and large content scans together. The generated workload in [BENCHMARKS.md](BENCHMARKS.md) measures one local environment. It does not establish memory limits or large catalogue performance.

## Project map

- src/SmartDiskHub.Domain: immutable records and identity rules.
- src/SmartDiskHub.Application: contracts and refresh use case.
- src/SmartDiskHub.Infrastructure: Windows discovery and SQLite.
- src/SmartDiskHub.Desktop: WPF screens, theme resources and presentation.
- tests/SmartDiskHub.Tests: meaningful identity/persistence coverage.

Core operation needs no paid API or service. Restore packages from nuget.org; runtime discovery and cataloguing stay local.


