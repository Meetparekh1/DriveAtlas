# Phase 2 status — catalogue and workflows

Updated 13 December 2026.

Implemented in the current v0.0.2 development build:

- Manual, read-only metadata indexing for readable letter-mounted volumes.
- Persistent offline catalogue/search and saved-folder browsing.
- Compact generation-based hierarchy, transactional scan batches, pause/resume checkpoints and safe stale-entry reconciliation.
- Stored skipped-location and exclusion reasons; cloud placeholders are not opened or hydrated.
- Coverage counts for files, folders, exclusions, failures and pending entries.
- Search by name/path with file/folder/status filters, byte-size bands, online/offline filters and keyset paging.
- Single-file copying with conflict choices, temporary-file publication and optional SHA-256 verification.
- Duplicate detection: group indexed files by size, screen online candidates with three 4 KiB samples, then SHA-256 verify only surviving candidates.
- The Duplicates screen has a single Start action for verification, a candidate preview, stage progress and a Resume action that reuses completed hashes. Group and file lists scroll independently.
- Schema version 7 stores candidate verification hashes keyed by drive, volume, relative path, file size, file modification time and sample signature. Results are written through the repository's single-writer queue and reused after pausing when the file still matches. Existing catalogue rows and generations are retained.
- WAL-safe pre-migration backup with `VACUUM INTO` and refusal to open a newer schema.
- On-demand drive health reads the NVMe controller SMART / Health log or Windows SMART failure prediction. Drives with missing, inaccessible or unusable telemetry show Unavailable. Health readings are kept in memory.
- Search drops in-flight pages when the filters change. Folder navigation updates after a successful query and stays scoped to the volume being browsed. Empty results and selected rows remain visible against both palettes.
- Exact names sort ahead of partial name and path matches across both catalogue formats. Search, paging and browsing have a cancellable loading indicator with elapsed time and a remaining estimate based on the previous request of the same type.
- Schema 8 adds NTFS journal checkpoints. Incremental catalogue edits and checkpoint advancement publish in a single transaction. Unsupported journal operations fall back to the existing resumable full scan.
- The multi-file queue offers pause, resume, cancel, conflict handling and optional SHA-256 verification. Each file publishes atomically.
- Settings include persistent theme choice, an optional app password, manual SQLite backup and validated restore with a pre-restore safety snapshot.
- The Windows x64 package and a benchmark on generated local data are documented in [BENCHMARKS.md](BENCHMARKS.md).
- Indexing streams metadata, commits 10,000 entries per batch and reserves compaction for Settings. Paused scans use independent visit IDs and a parent/name index lookup. See [BENCHMARKS.md](BENCHMARKS.md) for the updated timings.
- Duplicate comparison supports a selected drive set, cross-drive-only groups and a minimum size. Auto-refresh, quick previews, scan exclusions, drive nicknames and catalogue removal are available.

The v0.0.2 Release solution build completed with zero warnings and zero errors. Automated tests and WPF render checks were not run.

Boundaries and remaining work:

- Discovery and indexing cover readable letter-mounted volumes. Real NTFS journal behavior, journal permissions, drive letters changing during scans, and locked volumes need hardware validation.
- Compare drive health readings on native NVMe, SATA HDD/SSD, USB bridges and RAID or VMD systems. Check permission failures, unplugging during a read and warning reporting on representative hardware.
- Duplicate detection only reads volumes currently associated with connected drives. Hardware behavior, files changing during scans, cross-filesystem edge cases and runtime on very large catalogues need validation on representative real disks. No destructive duplicate removal is offered.
- Queue interaction and light/dark rendering still need dedicated UI review.
