param(
    [switch]$Launch,
    [switch]$Force,
    [switch]$Verify,
    [string]$WorkDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) '.local\build'),
    [string]$InstallDirectory
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$desktopProject = 'src\SmartDiskHub.Desktop\SmartDiskHub.Desktop.csproj'
$appVersion = ([xml](Get-Content -LiteralPath (Join-Path $projectRoot $desktopProject) -Raw)).Project.PropertyGroup.Version
$WorkDirectory = [IO.Path]::GetFullPath($WorkDirectory)

function Get-SourceFiles([string]$Directory) {
    Get-ChildItem -LiteralPath $Directory -File
    Get-ChildItem -LiteralPath $Directory -Directory |
        Where-Object { $_.Name -notin @('bin','obj') -and -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) } |
        ForEach-Object { Get-SourceFiles $_.FullName }
}
function Get-SourceInputs {
    $inputs = foreach ($directory in @('src','config')) {
        $dirPath = Join-Path $projectRoot $directory
        if (Test-Path -LiteralPath $dirPath) {
            Get-SourceFiles $dirPath
        }
    }
    foreach ($name in @('global.json','Directory.Build.props','NuGet.Config','SmartDiskHub.sln','Start_SmartDiskHub.cmd')) {
        $inputs += Get-Item -LiteralPath (Join-Path $projectRoot $name)
    }
    return $inputs | Sort-Object FullName
}
function Get-SourceFingerprint {
    $algorithm = [System.Security.Cryptography.SHA256]::Create()
    try {
        $lines = foreach ($inputFile in (Get-SourceInputs)) {
            $relative = $inputFile.FullName.Substring($projectRoot.Length)
            $stream = [System.IO.File]::OpenRead($inputFile.FullName)
            try {
                $hash = [BitConverter]::ToString($algorithm.ComputeHash($stream)).Replace('-','')
            } finally { $stream.Dispose() }
            $relative + ':' + $hash
        }
        $bytes = [Text.Encoding]::UTF8.GetBytes(($lines -join "`n"))
        return [BitConverter]::ToString($algorithm.ComputeHash($bytes)).Replace('-','')
    } finally { $algorithm.Dispose() }
}

$fingerprint = Get-SourceFingerprint
if ([string]::IsNullOrWhiteSpace($InstallDirectory)) {
    $InstallDirectory = Join-Path $projectRoot ('.local\app-v' + $appVersion + '-' + $fingerprint.Substring(0,12).ToLowerInvariant())
}
$InstallDirectory = [IO.Path]::GetFullPath($InstallDirectory)
$appPath = Join-Path $InstallDirectory 'SmartDiskHub.exe'
$stampPath = Join-Path $InstallDirectory 'source.sha256'
$installedFingerprint = if (Test-Path -LiteralPath $stampPath) { (Get-Content -LiteralPath $stampPath -Raw).Trim() } else { '' }
$needsUpdate = $Force -or -not (Test-Path -LiteralPath $appPath) -or $fingerprint -ne $installedFingerprint
$appProcesses = @(Get-Process -Name SmartDiskHub -ErrorAction SilentlyContinue)
$running = @($appProcesses | Where-Object { $_.Path -eq $appPath })
if ($Launch -and $running.Count -eq 0 -and $appProcesses.Count -gt 0) {
    throw 'Close the running Smart Disk HUB window before launching a different build.'
}

