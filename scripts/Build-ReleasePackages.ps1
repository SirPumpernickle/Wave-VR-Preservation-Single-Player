<#
.SYNOPSIS
    Builds clean, redistributable release zip packages for all 6 WaveServer versions
    plus a clean source-code zip (WaveServer_Source.zip) under packages\.
.DESCRIPTION
    - Zero copyrighted game files, zero personal user data, zero private decryption keys.
    - Each version zip includes:
        * Self-contained WaveServer_<Version>.exe (win-x64)
        * Self-contained WaveClientPatcher.exe (clean-room Mono.Cecil client patcher)
        * Clean default server.json (with SoloTrips=true)
        * Setup-WaveClient.bat + Configure-Client.ps1 (1-click config + patch + backup/restore)
        * Reset-UserData.bat + Sync-LocalSongPacks.ps1
        * README.txt tailored to that build
        * Optional VDXR_OpenComposite\ folder on Unity 2019 builds (2019Dec13, 2020CWave)
    - WaveServer_Source.zip includes the complete .NET 10 source tree (src, tests, tools, scripts, README, slnx).
#>
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$serverProj = Join-Path $repoRoot "src\WaveServer\WaveServer.csproj"
$patcherProj = Join-Path $repoRoot "tools\PatchWaveCameras\PatchWaveCameras.csproj"
$packagesRoot = Join-Path $repoRoot "packages"
$stagingRoot = Join-Path $packagesRoot "_staging"

if (Test-Path $stagingRoot) { Remove-Item -Recurse -Force $stagingRoot }
New-Item -ItemType Directory -Force -Path $packagesRoot, $stagingRoot | Out-Null

