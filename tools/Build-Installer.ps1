param(
    [string]$Compiler,
    [string]$OutputDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) '.local\releases'),
    [switch]$Offline
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\SmartDiskHub.Desktop\SmartDiskHub.Desktop.csproj'
$version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version
if (-not $version) {
    $propsPath = Join-Path $root 'Directory.Build.props'
    if (Test-Path -LiteralPath $propsPath -PathType Leaf) {
        $version = ([xml](Get-Content -LiteralPath $propsPath -Raw)).Project.PropertyGroup.Version
    }
}
if (-not $version) { throw 'Could not determine app Version from project or Directory.Build.props.' }

if (-not $Compiler) {
    $command = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($command) { $Compiler = $command.Source }
    else {
        $Compiler = @(
            (Join-Path $root '.local\installer-tools\inno-6.7.4\compiler\ISCC.exe')
            (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
            (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe')
            (Join-Path $env:ProgramFiles 'Inno Setup 7\ISCC.exe')
        ) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    }
}
if (-not $Compiler) { throw 'Inno Setup is required. Pass the path to ISCC.exe with -Compiler.' }
$Compiler = (Resolve-Path -LiteralPath $Compiler).Path
$output = [IO.Path]::GetFullPath($OutputDirectory)
$stage = Join-Path $output ('installer-stage-' + [guid]::NewGuid().ToString('N'))
$payload = Join-Path $stage 'app'
$installerName = "SmartDiskHub-Setup-v$version-win-x64.exe"
$installerScript = Join-Path $PSScriptRoot 'Installer\SmartDiskHub.iss'

New-Item -ItemType Directory -Path $payload -Force | Out-Null
Push-Location -LiteralPath $root
try {
    $options = @('-p:PublishSingleFile=false')
    if ($Offline) { $options += '-p:NuGetAudit=false' }
    & dotnet publish $project -c Release -r win-x64 --self-contained true -m:1 --disable-build-servers -o $payload @options
    if ($LASTEXITCODE -ne 0) { throw 'The self-contained Windows build failed.' }

    foreach ($name in @('SmartDiskHub.exe','coreclr.dll','hostfxr.dll','PresentationFramework.dll','e_sqlite3.dll')) {
        if (-not (Test-Path -LiteralPath (Join-Path $payload $name) -PathType Leaf)) {
            throw "The self-contained payload is missing $name."
        }
    }
    Copy-Item -LiteralPath (Join-Path $root 'THIRD_PARTY_NOTICES.md') -Destination $payload
    $manifest = Get-Content -LiteralPath (Join-Path $payload 'SmartDiskHub.deps.json') -Raw | ConvertFrom-Json
    $assets = Get-Content -LiteralPath (Join-Path (Split-Path -Parent $project) 'obj\project.assets.json') -Raw | ConvertFrom-Json
    foreach ($runtime in @('Microsoft.NETCore.App','Microsoft.WindowsDesktop.App')) {
        $packageName = "$runtime.Runtime.win-x64"
        $entry = $manifest.libraries.PSObject.Properties.Name |
            Where-Object { $_.StartsWith("runtimepack.$packageName/",[StringComparison]::OrdinalIgnoreCase) } |
            Select-Object -First 1
        if (-not $entry) { throw "The published dependency manifest is missing $packageName." }
        $packagePath = $entry.Substring('runtimepack.'.Length).ToLowerInvariant()
        $packageRoot = $assets.packageFolders.PSObject.Properties.Name |
            ForEach-Object { Join-Path $_ $packagePath } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Container } |
            Select-Object -First 1
        if (-not $packageRoot) { throw "The restored runtime package $packagePath could not be found." }
        $licenseDir = Join-Path $payload "licenses\$runtime"
        New-Item -ItemType Directory -Path $licenseDir -Force | Out-Null
        Get-ChildItem -LiteralPath $packageRoot -File |
            Where-Object { $_.Name -in @('LICENSE','LICENSE.TXT','THIRD-PARTY-NOTICES.TXT') } |
            Copy-Item -Destination $licenseDir
    }

    & $Compiler "/DAppVersion=$version" "/DPayloadRoot=$payload" "/O$stage" $installerScript
    $compiled = Join-Path $stage $installerName
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $compiled -PathType Leaf)) {
        throw 'The Windows setup executable could not be compiled.'
    }
    $hash = (Get-FileHash -LiteralPath $compiled -Algorithm SHA256).Hash
    $hashFile = "$installerName.sha256"
    Set-Content -LiteralPath (Join-Path $stage $hashFile) -Encoding ascii -Value "$hash  $installerName"
    Copy-Item -LiteralPath $compiled,(Join-Path $stage $hashFile) -Destination $output -Force
    Join-Path $output $installerName
    Write-Output "SHA-256 $hash"
} finally {
    Pop-Location
    $resolved = (Resolve-Path -LiteralPath $stage).Path
    if ([IO.Path]::GetDirectoryName($resolved) -eq $output.TrimEnd('\','/') -and
        [IO.Path]::GetFileName($resolved) -match '^installer-stage-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
