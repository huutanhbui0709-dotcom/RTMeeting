<#
.SYNOPSIS
Builds a self-contained portable Windows x64 bundle for So Hop (RTMeeting) so any teammate can unzip and run with zero prerequisites.

.PARAMETER IncludeGipformer
Include local Vietnamese offline model (models\gipformer1.5-68M-rnnt, ~258 MB, CC BY-NC 4.0).
Pass -IncludeGipformer:$false for a lighter (~150 MB) MIT/Apache-only commercial-safe bundle.
#>
param(
    [bool]$IncludeGipformer = $true,
    [string]$OutRoot = "",
    [string]$BundleName = "SoHop-Portable"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutRoot)) {
    $OutRoot = Join-Path $root "dist"
}
if (-not $IncludeGipformer -and $BundleName -eq "SoHop-Portable") {
    $BundleName = "SoHop-Portable-Lite"
}

$bundleDir = Join-Path $OutRoot $BundleName
$zipPath = Join-Path $OutRoot "$BundleName-win-x64.zip"

Write-Host "[1/6] Cleaning output directory: $bundleDir"
New-Item -ItemType Directory -Force -Path $OutRoot | Out-Null
if (Test-Path $bundleDir) { Remove-Item $bundleDir -Recurse -Force }
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
New-Item -ItemType Directory -Force -Path $bundleDir | Out-Null

Write-Host "[2/6] Publishing self-contained win-x64 Worker + Tray..."
dotnet publish (Join-Path $root "desktop\RTMeeting.Worker\RTMeeting.Worker.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:DebugType=None -p:DebugSymbols=false -o $bundleDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish RTMeeting.Worker failed (exit $LASTEXITCODE)" }

dotnet publish (Join-Path $root "desktop\RTMeeting.Tray\RTMeeting.Tray.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:DebugType=None -p:DebugSymbols=false -o $bundleDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish RTMeeting.Tray failed (exit $LASTEXITCODE)" }

Write-Host "[3/6] Writing portable limits.config.json (relative model paths)..."
$srcConfig = Join-Path $root "limits.config.json"
$dstConfig = Join-Path $bundleDir "limits.config.json"
$cfgObj = Get-Content $srcConfig -Raw -Encoding UTF8 | ConvertFrom-Json
$cfgObj.audio.silero_vad_model = "models/silero_vad.onnx"
$cfgObj.engines.stt.gipformer.enabled = [bool]$IncludeGipformer
$cfgObj.engines.stt.gipformer.model_dir = "models/gipformer1.5-68M-rnnt"
$cfgObj.engines.diarization.local_pyannote_model = "models/sherpa-onnx-pyannote-segmentation-3-0/model.onnx"
$cfgObj.engines.diarization.local_embedding_model = "models/3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx"
$cfgJson = $cfgObj | ConvertTo-Json -Depth 12
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($dstConfig, $cfgJson + "`n", $utf8NoBom)

Write-Host "[4/6] Bundling ffmpeg.exe..."
$ffmpegSrc = $null
$cmd = Get-Command ffmpeg.exe -ErrorAction SilentlyContinue
if ($cmd -and (Test-Path $cmd.Source)) {
    $ffmpegSrc = $cmd.Source
}
if (-not $ffmpegSrc) {
    $wingetPkgs = Join-Path $env:LOCALAPPDATA "Microsoft\WinGet\Packages"
    if (Test-Path $wingetPkgs) {
        $found = Get-ChildItem -Path $wingetPkgs -Filter "ffmpeg.exe" -Recurse -File -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($found) { $ffmpegSrc = $found.FullName }
    }
}
if (-not $ffmpegSrc) {
    $wingetLink = Join-Path $env:LOCALAPPDATA "Microsoft\WinGet\Links\ffmpeg.exe"
    if (Test-Path $wingetLink) { $ffmpegSrc = $wingetLink }
}
if (-not $ffmpegSrc -or -not (Test-Path $ffmpegSrc)) {
    throw "Could not find ffmpeg.exe on PATH or WinGet Packages. Install ffmpeg first."
}
Copy-Item $ffmpegSrc (Join-Path $bundleDir "ffmpeg.exe") -Force
Write-Host "      Bundled ffmpeg from: $ffmpegSrc"

Write-Host "[5/6] Copying local ONNX models & quick-start guide..."
$modelsSrc = Join-Path $root "models"
$modelsDst = Join-Path $bundleDir "models"
New-Item -ItemType Directory -Force -Path $modelsDst | Out-Null

$requiredModelFiles = @(
    "silero_vad.onnx",
    "3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx",
    "sherpa-onnx-pyannote-segmentation-3-0\model.onnx",
    "sherpa-onnx-pyannote-segmentation-3-0\LICENSE"
)
if ($IncludeGipformer) {
    $requiredModelFiles += @(
        "gipformer1.5-68M-rnnt\encoder.onnx",
        "gipformer1.5-68M-rnnt\decoder.onnx",
        "gipformer1.5-68M-rnnt\joiner.onnx",
        "gipformer1.5-68M-rnnt\tokens.txt"
    )
}
foreach ($rel in $requiredModelFiles) {
    $src = Join-Path $modelsSrc $rel
    if (-not (Test-Path $src)) {
        throw "Required model file missing: $src"
    }
    $dst = Join-Path $modelsDst $rel
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dst) | Out-Null
    Copy-Item $src $dst -Force
}

$guideSrc = Join-Path $PSScriptRoot "HUONG_DAN_CAI_DAT.txt"
Copy-Item $guideSrc (Join-Path $bundleDir "HUONG_DAN_CAI_DAT.txt") -Force

Write-Host "[6/6] Compressing archive: $zipPath"
$tarCmd = Get-Command tar.exe -ErrorAction SilentlyContinue
if ($tarCmd) {
    & tar.exe -a -c -f $zipPath -C $OutRoot $BundleName
    if ($LASTEXITCODE -ne 0) { throw "tar.exe zip compression failed (exit $LASTEXITCODE)" }
} else {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($bundleDir, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $true)
}

$folderBytes = (Get-ChildItem -Path $bundleDir -Recurse -File | Measure-Object -Property Length -Sum).Sum
$zipBytes = (Get-Item $zipPath).Length
Write-Host ""
Write-Host "Portable bundle ready:"
Write-Host ("  Folder : {0} ({1:N1} MB)" -f $bundleDir, ($folderBytes / 1MB))
Write-Host ("  Zip    : {0} ({1:N1} MB)" -f $zipPath, ($zipBytes / 1MB))
Write-Host ("  Gipformer included: {0}" -f $IncludeGipformer)
