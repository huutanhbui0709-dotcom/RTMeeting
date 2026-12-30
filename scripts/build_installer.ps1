<#
.SYNOPSIS
Builds a standard single-file Windows installer (SoHop-Setup-win-x64.exe) using Inno Setup 6.

.PARAMETER IncludeGipformer
Include local Vietnamese offline model (~258 MB, CC BY-NC 4.0). Pass -IncludeGipformer:$false for a lighter commercial-safe installer.

.PARAMETER RebuildPortable
Force re-running build_portable.ps1 before compiling the .exe installer.
#>
param(
    [bool]$IncludeGipformer = $true,
    [switch]$RebuildPortable,
    [string]$AppVersion = "1.0.0"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$bundleName = if ($IncludeGipformer) { "SoHop-Portable" } else { "SoHop-Portable-Lite" }
$outputName = if ($IncludeGipformer) { "SoHop-Setup-win-x64" } else { "SoHop-Setup-Lite-win-x64" }
$sourceDir = Join-Path (Join-Path $root "dist") $bundleName

if ($RebuildPortable -or -not (Test-Path (Join-Path $sourceDir "RTMeeting.Tray.exe"))) {
    Write-Host "[1/3] Building portable payload first..."
    & (Join-Path $PSScriptRoot "build_portable.ps1") -IncludeGipformer:$IncludeGipformer -BundleName $bundleName
    if ($LASTEXITCODE -ne 0) { throw "build_portable.ps1 failed (exit $LASTEXITCODE)" }
} else {
    Write-Host "[1/3] Reusing existing portable payload: $sourceDir"
}

$isccCandidates = @(
    (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    $cmd = Get-Command iscc.exe -ErrorAction SilentlyContinue
    if ($cmd) { $iscc = $cmd.Source }
}
if (-not $iscc) {
    throw "Inno Setup 6 (ISCC.exe) not found. Install via: winget install --id JRSoftware.InnoSetup --scope user"
}

Write-Host "[2/3] Ensuring UTF-8 BOM on Inno Setup script for Vietnamese Unicode..."
$issPath = Join-Path $PSScriptRoot "SoHop-Setup.iss"
$issText = [System.IO.File]::ReadAllText($issPath, [System.Text.Encoding]::UTF8)
[System.IO.File]::WriteAllText($issPath, $issText, (New-Object System.Text.UTF8Encoding($true)))

Write-Host "[3/3] Compiling Windows installer with ISCC..."
& $iscc "/DSourceDir=$sourceDir" "/DOutputName=$outputName" "/DAppVersion=$AppVersion" $issPath
if ($LASTEXITCODE -ne 0) { throw "ISCC.exe failed (exit $LASTEXITCODE)" }

$exePath = Join-Path (Join-Path $root "dist") "$outputName.exe"
if (-not (Test-Path $exePath)) { throw "Expected installer not created: $exePath" }
$sizeMb = (Get-Item $exePath).Length / 1MB
Write-Host ""
Write-Host ("Installer ready: {0} ({1:N1} MB)" -f $exePath, $sizeMb)
