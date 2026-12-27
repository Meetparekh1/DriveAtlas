param(
    [switch]$IncludeIdleProfile,
    [int]$IdleDurationSeconds = 600,
    [string]$OutputDir = "docs/perf/phase9"
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path $OutputDir)) {
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
}

Write-Host "=== Phase 9.2 Benchmark & Profiling Suite (Non-Blocking) ==="
Write-Host "Output directory: $OutputDir"
Write-Host ""

# 1. Core I/O & Duplicate scan benchmark (tools/Benchmark)
$benchOut = Join-Path $OutputDir ("bench-" + (Get-Date -Format "yyyyMMdd-HHmmss"))
Write-Host "[1/3] Running tools/Benchmark -> $benchOut ..."
dotnet run --project tools/Benchmark/Benchmark.csproj -c Release -- "$benchOut"
if ($LASTEXITCODE -ne 0) {
    throw "tools/Benchmark failed with exit code $LASTEXITCODE"
}

# 2. 20,000-group duplicate scan frame-time & 50-navigation WeakReference leak check
# Runs dedicated Phase 9 benchmark methods (not part of default blocking dotnet test).
Write-Host ""
Write-Host "[2/3] Running 20,000-group frame-time (<50 ms) & 50-navigation WeakReference leak checks..."
$env:SDH_RUN_PHASE9_BENCHMARKS = "1"
try {
    dotnet test tests/SmartDiskHub.Tests/SmartDiskHub.Tests.csproj -c Release --no-build `
        --filter "FullyQualifiedName~Phase9Benchmarks" 2>$null
    if ($LASTEXITCODE -ne 0) {
        Write-Host "Building SmartDiskHub.Tests (Release) and running Phase9Benchmarks..."
        dotnet test tests/SmartDiskHub.Tests/SmartDiskHub.Tests.csproj -c Release `
            --filter "FullyQualifiedName~Phase9Benchmarks"
        if ($LASTEXITCODE -ne 0) {
            throw "Phase9Benchmarks failed with exit code $LASTEXITCODE"
        }
    }
}
finally {
    Remove-Item Env:SDH_RUN_PHASE9_BENCHMARKS -ErrorAction SilentlyContinue
}

# 3. Optional 10-minute idle minimized Low-mode profiling
Write-Host ""
if ($IncludeIdleProfile) {
    Write-Host "[3/3] Running 10-minute idle minimized Low-mode profile ($IdleDurationSeconds s)..."
    & "$PSScriptRoot/Profile-IdleLowMode.ps1" -DurationSeconds $IdleDurationSeconds -OutputJson (Join-Path $OutputDir "idle-low-mode-results.json")
    if ($LASTEXITCODE -ne 0) {
        throw "Idle Low-mode profiling failed."
    }
}
else {
    Write-Host "[3/3] Skipped 10-minute idle minimized Low-mode check. Re-run with -IncludeIdleProfile to execute."
}

Write-Host ""
Write-Host "Phase 9.2 benchmark run complete."
