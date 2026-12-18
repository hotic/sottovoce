# Install Sottovoce for the current user under %LOCALAPPDATA%\Programs\Sottovoce and create a Start Menu shortcut.
# Usage: .\install.ps1 [-NoLaunch]
param([switch]$NoLaunch)

$ErrorActionPreference = "Stop"
$source = $PSScriptRoot
if (-not (Test-Path (Join-Path $source "Sottovoce.exe"))) {
    $winRoot = Split-Path -Parent $PSScriptRoot
    $distDir = Get-ChildItem (Join-Path $winRoot "dist") -Directory -Filter "Sottovoce-*-win-x64" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $distDir) {
        throw "Sottovoce.exe not found next to install.ps1 or under windows\dist. Run .\scripts\package.ps1 first."
    }
    $source = $distDir.FullName
}

$target = Join-Path $env:LOCALAPPDATA "Programs\Sottovoce"

# Stop running Sottovoce instances cleanly before replacing binaries.
Get-Process -Name "Sottovoce", "sottovoce-server" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400

if (Test-Path $target) {
    Remove-Item -Recurse -Force $target
}
New-Item -ItemType Directory -Force -Path $target | Out-Null
Copy-Item (Join-Path $source "*") $target -Recurse -Force

# Create Start Menu shortcut.
$startMenu = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs"
$lnkPath = Join-Path $startMenu "Sottovoce.lnk"
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($lnkPath)
$shortcut.TargetPath = Join-Path $target "Sottovoce.exe"
$shortcut.WorkingDirectory = $target
$shortcut.IconLocation = Join-Path $target "Assets\AppIcon.ico"
$shortcut.Description = "Sottovoce local speech recognition"
$shortcut.Save()

Write-Host "Installed Sottovoce to $target"
if (-not $NoLaunch) {
    Start-Process (Join-Path $target "Sottovoce.exe")
}