# 1. Publish self-contained single-file WaveClientPatcher.exe once
$patcherStage = Join-Path $stagingRoot "patcher"
Write-Host "=== Publishing WaveClientPatcher.exe ===" -ForegroundColor Cyan
dotnet publish $patcherProj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:AssemblyName=WaveClientPatcher `
    -o $patcherStage
if ($LASTEXITCODE -ne 0) { throw "Failed to publish WaveClientPatcher.exe" }
$patcherExePath = Join-Path $patcherStage "WaveClientPatcher.exe"

$targets = @(
    @{
        Profile = "2017Dec21"
        ZipName = "WaveServer_2017Dec21_v0.7.4.zip"
        Folder = "2017Dec21_v0.7.4"
        Exe = "WaveServer_2017Dec21"
        Protocol = "Photon"
        MasterPort = 5055
        GamePort = 5056
        BuildLabel = "0.7.4.196beta (Unity 5.6.1f1)"
        SupportsVdxr = $false
        Notes = "Classic 2017 venues (DarkRockRoom, CubeRoom, HeavyGrinder, TiltBlocksVenue, TokiLand, AshKoosha, SLVR). Requires SteamVR."
    },
    @{
        Profile = "2018Jun4"
        ZipName = "WaveServer_2018Jun4_v0.10.0.zip"
        Folder = "2018Jun4_v0.10.0"
        Exe = "WaveServer_2018Jun4"
        Protocol = "Photon"
        MasterPort = 5055
        GamePort = 5056
        BuildLabel = "0.10.0.282beta (Unity 2017.3.0f3)"
        SupportsVdxr = $false
        Notes = "Includes GlitchMob, GratefulDead (restored by WaveClientPatcher!), Ready Player One (RP1 / RP1Robo), TokiLand, AshKoosha, SLVR. Requires SteamVR."
    },
    @{
        Profile = "2018Aug30"
        ZipName = "WaveServer_2018Aug30_v0.12.0.zip"
        Folder = "2018Aug30_v0.12.0"
        Exe = "WaveServer_2018Aug30"
        Protocol = "Photon"
        MasterPort = 5055
        GamePort = 5056
        BuildLabel = "0.12.0.331steam (Unity 2017.3.0f3)"
        SupportsVdxr = $false
        Notes = "Adds Imogen Heap & SocialLobbyNext, plus GlitchMob, RP1, TokiLand, AshKoosha, SLVR. Requires SteamVR."
    },
    @{
        Profile = "2018Nov1"
        ZipName = "WaveServer_2018Nov1_v0.13.0.zip"
        Folder = "2018Nov1_v0.13.0"
        Exe = "WaveServer_2018Nov1"
        Protocol = "Photon"
        MasterPort = 5055
        GamePort = 5056
        BuildLabel = "0.13.0.344steam (Unity 2017.3.0f3)"
        SupportsVdxr = $false
        Notes = "Includes WaveMaker prototype, Imogen Heap, GlitchMob, RP1 (DJ booth spawn fixed by WaveClientPatcher), N-Fold, SLVR. Requires SteamVR."
    },
    @{
        Profile = "2019Dec13"
        ZipName = "WaveServer_2019Dec13_v0.23.2.zip"
        Folder = "2019Dec13_v0.23.2"
        Exe = "WaveServer_2019Dec13"
        Protocol = "TonTon"
        MasterPort = 6055
        GamePort = 6056
        BuildLabel = "0.23.2.x.27steam (Unity 2019.1.14f1)"
        SupportsVdxr = $true
        Notes = "Full WaveMaker + local Google Poly 3D model import + HDR skybox fix + Solo Trips. Supports SteamVR or optional VDXR (see VDXR_OpenComposite\)."
    },
    @{
        Profile = "2020CWave"
        ZipName = "WaveServer_2020CWave_v0.25.0.zip"
        Folder = "2020_CWaveBackup_v0.25.0"
        Exe = "WaveServer_2020CWave"
        Protocol = "TonTon"
        MasterPort = 6001
        GamePort = 6002
        BuildLabel = "0.25.0.x.46steam (Unity 2019.1.14f1)"
        SupportsVdxr = $true
        Notes = "Final Steam VR build + full WaveMaker + local Google Poly 3D model import + HDR skybox fix + Solo Trips. Supports SteamVR or optional VDXR (see VDXR_OpenComposite\)."
    }
)

$ocDll = Join-Path $repoRoot "tools\opencomposite\openvr_api.dll"

# 2. Build each per-version clean release zip
foreach ($t in $targets) {
    $stageDir = Join-Path $stagingRoot $t.Folder
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

    Write-Host "=== Packaging $($t.ZipName) ===" -ForegroundColor Cyan

    # Publish clean self-contained server EXE into staging dir
    dotnet publish $serverProj -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true `
        -p:DefaultVersionProfile=$($t.Profile) `
        -p:AssemblyName=$($t.Exe) `
        -o $stageDir
    if ($LASTEXITCODE -ne 0) { throw "Publish failed for $($t.Profile)" }
    Get-ChildItem $stageDir -Filter "*.pdb" -ErrorAction SilentlyContinue | Remove-Item -Force

    # Copy WaveClientPatcher.exe (also update the live releases\<Folder>\ copy)
    Copy-Item -Force $patcherExePath (Join-Path $stageDir "WaveClientPatcher.exe")
    $liveRelDir = Join-Path $repoRoot "releases\$($t.Folder)"
    if (Test-Path $liveRelDir) {
        Copy-Item -Force $patcherExePath (Join-Path $liveRelDir "WaveClientPatcher.exe")
    }

    # Write clean default server.json (no user data, no private keys)
    $serverJsonObj = [ordered]@{
        VersionProfile = $t.Profile
        Protocol = $t.Protocol
        BindAddress = "127.0.0.1"
        AdvertisedAddress = "127.0.0.1"
        MasterPort = $t.MasterPort
        GamePort = $t.GamePort
        BlockbusterPort = 4546
        EnablePolyServer = $true
        PolyHttpPort = 4547
        EnablePolyHttps = $false
        PolyHttpsPort = 443
        PolyHttpsCertPath = ""
        PolyHttpsCertPassword = "wave-local-poly"
        ModelsDirectory = ""
        TonTonHailMessage = ""
        DataDirectory = "data"
        DefaultCountryCode = "US"
        StartingMoney = 99999
        DefaultUserTags = @("LocalSongLoading")
        SoloTrips = $true
        VerboseLogging = $false
    }
    $serverJson = $serverJsonObj | ConvertTo-Json -Depth 4
    [System.IO.File]::WriteAllText((Join-Path $stageDir "server.json"), $serverJson, [System.Text.UTF8Encoding]::new($false))

    # Write Configure-Client.ps1 configured for this build's port
    $cfgScript = Get-Content (Join-Path $repoRoot "scripts\Configure-WaveClient.ps1") -Raw
    $cfgScript = $cfgScript.Replace('[string]$GameDir = "H:\WaveVersionBackups\2018Jun4-Redownload",', '[string]$GameDir = ".",')
    $cfgScript = $cfgScript.Replace('[int]$ServerPort = 5055,', "[int]`$ServerPort = $($t.MasterPort),")
    [System.IO.File]::WriteAllText((Join-Path $stageDir "Configure-Client.ps1"), $cfgScript, [System.Text.UTF8Encoding]::new($false))

    # Copy user-friendly .bat helpers (CRLF ASCII) and Sync-LocalSongPacks.ps1
    $setupBat = ((Get-Content (Join-Path $repoRoot "scripts\Setup-WaveClient.bat") -Raw) -replace "`r?`n", "`r`n")
    $setupBat = $setupBat.Replace('__PROFILE__', $t.Folder).Replace('__PORT__', "$($t.MasterPort)")
    [System.IO.File]::WriteAllText((Join-Path $stageDir "Setup-WaveClient.bat"), $setupBat, [System.Text.Encoding]::ASCII)

    $resetBat = ((Get-Content (Join-Path $repoRoot "scripts\Reset-UserData.bat") -Raw) -replace "`r?`n", "`r`n")
    [System.IO.File]::WriteAllText((Join-Path $stageDir "Reset-UserData.bat"), $resetBat, [System.Text.Encoding]::ASCII)

    Copy-Item -Force (Join-Path $repoRoot "scripts\Sync-LocalSongPacks.ps1") (Join-Path $stageDir "Sync-LocalSongPacks.ps1")

    # Optional VDXR (OpenComposite OpenXR) subfolder for Unity 2019 builds
    if ($t.SupportsVdxr -and (Test-Path $ocDll)) {
        $vdxrDir = Join-Path $stageDir "VDXR_OpenComposite"
        New-Item -ItemType Directory -Force -Path $vdxrDir | Out-Null
        Copy-Item -Force $ocDll (Join-Path $vdxrDir "openvr_api.dll")
        Copy-Item -Force (Join-Path $repoRoot "scripts\Install-VDXR.ps1") (Join-Path $vdxrDir "Install-VDXR.ps1")
        $vdxrBat = ((Get-Content (Join-Path $repoRoot "scripts\Install-VDXR.bat") -Raw) -replace "`r?`n", "`r`n")
        [System.IO.File]::WriteAllText((Join-Path $vdxrDir "Install-VDXR.bat"), $vdxrBat, [System.Text.Encoding]::ASCII)
    }

    # Build-specific README.txt
    $vdxrNote = if ($t.SupportsVdxr) {
@"

OPTIONAL - VIRTUAL DESKTOP (VDXR) WITHOUT STEAMVR:
  To run directly via Virtual Desktop's VDXR OpenXR runtime instead of SteamVR:
  1. Set Virtual Desktop Streamer OpenXR runtime to VDXR.
  2. Run VDXR_OpenComposite\Install-VDXR.bat and choose [1] Install VDXR.
     (Choose [2] anytime to restore original SteamVR openvr_api.dll.)
  3. Keep Steam running in the background for Steam login.
"@
    } else { "" }

    $readmeTxt = @"
