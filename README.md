# Smart Disk HUB (DriveAtlas) — v4.4

Windows desktop app built with **C# / .NET 10, WPF / XAML, MVVM, and SQLite**.
Includes an offline metadata catalogue with FTS5 trigram search, duplicate finder with Recycle Bin restore, drive health monitoring, folder compare/sync, storage cleaner, disk analyzer, copy queue, and customizable appearance themes.

## Download

- **v4.4 Windows x64 standalone executable:** [`releases/SmartDiskHub-v4.4-win-x64.exe`](releases/SmartDiskHub-v4.4-win-x64.exe) (67.5 MB, self-contained — **no .NET 10 runtime required**).
- User catalogue and settings are stored separately in `%LocalAppData%\SmartDiskHub`, so updating never deletes your saved data.

## Easy Update on PC

Whenever a new version is pushed to GitHub, double-click **`Update_From_GitHub.cmd`** in the project folder. It runs `git pull --ff-only` and then launches **`Start_SmartDiskHub.cmd`**, which automatically rebuilds when source files change and opens the updated app.

To clone for the first time:
```powershell
git clone https://github.com/Meetparekh1/DriveAtlas.git
```

## What's New in v4.4

### Performance & RAM Optimization
- Replaced `Host.CreateApplicationBuilder()` with lightweight `ServiceCollection` and rolling `AppLogService` (5 MB × 3 with path redaction).
- Shared `SqliteBudgetProfile` (`Low` 8 MB, `Balanced` 32 MB, `High` 128 MB) with reserved interactive reader and `PRAGMA shrink_memory`.
- SQLite **schema v10** with `name_norm`, FTS5 trigram search (`catalogue_nodes_fts`), and materialized folder-scope CTE.
- Focused page ViewModels with `AppWorkspace` and `ShellViewModel` LRU page cache (`1/2/4`), plus virtualized `DataGrid`s.
- See [`docs/perf/ram.md`](docs/perf/ram.md) and [`BENCHMARKS.md`](BENCHMARKS.md).

### UI, Sidebar Rail & Appearance
- Collapsible 64 px icon rail with accent bar and tooltips, Windows 11 Snap Layouts support, work-area maximize handling, and responsive 960 px layouts.
- Automated WCAG 4.5:1 `ContrastEnforcementService`.
- **Settings → Appearance**: Default / Solid / Image backgrounds (EXIF orientation, monitor-aware decode, WebP probe), Dim (0–80%), Blur (0–40 px), Card Opacity (40–90%), Reset appearance, and `FollowWindows`/`On`/`Off` Reduce transparency.

### Unified ProgressStrip
- Centralized `OperationProgressService` with `ProgressStrip`, Windows taskbar progress (`TaskbarItemInfo`), tray tooltip, and nav badges wired across indexing, duplicates, transfers, search, compare, cleaner, analyzer, and sync.

### Duplicate Finder & Safe Recycle Bin Restore
- Four scan modes: **Instant**, **Quick** (4K + 4K), **Balanced** (16×64K, default), and **Exact** (full SHA-256).
- Topology-aware parallel readers via `WindowsStorageTopology`.
- Persistent SQLite `duplicate_hash_cache` keyed by `(volume_serial, file_id)` on NTFS/ReFS and `(volume_serial, relative_path)` on FAT32/exFAT.
- Safety-first deletion: only full-SHA-256 verified groups can delete; kept copy is re-hashed and target size/mtime are re-checked before moving to Recycle Bin via COM `IFileOperation`.
- Exact Shell Recycle Bin restore support.

### Stability & Recovery
- Global exception handlers with crash dialog and diagnostic report zip (`DiagnosticReportService`).
- `StartupRecoveryService` with `running.lock`, SQLite `quick_check` / `integrity_check`, and automatic backup before recovery.
- Optional `CheckForUpdates` setting and Windows startup registration.

## Project Structure

- `src/SmartDiskHub.Application` — contracts and duplicate detection logic
- `src/SmartDiskHub.Domain` — drive models, health, filters, and SQLite budget profile
- `src/SmartDiskHub.Infrastructure` — SQLite catalogue, scanner, USN journal, WMI/SMART health, copy/sync/cleaner services
- `src/SmartDiskHub.Desktop` — WPF views, view models, themes, controls, and desktop services
- `tests/SmartDiskHub.Tests` — unit and integration test suite
- `tools/` — updater, packaging, installer, and benchmark utilities
- `docs/` — security, performance, and release notes
- `releases/` — downloadable Windows `.exe` builds

## Build from Source

Requirements: Windows, **.NET 10 SDK**.

```powershell
dotnet restore SmartDiskHub.sln
dotnet build SmartDiskHub.sln -c Release --no-restore -m:1
dotnet test SmartDiskHub.sln -c Release --no-build --no-restore
dotnet run --project src/SmartDiskHub.Desktop -c Release --no-build
```

To build a portable single-file `.exe`:
```powershell
dotnet publish src/SmartDiskHub.Desktop/SmartDiskHub.Desktop.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o releases
```

## Documentation

- [CHANGES.md](CHANGES.md) — detailed v4.4 change summary
- [BENCHMARKS.md](BENCHMARKS.md) — workload and timing benchmarks
- [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) — third-party licenses
- [docs/SECURITY.md](docs/SECURITY.md) — security notes
- [docs/beta/KNOWN-ISSUES.md](docs/beta/KNOWN-ISSUES.md) — known issues
