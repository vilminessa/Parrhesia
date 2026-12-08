# Publishes Parrhesia as a runnable folder (Release, framework-dependent by default).
# Version comes from the VERSION file in the repository root unless -Version is given.
# Usage:
#   ./scripts/publish.ps1                  # folder + zip, version from VERSION
#   ./scripts/publish.ps1 -SelfContained   # self-contained publish
#   ./scripts/publish.ps1 -Version 0.2.0   # explicit version override
#   ./scripts/publish.ps1 -ResolveVersion  # print the effective version and exit
param(
    [string]$Version,

    [switch]$SelfContained,

    [string]$Output = "artifacts/publish",

    [switch]$ResolveVersion
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

function Get-RepoVersion {
    $file = Join-Path $root "VERSION"
    if (-not (Test-Path $file)) {
        throw "VERSION file not found: $file (pass -Version explicitly)"
    }
    $value = (Get-Content -Path $file -Raw).Trim()
    if ($value -notmatch '^\d+\.\d+\.\d+$') {
        throw "Invalid version '$value' in $file - expected MAJOR.MINOR.PATCH"
    }
    return $value
}

if (-not $Version) {
    $Version = Get-RepoVersion
} elseif ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Invalid -Version '$Version' - expected MAJOR.MINOR.PATCH"
}

if ($ResolveVersion) {
    Write-Output $Version
    return
}

$project = Join-Path $root "src\Parrhesia.App\Parrhesia.App.csproj"
$out = Join-Path $root $Output

if (Test-Path $out) {
    Remove-Item $out -Recurse -Force
}

$publishArgs = @(
    "publish", $project,
    "-c", "Release",
    "-p:Version=$Version",
    "--output", $out,
    "--nologo"
)
if ($SelfContained) {
    $publishArgs += @("--self-contained", "true")
} else {
    $publishArgs += @("--self-contained", "false")
}

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed ($LASTEXITCODE)"
}

$exe = Join-Path $out "Parrhesia.App.exe"
if (-not (Test-Path $exe)) {
    throw "publish output has no Parrhesia.App.exe"
}

$shim = Join-Path $out "parr_vst3_shim.dll"
if (-not (Test-Path $shim)) {
    Write-Warning "parr_vst3_shim.dll is MISSING - VST3 plugins will not load. Build it first: src\Parrhesia.Plugins\native\vst3-shim\build-vst3-shim.bat"
}

$zip = Join-Path $root "artifacts\Parrhesia-$Version.zip"
if (Test-Path $zip) {
    Remove-Item $zip -Force
}
Compress-Archive -Path (Join-Path $out "*") -DestinationPath $zip

Write-Host "OK: $out"
Write-Host "OK: $zip"
Write-Host "Run: $exe (requires .NET10 Desktop Runtime unless -SelfContained)"
