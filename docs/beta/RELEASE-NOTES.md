# Smart Disk HUB Beta (`0.9.0-beta.1`) — Release Notes

## What's New in 0.9.0-beta.1
- **RAM & SQLite Performance Optimization**: Lightweight DI container, profile-based SQLite cache/mmap/reader budgets (`Low` / `Balanced` / `High`), FTS5 trigram + prefix `<3`-char search, and virtualized `DataGrid`s.
- **UI & Theme Polish**: All 4 themes (`Flat Dark`, `Flat Light`, `Glass Dark`, `Glass Light`), Windows 11 Snap Layouts, 960px responsive layouts, and automated WCAG 4.5:1 contrast enforcement.
- **Settings → Appearance**: Custom background (Default, Solid, Image with EXIF rotation, monitor-aware decode, WebP detection), Dim (0–80%), Blur (0–40 px), Card Opacity (40–90%), and Reduce Transparency support.
- **Unified ProgressStrip**: Live throttled progress across indexing, search, compare, duplicate scans, transfers, cleaner, analyzer, and sync, with Taskbar & 63-char Tray tooltip integration.
- **Duplicate Finder Modes & Safe Delete**: `Instant`, `Quick` (4K+4K), `Balanced` (16×64K, default), and `Exact` (full SHA-256) modes; SQLite hash cache keyed by `(volume_serial, file_id)` on NTFS/ReFS and `(volume_serial, relative_path)` on FAT32/exFAT; non-negotiable SHA-256 verification before delete; `IFileOperation` Recycle Bin send & exact Shell namespace restore.
- **Beta Stability**: Global crash dialog, startup `quick_check` / unclean-shutdown `integrity_check`, `hub-state.db` corruption backup, and redacted diagnostic zip export.

## Code Signing & SmartScreen Notice
- **Signing status**: This beta build is **unsigned** (self-contained single-file `win-x64`).
- If Windows SmartScreen appears: click **More info** → **Run anyway**.

## Network & Privacy Disclosure
- When **Check for updates (GitHub Releases)** is enabled in Settings → About, the app checks GitHub Releases for newer beta builds.
- This is the **only** automatic network call. There is **no hidden telemetry**.
- Logs and diagnostic reports redact file names, full paths, and Windows account names.

## How to Report Issues
1. Open **Settings → About** and click **Save diagnostic report** (saves a redacted `.zip` to your Desktop).
2. Click **Send feedback** to open a prefilled GitHub issue, and drag the `.zip` into the issue if helpful.
