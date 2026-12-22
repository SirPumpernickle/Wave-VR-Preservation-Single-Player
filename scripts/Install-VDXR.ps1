<#
.SYNOPSIS
    Installs (or restores) OpenComposite OpenXR (VDXR) into a TheWaveVR / Wave game directory
    so it runs directly through Virtual Desktop's VDXR runtime without launching SteamVR.
.DESCRIPTION
    Replaces TheWaveVR_Data\Plugins\openvr_api.dll with OpenComposite's 64-bit OpenXR DLL
    (backing up the original as openvr_api.dll.steamvr.bak) and writes opencomposite.ini.
    Steam still needs to be running for Steamworks authentication, but SteamVR is bypassed.
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$GameDir,
    [string]$OpenCompositeDll = "",
    [switch]$Restore
)

if ([string]::IsNullOrWhiteSpace($OpenCompositeDll)) {
    $localDll = Join-Path $PSScriptRoot "openvr_api.dll"
    if (Test-Path $localDll) {
        $OpenCompositeDll = $localDll
    } else {
        $OpenCompositeDll = Join-Path (Split-Path -Parent $PSScriptRoot) "tools\opencomposite\openvr_api.dll"
    }
}

$ErrorActionPreference = "Stop"

# Support both direct game root (containing TheWaveVR_Data) and wrapper folders (like CWaveBackup\Wave)
$pluginsDir = Join-Path $GameDir "TheWaveVR_Data\Plugins"
if (-not (Test-Path $pluginsDir)) {
    $altPlugins = Join-Path $GameDir "Wave\TheWaveVR_Data\Plugins"
    if (Test-Path $altPlugins) {
        $pluginsDir = $altPlugins
    } else {
        throw "Could not find TheWaveVR_Data\Plugins under '$GameDir'"
    }
}

$targetDll = Join-Path $pluginsDir "openvr_api.dll"
$backupDll = "$targetDll.steamvr.bak"
$iniPath = Join-Path $pluginsDir "opencomposite.ini"

if ($Restore) {
    if (-not (Test-Path $backupDll)) {
        throw "SteamVR backup not found at $backupDll"
    }
    Copy-Item -Force $backupDll $targetDll
    if (Test-Path $iniPath) { Remove-Item $iniPath -Force }
    Write-Host "Restored original SteamVR openvr_api.dll in $pluginsDir" -ForegroundColor Green
    exit 0
}

if (-not (Test-Path $OpenCompositeDll)) {
    throw "OpenComposite DLL not found at $OpenCompositeDll"
}

if (-not (Test-Path $backupDll) -and (Test-Path $targetDll)) {
    Copy-Item $targetDll $backupDll
    Write-Host "Backed up SteamVR DLL -> $backupDll" -ForegroundColor Cyan
}

Copy-Item -Force $OpenCompositeDll $targetDll

$iniContent = @"
# OpenComposite (OpenXR -> VDXR) configuration for TheWaveVR / Wave
initUsingVulkan=false
admitUnknownProps=true
invertUsingShaders=true
"@
[System.IO.File]::WriteAllText($iniPath, $iniContent, [System.Text.UTF8Encoding]::new($false))

Write-Host "Installed OpenComposite (VDXR) -> $targetDll" -ForegroundColor Green
