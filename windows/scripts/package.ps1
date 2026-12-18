# Publish self-contained WinUI 3 Sottovoce for win-x64 with bundled CPU server and package as ZIP.
# Usage: .\scripts\package.ps1 [-SkipTests] [-SkipServer]
param(
    [switch]$SkipTests,
    [switch]$SkipServer
)

$ErrorActionPreference = "Stop"
$winRoot = Split-Path -Parent $PSScriptRoot
$repoRoot = Split-Path -Parent $winRoot
$dist = Join-Path $winRoot "dist"
$project = Join-Path $winRoot "src\Sottovoce.App\Sottovoce.App.csproj"

# Sync version from Cargo.toml so Rust server and Windows app stay aligned.
$cargoToml = Get-Content (Join-Path $repoRoot "Cargo.toml") -Raw
if ($cargoToml -notmatch '(?m)^version\s*=\s*"([^"]+)"') {
    throw "Could not read version from Cargo.toml"
}
$version = $Matches[1]

& (Join-Path $PSScriptRoot "build.ps1") -Configuration Release -SkipServer:$SkipServer -SkipTests:$SkipTests
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if (Test-Path $dist) { Remove-Item -Recurse -Force $dist }
$name = "Sottovoce-$version-win-x64"
$publish = Join-Path $dist $name

dotnet publish $project -c Release -r win-x64 --self-contained `
    -p:Platform=x64 `
    -p:Version=$version `
    -p:PublishReadyToRun=true `
    -p:DebugType=None `
    -o $publish -nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Copy-Item (Join-Path $PSScriptRoot "install.ps1") (Join-Path $publish "install.ps1") -Force

$zip = Join-Path $dist "$name.zip"
Compress-Archive -Path (Join-Path $publish "*") -DestinationPath $zip -Force

$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $(Split-Path -Leaf $zip)" | Out-File -Encoding ascii (Join-Path $dist "Sottovoce-win-x64.sha256")

$folderMB = (Get-ChildItem $publish -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
"{0}  {1:N1} MB" -f $publish, $folderMB
"{0}  {1:N1} MB" -f $zip, ((Get-Item $zip).Length / 1MB)
