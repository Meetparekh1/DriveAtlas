# v0.0.2 implementation map

The v0.0.2 product specification is the roadmap. Features are integrated into the existing tested application in dependency order rather than replacing the working foundation.

## Implemented baseline

- Layered Domain, Application, Infrastructure, Desktop and Tests projects.
- Conservative disk identity matching with explicit confirmation for weak or conflicting evidence.
- Persistent offline folder/file catalogue, search filters and saved-folder browsing.
- Compact normalized hierarchy using integer root and parent references.
- Bounded single-writer queue, WAL mode and independent read connections.
- Single-pass metadata scans commit every 10,000 entries. Fresh generations insert directly. Resumed generations use the full parent/name index and independent scan IDs. A bounded first-scan preview can publish before the full generation.
- Previous catalogues remain searchable during interrupted, cancelled or failed scans.
- Automatic pre-migration `VACUUM INTO` backup and newer-schema refusal.
- Read-only scanning, reparse-point avoidance, progress, elapsed time and estimated remaining time.
- Stored skipped-location and default-exclusion records with searchable reasons.
- Keyset-paged search in 500-result batches.
- Search filters for byte-size bands and online/offline catalogue availability; filters apply in SQLite before keyset paging for both compact and legacy rows.
- Editing search text or filters keeps the current result rows visible and labels them as stale until Search is run, avoiding a blank view that looks like a failed search.
- Schema version 6 stores per-generation visit checkpoints. A paused/interrupted scan reuses its committed generation, reconciles entries on a complete pass, and retains unseen rows when access failures make deletion unsafe.
- Cloud placeholders flagged by Windows recall attributes are recorded as excluded without opening or hydrating their content; drive cards report file, folder, excluded, failed and pending counts.
- A single-file Copy screen uses CopyFileEx, an adjacent temporary file, optional SHA-256 verification, explicit conflict choices and atomic publication.
- Dark-mode ComboBoxes use theme brushes for their selected values, popup rows and dropdown surfaces.
- Duplicate detection groups catalogue files by size (including empty files), compares deterministic 4 KiB samples at the beginning, middle and end, then hashes only surviving online candidates with SHA-256. Per-file verified hashes are keyed by drive, volume, relative path, size, modification time and sample signature; verification progress is committed through the catalogue's single-writer queue, so pausing and rerunning resumes unchanged candidates. Schema v7 adds only this verification table and retains existing catalogue rows.
- Duplicate detection has a Start action for the complete run, a candidate preview, stage progress and Resume for saved verification work. It groups sizes across connected indexed volumes before reconstructing candidate paths. Offline catalogues are not read from potentially reassigned mount letters.
- On-demand Drive health reads the NVMe controller SMART / Health log and falls back to Windows SMART failure prediction. The screen identifies the data source and shows Unavailable when Windows cannot provide usable telemetry. It requires no catalogue migration.
- Search keeps stale pages out of current results, shows its empty-state message above the results surface, and opens folders only from an actual result row. Theme palettes give selected result and dropdown rows a dedicated selection color.
- Exact file and folder names appear before partial matches. Catalogue reads show active progress and elapsed time, and a new search can replace an earlier request without waiting on unrelated app work.
- Duplicate comparison scopes groups to checked drives and optionally requires two distinct drives per group. It filters by minimum size, reads short candidates once, and reuses sampling metadata for larger candidates.
- Device notifications trigger refresh and the new-drive prompt. Drive details support nicknames and forgetting catalogue records. Settings include folder exclusions and manual compaction. Drive Health can show the first available reading, and the app records unhandled errors in its local log.

## Remaining v0.0.2 phases implemented

3. **Incremental indexing.** Schema 8 adds a checkpoint per published volume generation. Supported NTFS file changes and their checkpoint commit together. An unusable journal, hard links, structural directory changes, unresolvable paths, or a backlog over 25,000 distinct changed paths uses a full scan. An incomplete scan that could lose previously indexed locations keeps the prior catalogue.
4. **Copy queue.** Multiple files can be added and copied in order. Pause, resume and cancel apply to file transfer and verification. Adjacent temporary files and atomic publication are used per file. A destination that appears during a non-replace copy is preserved.
5. **Settings.** Theme preference and the optional app password are stored beside the catalogue. The password uses salted PBKDF2. The lock controls the UI. A manual backup includes committed WAL changes. Restore validates the schema 8 snapshot and takes a safety backup before replacing the live database contents.
6. **Packaging and benchmarks.** The Windows x64 framework-dependent ZIP includes a SHA-256 checksum. [Benchmark methods and measurements](BENCHMARKS.md) cover a generated local workload.

## Pending validation

- Native USN behavior with create, delete, rename and move operations, hard links, permission failures, journal resets and wraps, and removable NTFS.
- SMART/NVMe readings on native NVMe, SATA, USB bridges and RAID/VMD.
- Queue controls and light/dark UI on a running desktop, plus copies across real storage devices.
- Duplicate and search performance on the live catalogue scale and representative HDD, SSD and USB storage.
