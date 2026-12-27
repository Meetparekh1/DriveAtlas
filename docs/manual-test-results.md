# Phase 9.3 Manual Hardware Test Checklist

> **Important:** Phase 9.4 (removing the legacy `Microsoft.VisualBasic` / `RecycleBinService` fallback path and flipping `SafeDeleteService` default to `true`) is **gated** on completing and signing off every item in 9.1, 9.2, and 9.3.

**Date Started:** 2026-12-27  
**Overall Status:** `PENDING` (requires physical hardware and multi-OS test devices)

---

## Test Environment

| Field | Value |
| :--- | :--- |
| Windows 10 Build | _TBD_ |
| Windows 11 Build | _TBD_ |
| Display / DPI | _TBD (verify 4K @ 150% scaling)_ |
| USB Stick (FAT32 / exFAT, no Recycle Bin) | _TBD_ |
| External HDD (NTFS, with & without Recycle Bin) | _TBD_ |
| Network Share (`\\server\share`) | _TBD_ |
| OneDrive Folder (Files On-Demand enabled) | _TBD_ |

---

## Checklist

| # | Scenario | Steps | Expected Result | Status | Notes / Evidence |
| :--- | :--- | :--- | :--- | :--- | :--- |
| 1 | **USB stick without Recycle Bin — Cleaner** | Insert FAT32/exFAT USB stick containing test `.tmp` files (>24h old). Run Cleaner scan & delete with `SafeDeleteService=true`. | `DeletePreviewDialog` warns the drive has no Recycle Bin and requires explicit permanent-delete confirmation. Cancelling leaves all files untouched; confirming deletes and logs only `SucceededPaths`. | `PENDING` | Requires physical USB stick. |
| 2 | **USB stick without Recycle Bin — Compare** | Compare a folder on USB stick against a local folder. Select extra/duplicate files on USB and click Delete. | Explicit permanent-delete confirmation required before deletion. Blocked/failed items are never reported as succeeded. | `PENDING` | Requires physical USB stick. |
| 3 | **USB stick without Recycle Bin — Sync** | Configure a Sync profile with `DeleteExtra=true` targeting the USB stick. Run Sync. | Preview truncates display at 15 items with Recycle Bin warning and requires explicit confirmation before deleting extras. | `PENDING` | Requires physical USB stick. |
| 4 | **Network share & external HDD (with Recycle Bin)** | Repeat delete via Cleaner/Compare/Duplicates on an NTFS external HDD with Recycle Bin enabled. | Items move to the Recycle Bin (recoverable). No silent permanent deletion. | `PENDING` | Requires external HDD. |
| 5 | **Network share & external HDD (without Recycle Bin)** | Test delete on a network share (`\\server\share`) and an external HDD with Recycle Bin disabled (`NukeOnDelete=1`). | `WindowsRecycleBinProbe` detects Recycle Bin unavailable; app requires explicit permanent confirmation and never claims blocked items succeeded. | `PENDING` | Requires network share / external HDD. |
| 6 | **Drive pulled mid-copy** | Start a large verified copy (`SinglePassVerifiedCopy=true`) to an external USB drive. Physically disconnect the drive mid-copy. Reconnect drive and restart SmartDiskHub. | Copy fails cleanly without crashing or corrupting the destination. On next startup, `StartupRecoveryService` cleans up the orphaned `.~sdh_tmp-*` file recorded in `temp_file_journal`. | `PENDING` | Requires removable drive. |
| 7 | **OneDrive online-only files** | Ensure OneDrive has Files On-Demand cloud-only placeholder files (`Offline` / `RecallOnDataAccess`). Run Cleaner scan & Analyzer scan. | Placeholder files are **not hydrated** (zero network download / size-on-disk remains 0) and **never deleted** by Cleaner. UI displays `cloud file, not on this PC`. | `PENDING` | Requires OneDrive Files On-Demand. |
| 8 | **Windows 10 — 4K @ 150% scaling** | Launch SmartDiskHub on Windows 10 at 3840×2160, 150% DPI scaling. Switch through all 5 themes (`Dark`, `Light`, `Glass`, `GlassDark`, `HighContrast`) and visit all 13 pages. | No clipping, overlap, blurry text, broken layouts, or crashes. Dialogs center on owner and respect Esc/Enter. | `PENDING` | Requires Windows 10 4K @ 150% display. |
| 9 | **Windows 11 — 4K @ 150% scaling** | Launch SmartDiskHub on Windows 11 at 3840×2160, 150% DPI scaling. Switch through all 5 themes (`Dark`, `Light`, `Glass`, `GlassDark`, `HighContrast`) and visit all 13 pages. | No clipping, overlap, blurry text, broken layouts, or crashes. Glass blur fallback respects 30 ms budget. | `PENDING` | Requires Windows 11 4K @ 150% display. |

---

## Sign-Off

- [ ] All 9 manual hardware scenarios tested and marked `PASS`.
- [ ] Logs / screenshots attached for any failures or anomalies.
- [ ] Cleared to proceed with **Phase 9.4 (Legacy Cleanup)**.
