# Phase 1 — App foundation

Date: 12 December 2026. This is a development build, not the complete v0.0.1 product.

Implemented:
- Five project boundaries and a pinned .NET 10 SDK.
- WPF shell, reusable drive card, four-color flat light/dark themes and paged-area scrolling.
- Internal/external/all/saved catalogue views.
- Read-only Windows disk and letter-mounted volume discovery.
- Conservative identity matching beyond drive letters and labels, with explicit association for weak/conflicting evidence.
- Local SQLite catalogue, initial transactional schema migration, WAL, bounded single writer and independent readers.
- Retained offline disk records and prior known volume incarnations.
- Refusal to open an unsupported newer schema.

Validation:
- Release build: 0 warnings, 0 errors.
- 24 identity/persistence tests passed.
- Offscreen WPF startup and rendering passed for dark and light themes using explicitly labelled fixture devices.
- Dependency advisory query reported no vulnerable packages at verification time.

Limits:
- No file catalogue/search, hashing, health readings, copying or lock yet.
- Real external bridge variants, dynamic/spanned storage, mounted-folder-only volumes and unmounted partitions require later hardware coverage.
- Manual refresh is used; automatic device event monitoring is not implemented.
- Weak identities are reconfirmed on refresh rather than silently cached across potentially missed disconnects.
- Persistent volume incarnations require a usable volume GUID and filesystem serial.
- The hardware art is a vector placeholder.
- Performance on large catalogues and end-to-end hardware behavior has not been benchmarked.

Next phase: permanent file/folder catalogue and offline search.
