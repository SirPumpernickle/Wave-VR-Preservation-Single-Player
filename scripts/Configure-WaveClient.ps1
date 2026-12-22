<#
.SYNOPSIS
    Configures any TheWaveVR / Wave client build (2017-2020) to connect to a local WaveServer emulator.
.DESCRIPTION
    Automatically detects NetworkManager.config version (v5, v6, or v8), creates a one-time .orig.bak backup,
    and sets OverrideServerSettings = true with the chosen ServerAddress and ServerPort.
    Use -Restore to revert to the original Steam config file.
#>
param(
    [string]$GameDir = "H:\WaveVersionBackups\2018Jun4-Redownload",
    [string]$ServerAddress = "127.0.0.1",
    [int]$ServerPort = 5055,
    [switch]$Restore
)

$ErrorActionPreference = "Stop"
$dataDir = Join-Path $GameDir "TheWaveVR_Data"
$netConfig = Join-Path $dataDir "NetworkManager.config"
$backup = "$netConfig.orig.bak"

if (-not (Test-Path $netConfig)) {
    throw "Could not find $netConfig"
}

if ($Restore) {
    if (-not (Test-Path $backup)) {
        throw "Backup not found at $backup"
    }
    Copy-Item -Force $backup $netConfig
    Write-Host "Restored original NetworkManager.config from $backup" -ForegroundColor Green

    $asmDll = Join-Path $dataDir "Managed\Assembly-CSharp.dll"
    $asmBak = "$asmDll.orig.bak"
    if (Test-Path $asmBak) {
        Copy-Item -Force $asmBak $asmDll
        Write-Host "Restored original Assembly-CSharp.dll from $asmBak" -ForegroundColor Green
    }
    exit 0
}

if (-not (Test-Path $backup)) {
    Copy-Item $netConfig $backup
    Write-Host "Backed up original NetworkManager.config to $backup" -ForegroundColor Cyan
}

$existingRaw = Get-Content $netConfig -Raw
$configVersion = 6
try {
    $parsed = $existingRaw | ConvertFrom-Json
    if ($null -ne $parsed.ConfigVersion) { $configVersion = [int]$parsed.ConfigVersion }
} catch { }

if ($configVersion -ge 8) {
    # 2018Nov1 (0.13.0 Photon), 2019Dec13 (0.23.2 TonTon), CWaveBackup (0.25.0 TonTon)
    $newObj = [ordered]@{
        ConfigVersion = $configVersion
        ApplicationCloudID = ""
        OverrideServerSettings = $true
        ServerAddress = $ServerAddress
        ServerPort = $ServerPort
        BackEndKey = ""
        PreferredGameServerAddress = ""
        ForceAttendeesNonStreamingMode = $false
        ForceMaxPlayersPerRoom = 0
        CustomRoomFilter = ""
        CustomRoomGuid = ""
    }
} elseif ($configVersion -eq 5) {
    # 2017Dec21 (0.7.4beta Photon)
    $newObj = [ordered]@{
        ConfigVersion = 5
        ApplicationCloudID = "5adf56cd-9183-40d5-9d6c-0e1eafef3f62"
        HostingOption = 2
        OverrideServerSettings = $true
        ServerAddress = $ServerAddress
        ServerPort = $ServerPort
        PreferredGameServerAddress = ""
    }
} else {
    # 2018Jun4 (0.10.0beta) & 2018Aug30 (0.12.0steam) Photon
    $newObj = [ordered]@{
        ConfigVersion = $configVersion
        ApplicationCloudID = "5adf56cd-9183-40d5-9d6c-0e1eafef3f62"
        HostingOption = 2
        OverrideServerSettings = $true
        ServerAddress = $ServerAddress
        ServerPort = $ServerPort
        PreferredGameServerAddress = ""
        ForcedPerformerAssetBundle = "grimecraft.unity3d"
        ForceAttendeesNonStreamingMode = $false
        ForceMaxPlayersPerRoom = 0
        CustomRoomFilter = ""
        CustomRoomGuid = ""
    }
}

$newConfig = $newObj | ConvertTo-Json -Compress
[System.IO.File]::WriteAllText($netConfig, $newConfig, [System.Text.UTF8Encoding]::new($false))
Write-Host "Updated $netConfig (ConfigVersion=$configVersion) -> $ServerAddress`:$ServerPort" -ForegroundColor Green

# Apply clean-room client patches (local Poly HTTP, DJ tutorial fallback, Solo Trips, HDR skybox fix, etc.)
$patcherExe = Join-Path $PSScriptRoot "WaveClientPatcher.exe"
$asmDll = Join-Path $dataDir "Managed\Assembly-CSharp.dll"
if ((Test-Path $patcherExe) -and (Test-Path $asmDll)) {
    Write-Host ""
    Write-Host "Applying clean-room client patches via WaveClientPatcher.exe..." -ForegroundColor Cyan
    & $patcherExe $asmDll
    if ($LASTEXITCODE -ne 0) {
        throw "WaveClientPatcher.exe failed with exit code $LASTEXITCODE"
    }
} elseif (-not (Test-Path $asmDll)) {
    Write-Host "Note: Assembly-CSharp.dll not found at $asmDll (skipped client patches)." -ForegroundColor Yellow
}

Write-Host "Run with -Restore to revert to the original Steam files." -ForegroundColor Gray
