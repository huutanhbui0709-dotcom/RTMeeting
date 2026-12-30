<#
.SYNOPSIS
Đóng gói bản phát hành Windows (RTMeeting.Tray + RTMeeting.Worker + limits.config.json) vào desktop\publish.
#>
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $root "desktop\publish"
if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

dotnet publish (Join-Path $root "desktop\RTMeeting.Tray\RTMeeting.Tray.csproj") -c Release -r win-x64 --self-contained false -o $outDir
dotnet publish (Join-Path $root "desktop\RTMeeting.Worker\RTMeeting.Worker.csproj") -c Release -r win-x64 --self-contained false -o $outDir
Copy-Item (Join-Path $root "limits.config.json") (Join-Path $outDir "limits.config.json") -Force

Write-Host "Da dong goi tai: $outDir"