======================================================================
  WaveServer - Local Preservation Package ($($t.Folder))
  Target Build : $($t.BuildLabel)
  Protocol     : $($t.Protocol) (Master=$($t.MasterPort), Game=$($t.GamePort))
======================================================================

$($t.Notes)

QUICK START (NO .NET INSTALL REQUIRED):
  1. Download your Steam-owned copy of TheWaveVR / Wave (AppID 453000)
     and make sure Steam is running.
  2. Unzip this entire package directly into your Wave install folder
     (the folder containing TheWaveVR.exe), OR into its own folder.
  3. Double-click Setup-WaveClient.bat ONCE:
     - Backs up & updates TheWaveVR_Data\NetworkManager.config -> 127.0.0.1:$($t.MasterPort)
     - Backs up & patches TheWaveVR_Data\Managed\Assembly-CSharp.dll via
       WaveClientPatcher.exe (local Google Poly HTTP, DJ tutorial fix,
       Solo Trips toggle, and version-specific show/camera fixes).
     - To restore your original Steam files anytime, run:
         powershell -ExecutionPolicy Bypass -File Configure-Client.ps1 -GameDir "<WaveFolder>" -Restore
  4. Double-click $($t.Exe).exe and leave the server window open.
  5. Launch TheWaveVR.exe.

