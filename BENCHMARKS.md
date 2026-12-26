# Smart Disk HUB v0.0.2 benchmarks

Measured on 13 December 2026 in one Windows x64 environment with 8 logical processors, NTFS and .NET 10.0.16. The benchmark created a separate SQLite catalogue and generated 10,000 files of 1 KiB in 100 folders. Two files per folder were identical. The copy measured a separate 64 MiB file on the same NTFS volume.

| Operation | Elapsed |
|---|---:|
| Count file and folder metadata | 2.77 s |
| Full catalogue index | 8.35 s |
| Search, first 500 results | 59 ms |
| Search, next 500 results | 195 ms |
| Three-point sampling and candidate SHA-256 verification | 34.33 s |
| Copy 64 MiB and verify SHA-256 | 314 ms |
| Create a catalogue backup, 960 KiB | 67 ms |
| Restore the backup, including validation and safety backup | 102 ms |

Duplicate verification reported one matching group containing 200 files. The search matched all 10,000 files. The timings exclude fixture generation, app startup and WPF rendering.

These are single-run wall-clock timings with the OS cache left in its normal state. The physical drive type was not established. Native USN performance, removable media, cross-device copying, and the existing large catalogue were outside this measurement. In this equal-size workload the sampling stage had to read every file, so the duplicate benchmark is sensitive to individual file-open costs.

## Reproduce

```powershell
dotnet build tools/Benchmark/Benchmark.csproj -c Release -m:1
$output = Join-Path '.local/benchmarks' (Get-Date -Format 'yyyyMMdd-HHmmssfff')
dotnet run --project tools/Benchmark -c Release --no-build -- $output
```

The run writes `results.json` alongside its disposable catalogue, files and backup. Choose a new output directory for each run.

## Indexing and duplicate performance update

The same generated workload was rerun on 13 December 2026 after the indexing audit changes. This was one run on the local NTFS environment. The numbers describe observed timings with the OS cache left in its normal state.

| Operation | Earlier build | Updated build |
|---|---:|---:|
| Metadata enumeration (diagnostic only) | 2.77 s | 60 ms |
| Full index | 8.35 s | 305 ms |
| Duplicate screening and SHA-256 verification | 34.33 s | 8.28 s |
| Search, first 500 results | 59 ms | 196 ms |
| Search, next 500 results | 195 ms | 193 ms |
| Copy 64 MiB and verify SHA-256 | 314 ms | 308 ms |

The updated duplicate run reported the same group of 200 matching files. The interactive full scan no longer uses a separate metadata count pass. The benchmark still measures enumeration separately for comparison. No million-row estimate, physical-drive throughput claim, or exFAT/FAT32 result is inferred from this fixture.

## Duplicate modes, 14 December 2026

The Release benchmark used a fresh NTFS fixture of 10,000 equal-size 1 KiB files in 100 folders with 200 identical files. Four readers were configured to exercise the internal SSD policy. Physical media type was not established. The index was already built and the OS file cache was left enabled.

| Scan | Time |
|---|---:|
| First Full with no saved samples | 4.90 s |
| Instant after Full | 0.21 s |
| Quick after Full | 1.27 s |
| Fast after Full | 1.17 s |
| Repeat Full with fresh SHA-256 checks | 1.28 s |

All runs found the same 200-file group. At 1 KiB the initial 4 KiB prefix covers the whole file, so Quick and Fast perform the same work on this fixture. Timing differences between those two modes reflect run variability. An earlier single-reader development run took 11.80 s for first Full before prefix read optimizations. These measurements do not establish first-run timings for large files, HDDs or multi-terabyte drives. Indexing in the benchmark measures metadata publication separately and excludes the desktop fingerprint preparation pass.

## Drive protection comparison, 14 December 2026

The previous published source snapshot and the new engine ran consecutively in Release on separate fresh NTFS fixtures. Each had 10,000 1 KiB files in 100 directories with 200 matching files. Both runs found one verified group of 200. The foreground Balanced budget used four readers. These single observations include normal OS caching and exclude desktop rendering, sensor polling and the optional desktop indexing fingerprint pass.

| Operation | Previous | Updated |
|---|---:|---:|
| Metadata index | 264 ms | 299 ms |
| First Full | 5.57 s | 4.72 s |
| Cached Instant | 302 ms | 186 ms |
| Cached Quick | 1.77 s | 1.25 s |
| Cached Fast | 1.46 s | 1.26 s |
| Repeat Full | 1.68 s | 1.46 s |

On the updated first Full, Windows reported 11,260,404 process read bytes and 3,662,712 process write bytes. The scanner counted 10,444,800 payload bytes. Process I/O includes SQLite and other process operations. It cannot isolate database writes or measure physical flash wear. The four subsequent mode runs together read 204,800 payload bytes, all from Full. Additional cached Quick passes found the same group with zero payload bytes under every profile. Times were 1.44 s Balanced, 1.40 s Performance, 1.64 s Eco and 2.37 s Preservation.

The host storage media type was not established. These numbers do not measure physical HDD seek behavior, device sleep behavior, thermal response or a multi-terabyte scan. Automated tests use simulated temperature changes, offline paths, cancellation, and synthetic NTFS journal updates.
