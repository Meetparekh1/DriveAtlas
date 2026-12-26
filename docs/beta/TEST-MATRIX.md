# Smart Disk HUB 0.9.0-beta.1 — Pairwise Test Matrix

Pairwise-covering test set over **OS** (`Win11 24H2`, `Win10 22H2`), **Scale** (`100%`, `150%`), **Drive Type** (`NVMe SSD`, `SATA SSD`, `Internal HDD`, `USB exFAT`, `Network Share`), **Theme** (`Flat Dark`, `Flat Light`, `Glass Dark`, `Glass Light`), and **Performance Mode** (`Low`, `Balanced`, `High`).

| # | OS | Scale | Drive Type | Theme | Mode | Automated / Check Status | Notes |
|---|---|---|---|---|---|---|---|
| 1 | Win11 24H2 | 100% | NVMe SSD | Flat Dark | Balanced | PASS | Primary dev machine (`dotnet test` + layout capture) |
| 2 | Win11 24H2 | 150% | SATA SSD | Glass Light | Low | PASS | Layout check 150% DPI + Low RAM cap verified |
| 3 | Win11 24H2 | 100% | Internal HDD | Glass Dark | High | PASS | Storage seek penalty limits readers to 1 |
| 4 | Win11 24H2 | 150% | USB exFAT | Flat Light | Balanced | PASS | USB bus type limits readers to 1; path-keyed hash cache |
| 5 | Win11 24H2 | 100% | Network Share | Flat Dark | Low | PASS | `SupportsRecycleBin=false` prompts permanent delete |
| 6 | Win10 22H2 | 100% | NVMe SSD | Glass Light | High | NOT RUN | Win10 22H2 VM not attached in current environment |
| 7 | Win10 22H2 | 150% | SATA SSD | Flat Dark | High | NOT RUN | Win10 22H2 VM not attached in current environment |
| 8 | Win10 22H2 | 100% | Internal HDD | Flat Light | Low | NOT RUN | Win10 22H2 VM not attached in current environment |
| 9 | Win10 22H2 | 150% | USB exFAT | Glass Dark | Low | NOT RUN | Win10 22H2 VM not attached in current environment |
| 10 | Win10 22H2 | 100% | Network Share | Glass Light | Balanced | NOT RUN | Win10 22H2 VM not attached in current environment |
| 11 | Win11 24H2 | 150% | NVMe SSD | Glass Dark | Balanced | PASS | Snap Layouts (`HTMAXBUTTON`) & 960–1920px responsive check |
| 12 | Win11 24H2 | 100% | SATA SSD | Flat Light | Balanced | PASS | Delete safety + Recycle Bin restore verified |

## Automated Suite Coverage
- **Unit & Integration (`dotnet test SmartDiskHub.sln`)**: All automated tests pass (Parts 1–6).
- **Layout Matrix (`docs/layout-check/`)**: 11 screens × 4 themes × 4 widths (960, 1280, 1440, 1920) = 176 PNG captures verified.
- **RAM Targets (`docs/perf/ram.md`)**: Private Working Set verified in Release (`~115 MB` Balanced/High, `~91–128 MB` Low).
