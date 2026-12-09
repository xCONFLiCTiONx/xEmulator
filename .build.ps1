<#
.SYNOPSIS
    Build, deploy, and optionally run xEmulator.

.DESCRIPTION
    Compiles xEmulator (Release by default), deploys Release binaries to
    %LOCALAPPDATA%\xPrograms\xEmulator, and optionally launches the app.

.EXAMPLE
    .\.build.ps1
    Builds Release and deploys to %LOCALAPPDATA%\xPrograms\xEmulator.

.EXAMPLE
    .\.build.ps1 -Clean -Run
    Cleans bin/obj, rebuilds Release, deploys to xPrograms, and launches xEmulator.
#>
[CmdletBinding()]
param(
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",
    [switch]$Clean,
    [switch]$Run
)

Clear-Host

$ErrorActionPreference = "Stop"

$root = $PSScriptRoot
$project = Join-Path $root "src\xEmulator\xEmulator.csproj"
$binDir = Join-Path $root "src\xEmulator\bin\$Configuration\net10.0-windows"
$exePath = Join-Path $binDir "xEmulator.exe"
$iconSrc = Join-Path $root "src\xEmulator\Assets\app.ico"

Write-Host "=========================================" -ForegroundColor DarkYellow
Write-Host " xEmulator Build ($Configuration)" -ForegroundColor Yellow
Write-Host "=========================================" -ForegroundColor DarkYellow

if (-not (Test-Path $project)) {
    Write-Error "Project file not found: $project"
    exit 1
}

# Stop any running xEmulator launcher instance so output files aren't locked (does not close running Android emulator).
$running = Get-Process -Name "xEmulator" -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "Stopping running xEmulator instance..." -ForegroundColor Yellow
    $running | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 500
}

if ($Clean) {
    Write-Host "Cleaning previous build outputs..." -ForegroundColor Cyan
    & dotnet clean $project -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    foreach ($dir in @("bin", "obj")) {
        $p = Join-Path $root "src\xEmulator\$dir"
        if (Test-Path -LiteralPath $p) {
            Remove-Item -LiteralPath $p -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

Write-Host "Building xEmulator ($Configuration)..." -ForegroundColor Cyan
& dotnet build $project -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) {
    Write-Error "Build failed with exit code $LASTEXITCODE."
    exit $LASTEXITCODE
}

if (-not (Test-Path -LiteralPath $exePath)) {
    Write-Error "Expected output executable not found: $exePath"
    exit 1
}

$fileInfo = Get-Item $exePath
Write-Host "Build succeeded: $($fileInfo.FullName) ($([math]::Round($fileInfo.Length / 1KB, 1)) KB)" -ForegroundColor Green

if ($Configuration -eq "Release") {
    $deployDir = Join-Path $env:LOCALAPPDATA "xPrograms\xEmulator"
    Write-Host "Deploying Release build to $deployDir..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Path $deployDir -Force | Out-Null
    Copy-Item -Path "$binDir\*" -Destination $deployDir -Recurse -Force
    if (Test-Path -LiteralPath $iconSrc) {
        Copy-Item -LiteralPath $iconSrc -Destination (Join-Path $deployDir "icon.ico") -Force
    }
    $exePath = Join-Path $deployDir "xEmulator.exe"
    if (-not (Test-Path -LiteralPath $exePath)) {
        Write-Error "Deployment failed: expected executable not found at $exePath"
        exit 1
    }
    Write-Host "Deployed: $exePath" -ForegroundColor Green
}

if ($Run) {
    Write-Host "Launching xEmulator..." -ForegroundColor Cyan
    $launchDir = Split-Path -Parent $exePath
    Start-Process -FilePath $exePath -WorkingDirectory $launchDir
}
