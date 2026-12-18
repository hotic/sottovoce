# Build and test Sottovoce for Windows (Rust CPU server + WinUI 3 client + Core unit tests).
# Usage: .\scripts\build.ps1 [-Configuration Debug|Release] [-SkipServer] [-SkipTests]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [switch]$SkipServer,
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$winRoot = Split-Path -Parent $PSScriptRoot
$repoRoot = Split-Path -Parent $winRoot
$stage = Join-Path $winRoot "stage"

if (-not $SkipServer) {
    Write-Host "Building Rust server (Candle CPU, zero external DLLs)..."
    Push-Location $repoRoot
    try {
        cargo build --release --locked
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    } finally {
        Pop-Location
    }
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    Copy-Item (Join-Path $repoRoot "target\release\sottovoce.exe") (Join-Path $stage "sottovoce-server.exe") -Force
}

if (-not $SkipTests) {
    Write-Host "Running Sottovoce.Core unit tests..."
    dotnet test (Join-Path $winRoot "tests\Sottovoce.Tests\Sottovoce.Tests.csproj") -c $Configuration -nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host "Building Sottovoce.App (WinUI 3, win-x64)..."
dotnet build (Join-Path $winRoot "src\Sottovoce.App\Sottovoce.App.csproj") `
    -c $Configuration -p:Platform=x64 -nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
