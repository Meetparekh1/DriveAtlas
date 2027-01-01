<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="src/SmartDiskHub.Desktop/Assets/SmartDiskHub.png">
    <source media="(prefers-color-scheme: light)" srcset="src/SmartDiskHub.Desktop/Assets/SmartDiskHub-light.png">
    <img src="src/SmartDiskHub.Desktop/Assets/SmartDiskHub.png" alt="Smart Disk HUB Icon" width="96" height="96">
  </picture>
</p>

# Smart Disk HUB (DriveAtlas) — v1.0.4

A fast, safety-first Windows desktop app built with **C# / .NET 10, WPF / XAML, MVVM, and SQLite** to help you organize, search, clean, verify, and protect every drive you own — even when external drives are unplugged.

---

## How This App Helps You

- **Find files on unplugged drives instantly:** Smart Disk HUB builds a lightweight offline catalogue of your internal and external drives. Search by name, type, or path in milliseconds without plugging in old USB sticks or HDDs.
- **Reclaim wasted space safely:** Detect exact duplicate files across drives using SHA-256 verification and review disk usage with an interactive treemap analyzer — without risking accidental permanent deletion.
- **Protect your data by default:** Centralized safety rules block system and personal folders (`Documents`, `Desktop`, `OneDrive`, `.ssh`, `.git`, etc.), deletions route through the Windows Recycle Bin when supported, and previews show what will happen before anything is removed.
- **Monitor drive health & temperatures:** Keep an eye on SMART status and drive temperatures from the dashboard or system tray, with smart idle-drive skipping so sleeping HDDs aren't woken unnecessarily.
- **Clean junk carefully:** Scan temporary files, caches, and old logs with safe defaults (24-hour minimum age, locked/Office temp file skipping, and optional categories unchecked by default).
- **Compare, sync & copy reliably:** Diff folders side-by-side, preview sync changes before running, and queue large transfers with optional single-pass verified SHA-256 copying and crash-safe temp-file journaling.
- **Gentle on RAM & SSDs:** Tuned `Low`, `Balanced`, and `High` performance profiles limit SQLite cache, background scan concurrency, and disk writes.

---

## Key Features

| Feature | What It Does |
| :--- | :--- |
| **Offline Catalogue & FTS5 Search** | Indexes files and folders into SQLite (`schema v10`) with instant FTS5 trigram search, prefix matching, and optional folder-name matching. |
| **Duplicate Finder** | Four scan modes — **Instant**, **Quick** (4K + 4K), **Balanced** (16×64K, default), and **Exact** (full SHA-256) — with topology-aware parallel reading, persistent hash caching, and safe rules (`Skip System`, `Keep Newest`). |
| **Safe Delete & Recycle Bin Restore** | Only full-SHA-256 verified duplicate groups can be deleted; kept copies are re-hashed and target size/mtime are re-checked before sending to the Recycle Bin via COM `IFileOperation`, with exact Shell restore support. |
| **Disk Analyzer** | Visual treemap and breakdown of what is taking up space across your drives. |
| **Folder Compare & Sync** | Compare two folders side-by-side and sync safely with explicit confirmation before removing extra destination files. |
| **Storage Cleaner** | Finds reclaimable temporary/cache files with age guards, lock checks, and preview dialogs before removal. |
| **Drive Health & Activity** | WMI/SMART health monitoring with shared `HealthMonitor`, throttled temperature history logging, and live tray notifications. |
| **Verified Transfers** | Copy queue with optional streaming SHA-256 + unbuffered readback verification, timestamp preservation, and orphaned temp-file recovery on startup. |
| **Notification Center** | Live bell icon with unread count badge (`9+`), severity coloring, dynamic tooltip, filter pills (`All`, `Unread`, `Alerts`, `Info`), pinned drive health attention banner, active background operations, per-item unread dots, category tags, relative timestamps, copy details, dismiss (`×`), and click-to-navigate links. |
| **Themes & Appearance** | Five themes (`Dark`, `Light`, `Glass`, `GlassDark`, `HighContrast`) with WCAG 4.5:1 contrast enforcement, customizable wallpapers (including the **Glass Light** default wallpaper), Dim (0–80%), Blur (0–40 px), Card Opacity (40–90%), and `FollowWindows` / `On` / `Off` transparency controls. |
| **Unified Progress & Tray** | Centralized `ProgressStrip`, Windows taskbar progress bar, tray tooltip, and live navigation badges across all tools. |
| **Stability & Recovery** | Global exception guard, redacted rolling logs (`5 × 2 MB`), crash-safe diagnostic `.zip` export, startup splash screen, `running.lock` detection, and automatic SQLite backups before recovery or migration. |

---

## What's New in v1.0.4

- **Enhanced Notification Center:** Upgraded the header bell icon and popover with unread count badge (`9+`), severity-tinted icon/badge, dynamic tooltip, filter pills (`All`, `Unread`, `Alerts`, `Info`), `Mark read` / `Clear` actions, pinned drive health attention banner, active background operations list, category badges, per-item unread indicators, relative timestamps (full date/time on hover), copy details, per-item dismiss (`×`), and click-to-navigate buttons.
- **Version bumped to `1.0.4`:** Updated `Version`, `AssemblyVersion`, `FileVersion`, and `InformationalVersion` in `Directory.Build.props` so existing PCs clearly identify the upgrade.
- **True Single-File Portable EXE:** Documented `-p:IncludeNativeLibrariesForSelfExtract=true` so all native WPF and SQLite DLLs are bundled inside the standalone executable.
- **Setup Installer Wizard:** Built with Inno Setup 6 (`tools/Build-Installer.ps1`) to provide a full Windows installation wizard with shortcuts, Add/Remove Programs entry, and clean upgrades over older versions.

