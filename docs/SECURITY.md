# Smart Disk HUB — Security Audit (`docs/SECURITY.md`)

## Verified Controls
- **Reparse-point safety**: `StorageCleanerService` checks `FileAttributes.ReparsePoint` and skips symlinks/junctions/mount points before recursing or deleting.
- **Protected-path blocklist**: Drive roots, `Windows`, `Program Files`, `Program Files (x86)`, `ProgramData`, `$Recycle.Bin`, `System Volume Information`, and `.git` are excluded from deletion scans.
- **Sync safety**: `FolderSyncService.BuildPlanAsync` refuses identical source/destination or when destination is inside source; `SyncViewModel` prompts with exact count and byte size before deleting extra files.
- **Duplicates safety**: At least one copy in every duplicate set is always kept; Recycle Bin is the default delete path.
- **App lock**: PBKDF2-HMAC-SHA256 with 600,000 iterations, random 16-byte salt, constant-time `CryptographicOperations.FixedTimeEquals`. No PIN, password, hash, or salt is ever logged.
- **Data storage**: Per-user `%LocalAppData%\SmartDiskHub` (`catalogue.db`, `hub-state.db`, `settings.json`). BinaryFormatter is unused; JSON uses `System.Text.Json`.
- **SQL injection**: All SQLite commands use parameterized `$param` queries.
- **Elevation**: `app.manifest` declares `requestedExecutionLevel level="asInvoker"`.
- **Debug switches**: `--capture-v2` screenshot harness is compiled strictly under `#if DEBUG`.

## Follow-up Recommendations (Deferred)
- Migrate `Process.Start` Explorer reveal calls to `ProcessStartInfo.ArgumentList` everywhere and add confirmation before launching executable extensions (`.exe`, `.bat`, `.cmd`, `.ps1`, `.vbs`, `.js`, `.lnk`).
- Add optional DPAPI / SQLCipher encryption for `catalogue.db` and future Phase 2 OAuth cloud tokens.
- Enforce progressive lockout delays (5 s, 15 s, 60 s) after 5 consecutive wrong PIN attempts.
- Code-sign release binaries when shipping installers.
