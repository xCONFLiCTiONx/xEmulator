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
$exePath = Join-Path $root "src\xEmulator\bin\$Configuration\net10.0-windows\xEmulator.exe"

Write-Host "=========================================" -ForegroundColor DarkYellow
Write-Host " xEmulator Build ($Configuration)" -ForegroundColor Yellow
Write-Host "=========================================" -ForegroundColor DarkYellow

if (-not (Test-Path $project)) {
    Write-Error "Project file not found: $project"
    exit 1
}

if ($Clean) {
    Write-Host "Cleaning previous build outputs..." -ForegroundColor Cyan
    & dotnet clean $project -c $Configuration
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host "Building xEmulator ($Configuration)..." -ForegroundColor Cyan
& dotnet build $project -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) {
    Write-Error "Build failed with exit code $LASTEXITCODE."
    exit $LASTEXITCODE
}

if (-not (Test-Path $exePath)) {
    Write-Error "Expected output executable not found: $exePath"
    exit 1
}

$fileInfo = Get-Item $exePath
Write-Host "Build succeeded: $($fileInfo.FullName) ($([math]::Round($fileInfo.Length / 1KB, 1)) KB)" -ForegroundColor Green

if ($Run) {
    Write-Host "Launching xEmulator..." -ForegroundColor Cyan
    Start-Process -FilePath $exePath -WorkingDirectory $fileInfo.DirectoryName
}