## What's New in v1.0.0

- **Version 1.0.0 release:** Removed beta branding across the app window, crash dialog, and diagnostics; bumped solution version to `1.0.0`.
- **Full Phase 0–9 hardening overhaul:**
  - Config-driven feature flags (`config/feature-flags.json`) and fail-closed path safety rules (`config/safety-rules.json`).
  - Transactional SQLite migration framework with pre-migration backups (including `-wal`/`-shm` sidecars) and protection against opening newer schemas.
  - Centralized `ISafeDeleteService` with Recycle Bin probe, `>260`-char staging support, and shared `DeletePreviewDialog`.
  - Low-write storage tuning: batched atomic deletion logs, scaled `VACUUM` thresholds, debounced atomic settings saves, and throttled temperature history writes.
  - Optional single-pass verified copy with `temp_file_journal` cleanup on recovery.
  - Complete UI overhaul: **Glass Light** default wallpaper, refined Settings gear & sub-navigation, clean multi-column search boxes, `ThemedDialog`, live notifications, and faster startup (`OpenMainWindow()` before background init).
  - Self-contained single-file `win-x64` publish tuning (`ReadyToRun`, single-file compression when self-contained).
- **Cleaned up repository:** Removed legacy `v4.4` release executable and obsolete local release artifacts.

See [`docs/PHASE_0_TO_9_SUMMARY.md`](docs/PHASE_0_TO_9_SUMMARY.md) for the complete technical changelog.

---

## Safety, Privacy & Data Storage

- **100% local & offline:** Your file catalogue, settings, and hash cache stay on your PC in `%LocalAppData%\SmartDiskHub` — nothing is uploaded anywhere.
- **Updating keeps your data:** Because user data lives outside the install/app folder, updating never deletes your saved catalogue or settings.
- **Redacted diagnostics:** Logs and exported diagnostic `.zip` reports automatically redact file paths, usernames, and saved PIN hashes.
- **Rollback-friendly:** Experimental/hardening behaviors are controlled via `config/feature-flags.json`, kept beside `SmartDiskHub.exe`.

---

## Getting Started & Easy Update

### First-Time Clone
```powershell
git clone https://github.com/Meetparekh1/DriveAtlas.git
```

### Easy Update on PC
Double-click **`Update_From_GitHub.cmd`** in the project folder. It runs `git pull --ff-only` and launches **`Start_SmartDiskHub.cmd`**, which automatically rebuilds when source files change and opens the updated app.

### Performance Modes
- **Low** — best for PCs with 8 GB RAM or less (8 MB SQLite cache, 30 min health interval).
- **Balanced** — default for most PCs (32 MB SQLite cache, 10 min health interval).
- **High** — faster indexing/queries on high-RAM systems (128 MB SQLite cache, 5 min health interval).

---

## Build from Source

**Requirements:** Windows 10/11 (x64) and **.NET 10 SDK**.

```powershell
dotnet restore SmartDiskHub.sln
dotnet build SmartDiskHub.sln -c Release --no-restore -m:1
dotnet test SmartDiskHub.sln -c Release --no-build --no-restore
dotnet run --project src/SmartDiskHub.Desktop -c Release --no-build
```

To publish a **true self-contained** single-file `win-x64` executable (bundles all native WPF & SQLite DLLs, no .NET runtime required):
```powershell
dotnet publish src/SmartDiskHub.Desktop/SmartDiskHub.Desktop.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/win-x64
```

To build the **Windows Setup Installer wizard** (requires Inno Setup 6):
```powershell
.\tools\Build-Installer.ps1 -OutputDirectory .\releases
```

---

## Project Structure

- `src/SmartDiskHub.Domain` — drive models, health, filters, SQLite budget profile, feature flags, and path safety guard
- `src/SmartDiskHub.Application` — service contracts, safe-delete interfaces, and duplicate detection logic
- `src/SmartDiskHub.Infrastructure` — SQLite catalogue & migrations, scanner, USN journal, WMI/SMART health, safe delete, copy/sync/cleaner services
- `src/SmartDiskHub.Desktop` — WPF views, view models, themes, controls, appearance, tray, and recovery services
- `config/` — external `feature-flags.json` and `safety-rules.json`
- `tests/SmartDiskHub.Tests` — unit, integration, theme/layout, and verification tests
- `tools/` — updater, packaging, installer, and benchmark scripts
- `docs/` — architecture decisions, security notes, performance docs, and phase summaries

---

## Documentation

- [CHANGES.md](CHANGES.md) — v1.0.0 release summary
- [docs/PHASE_0_TO_9_SUMMARY.md](docs/PHASE_0_TO_9_SUMMARY.md) — full Phase 0–9 engineering changelog
- [docs/SECURITY.md](docs/SECURITY.md) — security model and notes
- [docs/perf/ram.md](docs/perf/ram.md) — RAM optimization measurements
- [docs/perf/modes.md](docs/perf/modes.md) — performance mode details
- [docs/manual-test-results.md](docs/manual-test-results.md) — hardware/OS test checklist
- [BENCHMARKS.md](BENCHMARKS.md) — workload and timing benchmarks
- [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) — third-party licenses

---

## License

This project is licensed under the [MIT License](LICENSE).
