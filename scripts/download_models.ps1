<#
.SYNOPSIS
Tải các model cục bộ ONNX cho RTMeeting.Worker (Gipformer 1.5, Silero VAD, Pyannote Segmentation 3.0, 3D-Speaker CAM++).
Lưu ý giấy phép: Gipformer 1.5 68M mang giấy phép CC BY-NC 4.0 (chỉ dùng cá nhân phi thương mại).
#>
param(
    [switch]$IncludeGipformerV1Mit,
    [string]$ModelsDir = (Join-Path $PSScriptRoot "..\models")
)

$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force -Path $ModelsDir | Out-Null

function Get-FileIfMissing([string]$Url, [string]$OutPath) {
    if (Test-Path $OutPath) {
        Write-Host "Da ton tai: $OutPath"
        return
    }
    Write-Host "Dang tai: $Url"
    Invoke-WebRequest -Uri $Url -OutFile $OutPath -UseBasicParsing
}

# 1. Silero VAD
Get-FileIfMissing `
    "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx" `
    (Join-Path $ModelsDir "silero_vad.onnx")

# 2. Gipformer 1.5 68M RNN-T (CC BY-NC 4.0 - Personal use)
$gipName = if ($IncludeGipformerV1Mit) { "gipformer-68M-rnnt" } else { "gipformer1.5-68M-rnnt" }
$gipRepo = "g-group-ai-lab/$gipName"
$gipDir = Join-Path $ModelsDir $gipName
New-Item -ItemType Directory -Force -Path $gipDir | Out-Null
foreach ($f in @("encoder.onnx", "decoder.onnx", "joiner.onnx", "tokens.txt")) {
    Get-FileIfMissing "https://huggingface.co/$gipRepo/resolve/main/$f" (Join-Path $gipDir $f)
}

# 3. Pyannote Segmentation 3.0
$pyArchive = Join-Path $ModelsDir "sherpa-onnx-pyannote-segmentation-3-0.tar.bz2"
if (-not (Test-Path (Join-Path $ModelsDir "sherpa-onnx-pyannote-segmentation-3-0\model.onnx"))) {
    Get-FileIfMissing `
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-segmentation-models/sherpa-onnx-pyannote-segmentation-3-0.tar.bz2" `
        $pyArchive
    tar -xjf $pyArchive -C $ModelsDir
    Remove-Item $pyArchive -Force
}

# 4. 3D-Speaker CAM++ embedding (zh/en, tốt cho giọng châu Á & giọng nữ)
Get-FileIfMissing `
    "https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx" `
    (Join-Path $ModelsDir "3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx")

Write-Host "Hoan tat tai model vao: $ModelsDir"