if ($needsUpdate -or $Verify) {
    if ($needsUpdate -and $running.Count -gt 0) {
        throw 'Close the running Smart Disk HUB window, then double-click Start_SmartDiskHub.cmd again to apply the update.'
    }
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw '.NET SDK is required to build source updates. Install the .NET 10 SDK.'
    }
    $buildRoot = Join-Path $WorkDirectory ('run-' + [guid]::NewGuid().ToString('N'))
    $artifacts = Join-Path $buildRoot 'artifacts'
    $staging = Join-Path $buildRoot 'publish'
    # WPF creates a temporary project beside its input project, even with --artifacts-path.
    # Build from an ignored source snapshot; leave the editable project untouched.
    $buildSource = Join-Path $buildRoot 'source'
    Push-Location -LiteralPath $projectRoot
    try {
        New-Item -ItemType Directory -Path $buildSource -Force | Out-Null
        foreach ($inputFile in (Get-SourceInputs)) {
            $relative = $inputFile.FullName.Substring($projectRoot.Length).TrimStart([char[]]@('\','/'))
            $destination = Join-Path $buildSource $relative
            New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
            Copy-Item -LiteralPath $inputFile.FullName -Destination $destination -Force
        }
        if ($Verify) {
            foreach ($verifyFile in (Get-SourceFiles (Join-Path $projectRoot 'tests'))) {
                $relative = $verifyFile.FullName.Substring($projectRoot.Length).TrimStart([char[]]@('\','/'))
                $destination = Join-Path $buildSource $relative
                New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
                Copy-Item -LiteralPath $verifyFile.FullName -Destination $destination -Force
            }
            & dotnet test (Join-Path $buildSource 'SmartDiskHub.sln') -c Release --artifacts-path $artifacts --disable-build-servers -m:1 --verbosity minimal
            if ($LASTEXITCODE -ne 0) { throw 'Tests failed. The installed application has not been replaced.' }
        }
        if ($needsUpdate) {
            Write-Host 'Updating your local Smart Disk HUB app...'
            & dotnet publish (Join-Path $buildSource $desktopProject) -c Release -r win-x64 --self-contained false --artifacts-path $artifacts --disable-build-servers -m:1 -o $staging --verbosity minimal
            if ($LASTEXITCODE -ne 0) { throw 'Build failed. The installed application has not been replaced.' }
            if (-not (Test-Path -LiteralPath (Join-Path $staging 'SmartDiskHub.exe'))) { throw 'The build did not produce an app.' }
            if ((Get-SourceFingerprint) -ne $fingerprint) {
                throw 'Source changed during the build. Please launch again after editing has finished.'
            }
            foreach ($name in @('THIRD_PARTY_NOTICES.md','PHASE_1_STATUS.md','PHASE_2_STATUS.md')) {
                $document = Join-Path $projectRoot $name
                if (Test-Path -LiteralPath $document) { Copy-Item -LiteralPath $document -Destination $staging -Force }
            }
            $stagedStamp = Join-Path $staging 'source.sha256'
            Set-Content -LiteralPath $stagedStamp -Value $fingerprint -Encoding ASCII
            if (-not (Test-Path -LiteralPath $InstallDirectory) -and
                [IO.Path]::GetPathRoot($staging) -eq [IO.Path]::GetPathRoot($InstallDirectory)) {
                New-Item -ItemType Directory -Path (Split-Path -Parent $InstallDirectory) -Force | Out-Null
                [IO.Directory]::Move($staging,$InstallDirectory)
            } else {
                New-Item -ItemType Directory -Path $InstallDirectory -Force | Out-Null
                if (Test-Path -LiteralPath $stampPath) { Remove-Item -LiteralPath $stampPath -Force }
                Get-ChildItem -LiteralPath $InstallDirectory -Force |
                    ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force }
                Get-ChildItem -LiteralPath $staging | Where-Object { $_.Name -ne 'source.sha256' } |
                    ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $InstallDirectory -Recurse -Force }
                Copy-Item -LiteralPath $stagedStamp -Destination $stampPath -Force
            }
            Write-Host 'Local app updated.'
        } else {
            Write-Host 'Local app is already up to date. Verification passed.'
        }
    } finally {
        Pop-Location
        if (Test-Path -LiteralPath $buildRoot) {
            $resolved = (Resolve-Path -LiteralPath $buildRoot).Path
            if ([IO.Path]::GetDirectoryName($resolved) -eq $WorkDirectory.TrimEnd('\','/') -and
                [IO.Path]::GetFileName($resolved) -match '^run-[0-9a-f]{32}$') {
                Remove-Item -LiteralPath $resolved -Recurse -Force
            }
        }
    }
} else {
    Write-Host 'Local app is already up to date.'
}
if ($Launch) {
    # The user explicitly requested the app window through this launcher.
    Start-Process -FilePath $appPath -WorkingDirectory $InstallDirectory
}
