# Rebuild AMVConverter.exe (ASCII-only so Windows PowerShell 5.1 parses it cleanly).
# Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 [-Ffmpeg <path\to\ffmpeg.exe>]
param([string]$Ffmpeg = "")

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$src  = Join-Path $here "AmvConverter.cs"
$out  = Join-Path $here "AMVConverter.exe"

$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR "Microsoft.NET\Framework\v4.0.30319\csc.exe" }
if (-not (Test-Path $csc)) { throw "csc.exe (.NET Framework 4.x) not found." }

if (-not $Ffmpeg -and $env:AMV_FFMPEG -and (Test-Path $env:AMV_FFMPEG)) { $Ffmpeg = $env:AMV_FFMPEG }
if (-not $Ffmpeg) {
    $cmd = Get-Command ffmpeg.exe -ErrorAction SilentlyContinue
    if ($cmd) { $Ffmpeg = $cmd.Source }
}
if (-not $Ffmpeg -or -not (Test-Path $Ffmpeg)) {
    throw "ffmpeg.exe not found. Pass -Ffmpeg <path> (any recent ffmpeg with amv, libmp3lame and adpcm_ima_amv encoders)."
}

Write-Host "csc    : $csc"
Write-Host "ffmpeg : $Ffmpeg ($((Get-Item $Ffmpeg).Length) bytes)"
Write-Host "source : $src"

& $csc /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 `
    /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Core.dll `
    "/resource:$Ffmpeg,ffmpeg.exe" "/out:$out" $src
if ($LASTEXITCODE -ne 0) { throw "csc failed with exit code $LASTEXITCODE" }
Write-Host "OK -> $out ($((Get-Item $out).Length) bytes)"
