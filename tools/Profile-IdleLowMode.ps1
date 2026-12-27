param(
    [Parameter(Mandatory = $false)]
    [string]$ExePath = "",
    [int]$DurationSeconds = 600,
    [int]$SampleIntervalSeconds = 10,
    [double]$MaxCpuPercent = 0.5,
    [string]$OutputJson = "docs/perf/idle-low-mode-results.json"
)

$ErrorActionPreference = "Stop"

if (-not $ExePath) {
    $candidates = @(
        "src/SmartDiskHub.Desktop/bin/Release/net10.0-windows/win-x64/SmartDiskHub.exe",
        "src/SmartDiskHub.Desktop/bin/Debug/net10.0-windows/win-x64/SmartDiskHub.exe"
    )
    foreach ($c in $candidates) {
        if (Test-Path $c) { $ExePath = (Resolve-Path $c).Path; break }
    }
}

$proc = Get-Process -Name "SmartDiskHub" -ErrorAction SilentlyContinue | Select-Object -First 1
$startedByScript = $false

if (-not $proc) {
    if (-not $ExePath -or -not (Test-Path $ExePath)) {
        throw "SmartDiskHub is not running and ExePath was not found. Pass -ExePath <path-to-SmartDiskHub.exe>."
    }
    Write-Host "Starting $ExePath ..."
    $proc = Start-Process -FilePath $ExePath -WindowStyle Minimized -PassThru
    $startedByScript = $true
    Start-Sleep -Seconds 5
    Write-Host "Ensure Performance Mode is set to 'Low' and the window is minimized to tray/taskbar."
}

$logicalCores = [Environment]::ProcessorCount
$wmiStartBefore = (Get-Process -Name "WmiPrvSE" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)
$wmiCpuBefore = (Get-Process -Name "WmiPrvSE" -ErrorAction SilentlyContinue | Measure-Object -Property CPU -Sum).Sum
if (-not $wmiCpuBefore) { $wmiCpuBefore = 0.0 }

$proc.Refresh()
$cpuBefore = $proc.TotalProcessorTime.TotalSeconds
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$samples = @()

Write-Host "Profiling PID $($proc.Id) for $DurationSeconds seconds (target < $MaxCpuPercent% avg CPU, 0 new WmiPrvSE starts)..."

while ($sw.Elapsed.TotalSeconds -lt $DurationSeconds) {
    Start-Sleep -Seconds $SampleIntervalSeconds
    if ($proc.HasExited) {
        throw "SmartDiskHub exited prematurely during idle profiling."
    }
    $proc.Refresh()
    $elapsed = $sw.Elapsed.TotalSeconds
    $avgCpuPct = (($proc.TotalProcessorTime.TotalSeconds - $cpuBefore) / ($elapsed * $logicalCores)) * 100.0
    $wsMb = [Math]::Round($proc.WorkingSet64 / 1MB, 2)
    $samples += [PSCustomObject]@{
        ElapsedSeconds = [Math]::Round($elapsed, 1)
        AvgCpuPercent  = [Math]::Round($avgCpuPct, 4)
        WorkingSetMb   = $wsMb
    }
    Write-Host ("  [{0,5:F0}s] avgCPU={1:F3}%  WS={2:F1} MB" -f $elapsed, $avgCpuPct, $wsMb)
}

$sw.Stop()
$proc.Refresh()
$totalElapsed = $sw.Elapsed.TotalSeconds
$finalCpuPct = (($proc.TotalProcessorTime.TotalSeconds - $cpuBefore) / ($totalElapsed * $logicalCores)) * 100.0

$wmiStartAfter = (Get-Process -Name "WmiPrvSE" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)
$newWmiPids = @($wmiStartAfter | Where-Object { $wmiStartBefore -notcontains $_ })
$wmiCpuAfter = (Get-Process -Name "WmiPrvSE" -ErrorAction SilentlyContinue | Measure-Object -Property CPU -Sum).Sum
if (-not $wmiCpuAfter) { $wmiCpuAfter = 0.0 }
$wmiCpuDelta = [Math]::Round($wmiCpuAfter - $wmiCpuBefore, 3)

$cpuPassed = $finalCpuPct -lt $MaxCpuPercent
$wmiPassed = $newWmiPids.Count -eq 0

$result = [PSCustomObject]@{
    ObservedAt       = (Get-Date).ToString("o")
    ProcessId        = $proc.Id
    DurationSeconds  = [Math]::Round($totalElapsed, 1)
    LogicalCores     = $logicalCores
    AvgCpuPercent    = [Math]::Round($finalCpuPct, 4)
    MaxCpuPercent    = $MaxCpuPercent
    CpuTargetPassed  = $cpuPassed
    NewWmiPrvSePids  = $newWmiPids
    WmiCpuDeltaSec   = $wmiCpuDelta
    WmiTargetPassed  = $wmiPassed
    OverallPassed    = ($cpuPassed -and $wmiPassed)
    Samples          = $samples
}

$outDir = Split-Path -Parent $OutputJson
if ($outDir -and -not (Test-Path $outDir)) {
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
}
$result | ConvertTo-Json -Depth 5 | Set-Content -Path $OutputJson -Encoding UTF8
Write-Host ""
Write-Host "Idle Low-Mode Report saved to $OutputJson"
Write-Host ("  Avg CPU: {0:F4}% (target < {1}%) -> {2}" -f $finalCpuPct, $MaxCpuPercent, ($(if ($cpuPassed) { "PASS" } else { "FAIL" })))
Write-Host ("  New WmiPrvSE starts: {0} (CPU delta {1}s) -> {2}" -f $newWmiPids.Count, $wmiCpuDelta, ($(if ($wmiPassed) { "PASS" } else { "FAIL" })))

if ($startedByScript -and -not $proc.HasExited) {
    Stop-Process -Id $proc.Id -Force
}

if (-not $result.OverallPassed) {
    exit 1
}