SOLO TRIPS (ON / OFF TOGGLE):
  - Default in server.json: "SoloTrips": true
    Hold a Trip item in one hand + hold its trigger, then touch/highlight it
    with your other hand and pull the other trigger to activate it solo.
  - For standard 2-player LAN Trips, set "SoloTrips": false in server.json
    and restart $($t.Exe).exe (no re-patching needed).

LOCAL 3D MODELS (GOOGLE POLY EMULATOR):
  - Drop .glb or .gltf (+ .bin + textures) files into data\models\ next to
    $($t.Exe).exe. They appear live inside Wave's Google Poly browser!
  - Works over local HTTP (127.0.0.1:4547) — no Admin rights or certs needed.

LOCAL DJ BOOTH MP3s:
  - Place .mp3 files into: %USERPROFILE%\Music\TheWaveVR\<CrateName>\
  - Tip: Untagged MP3s default to 120 BPM while the booth Tempo slider starts
    at 128 BPM. Slide Tempo to 120 BPM (or add TBPM tags) for crisp audio.
$vdxrNote
RESETTING USER DATA:
  - Run Reset-UserData.bat to wipe local profiles/rooms for a fresh user.
"@
    [System.IO.File]::WriteAllText((Join-Path $stageDir "README.txt"), ($readmeTxt -replace "`r?`n", "`r`n"), [System.Text.UTF8Encoding]::new($false))

    # Create clean zip
    $zipPath = Join-Path $packagesRoot $t.ZipName
    if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
    Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath -CompressionLevel Optimal
    $zipMb = [math]::Round((Get-Item $zipPath).Length / 1MB, 2)
    Write-Host "  -> Created $zipPath ($zipMb MB)" -ForegroundColor Green
}

# 3. Build clean WaveServer_Source.zip (full compilable source tree, excluding bin/obj/data/packages/releases/publish)
Write-Host "=== Packaging WaveServer_Source.zip ===" -ForegroundColor Cyan
$srcStage = Join-Path $stagingRoot "WaveServer_Source"
New-Item -ItemType Directory -Force -Path $srcStage | Out-Null

Copy-Item -Force (Join-Path $repoRoot "WaveServer.slnx") $srcStage
Copy-Item -Force (Join-Path $repoRoot "README.md") $srcStage

function Copy-CleanTree([string]$src, [string]$dst) {
    $excludeDirs = @("bin", "obj", ".git", ".vs", "packages", "releases", "publish", "data")
    New-Item -ItemType Directory -Force -Path $dst | Out-Null
    foreach ($item in Get-ChildItem -Path $src -Force) {
        if ($item.PSIsContainer) {
            if ($excludeDirs -contains $item.Name) { continue }
            Copy-CleanTree $item.FullName (Join-Path $dst $item.Name)
        } else {
            if ($item.Extension -in @(".bak", ".pdb", ".user", ".suo")) { continue }
            Copy-Item -Force $item.FullName (Join-Path $dst $item.Name)
        }
    }
}

Copy-CleanTree (Join-Path $repoRoot "src") (Join-Path $srcStage "src")
Copy-CleanTree (Join-Path $repoRoot "tests") (Join-Path $srcStage "tests")
Copy-CleanTree (Join-Path $repoRoot "tools\PatchWaveCameras") (Join-Path $srcStage "tools\PatchWaveCameras")
Copy-CleanTree (Join-Path $repoRoot "scripts") (Join-Path $srcStage "scripts")

$srcZipPath = Join-Path $packagesRoot "WaveServer_Source.zip"
if (Test-Path $srcZipPath) { Remove-Item -Force $srcZipPath }
Compress-Archive -Path (Join-Path $srcStage "*") -DestinationPath $srcZipPath -CompressionLevel Optimal
$srcZipKb = [math]::Round((Get-Item $srcZipPath).Length / 1KB, 1)
Write-Host "  -> Created $srcZipPath ($srcZipKb KB)" -ForegroundColor Green

# Cleanup staging directory
Remove-Item -Recurse -Force $stagingRoot

Write-Host ""
Write-Host "All release packages built successfully under: $packagesRoot" -ForegroundColor Green
Get-ChildItem $packagesRoot -Filter "*.zip" | Select-Object Name, @{N='SizeMB';E={[math]::Round($_.Length/1MB,2)}} | Format-Table -AutoSize
