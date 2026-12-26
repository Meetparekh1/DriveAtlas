param(
    [string]$OutputDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) '.local\releases'),
    [switch]$Offline
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$desktopProject = Join-Path $projectRoot 'src\SmartDiskHub.Desktop\SmartDiskHub.Desktop.csproj'
$appVersion = ([xml](Get-Content -LiteralPath $desktopProject -Raw)).Project.PropertyGroup.Version
$output = [IO.Path]::GetFullPath($OutputDirectory)
$stamp = Get-Date -Format 'yyyyMMdd-HHmmssfff'
$stage = Join-Path $output ('stage-' + [guid]::NewGuid().ToString('N'))
$archive = Join-Path $output "SmartDiskHub-v$appVersion-win-x64-$stamp.zip"
New-Item -ItemType Directory -Path $stage | Out-Null
Push-Location -LiteralPath $projectRoot
try {
    $options = @()
    if ($Offline) { $options += '-p:NuGetAudit=false' }
    & dotnet publish $desktopProject -c Release -r win-x64 --self-contained false -m:1 -o $stage @options
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath (Join-Path $stage 'SmartDiskHub.exe'))) {
        throw 'The Windows package build failed.'
    }
    foreach ($name in @('README.md','THIRD_PARTY_NOTICES.md','PHASE_2_STATUS.md','V0_0_2_IMPLEMENTATION.md','BENCHMARKS.md')) {
        $path = Join-Path $projectRoot $name
        if (Test-Path -LiteralPath $path) { Copy-Item -LiteralPath $path -Destination $stage }
    }
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $archive -CompressionLevel Optimal
    $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
    Set-Content -LiteralPath "$archive.sha256" -Encoding ascii -Value "$hash  $([IO.Path]::GetFileName($archive))"
    Write-Output $archive
    Write-Output "SHA-256 $hash"
} finally {
    Pop-Location
    $resolved = (Resolve-Path -LiteralPath $stage).Path
    if ([IO.Path]::GetDirectoryName($resolved) -eq $output.TrimEnd('\','/') -and
        [IO.Path]::GetFileName($resolved) -match '^stage-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
