# Third-party components — Phase 1

Runtime dependencies restore from nuget.org; core operation has no paid service dependency.

| Component | Version | License |
|---|---|---|
| Microsoft.Data.Sqlite / Microsoft.Data.Sqlite.Core | 10.0.16 | MIT |
| System.Management / System.CodeDom | 10.0.16 | MIT |
| CommunityToolkit.Mvvm | 8.4.0 | MIT |
| SQLitePCLRaw bundle / core / provider / native package | 2.1.14 | Apache-2.0 |

Published packages include license texts and available upstream third-party notices in the licenses folder.
SQLite's own database engine is public domain; the native packaging/wrapper licensing is separate.
The framework-dependent distribution uses the separately installed Microsoft .NET Desktop Runtime.
The Windows setup includes Microsoft .NET and Windows Desktop Runtime files and uses Inno Setup by Jordan Russell and Martijn Laan.

Tests use xUnit, the Visual Studio xUnit runner and Microsoft.NET.Test.Sdk as development dependencies; they are not shipped in the app folder.
Dependency manifests in the project are the authoritative version source.
