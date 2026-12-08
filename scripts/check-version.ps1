# Verifies that VERSION (repo root) is the single source of the release version:
# - scripts\publish.ps1 resolves its -Version default to it;
# - installer\Parrhesia.iss reads it and its fallback literal matches it.
# Exit code: 0 - everything agrees, 1 - mismatch or invalid VERSION.
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$versionFile = Join-Path $root "VERSION"

if (-not (Test-Path $versionFile)) {
    Write-Host "FAIL: $versionFile not found"
    exit 1
}

$bytes = [System.IO.File]::ReadAllBytes($versionFile)
if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) {
    Write-Host "FAIL: VERSION must not start with a UTF-8 BOM (ISPP would read it as part of the version)"
    exit 1
}

$version = ([System.Text.Encoding]::UTF8.GetString($bytes)).Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') {
    Write-Host "FAIL: VERSION contains '$version' - expected MAJOR.MINOR.PATCH"
    exit 1
}
Write-Host "VERSION: $version"

$problems = @()

# 1) publish.ps1 - ask the script itself which version it would use.
$publish = Join-Path $PSScriptRoot "publish.ps1"
try {
    $publishVersion = (& $publish -ResolveVersion | Select-Object -Last 1)
    if (-not $publishVersion) {
        $problems += "publish.ps1 did not report a version"
    } elseif ($publishVersion -ne $version) {
        $problems += "publish.ps1 resolves '$publishVersion' but VERSION is '$version'"
    }
} catch {
    $problems += "publish.ps1 failed to resolve the version: $($_.Exception.Message)"
}

# 2) installer - the .iss reads VERSION when present and keeps a fallback
#    literal for the case when the file is missing; both must agree with VERSION.
$iss = Join-Path $root "installer\Parrhesia.iss"
if (-not (Test-Path $iss)) {
    $problems += "installer\Parrhesia.iss not found"
} else {
    $issText = Get-Content -Path $iss -Raw
    if (($issText -notmatch 'FileOpen\s*\(') -or ($issText -notmatch 'VERSION')) {
        $problems += "Parrhesia.iss no longer reads the VERSION file"
    }
    $fallback = [regex]::Match($issText, '#define\s+FallbackVersion\s+"([^"]+)"')
    if (-not $fallback.Success) {
        $problems += "Parrhesia.iss has no '#define FallbackVersion ""...""' literal to verify"
    } elseif ($fallback.Groups[1].Value -ne $version) {
        $problems += "Parrhesia.iss fallback is '$($fallback.Groups[1].Value)' but VERSION is '$version'"
    }
}

if ($problems.Count -gt 0) {
    foreach ($problem in $problems) {
        Write-Host "FAIL: $problem"
    }
    exit 1
}

Write-Host "OK: VERSION $version matches publish.ps1 and installer\Parrhesia.iss"
exit 0
