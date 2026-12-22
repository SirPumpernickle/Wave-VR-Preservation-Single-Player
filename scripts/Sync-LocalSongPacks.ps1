param(
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\content\app_453000\depot_453001",
    [string]$DestDir = (Join-Path $env:USERPROFILE "Music\TheWaveVR")
)

$ErrorActionPreference = "Stop"
$srcDir = Join-Path $GameDir "TheWaveVR_Data\SongPacks"

if (-not (Test-Path $srcDir)) {
    throw "SongPacks folder not found at $srcDir"
}

New-Item -ItemType Directory -Force -Path $DestDir | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $DestDir "MySongs") | Out-Null

$copied = 0
Get-ChildItem -Directory $srcDir | ForEach-Object {
    $crateDest = Join-Path $DestDir $_.Name
    New-Item -ItemType Directory -Force -Path $crateDest | Out-Null
    Get-ChildItem -File -Filter "*.mp3" $_.FullName | ForEach-Object {
        $target = Join-Path $crateDest $_.Name
        if (-not (Test-Path $target)) {
            Copy-Item $_.FullName $target
            $copied++
        }
    }
}

Write-Host "Synced unencrypted SongPacks into $DestDir ($copied new MP3 files copied)." -ForegroundColor Green
Write-Host "You can also drop your own MP3s into any subfolder of $DestDir (e.g. MySongs)." -ForegroundColor Cyan
