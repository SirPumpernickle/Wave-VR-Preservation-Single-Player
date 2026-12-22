@echo off
setlocal enabledelayedexpansion

set "PROFILE=__PROFILE__"
set "PORT=__PORT__"
set "SCRIPT_DIR=%~dp0"
set "CUR_DIR=%SCRIPT_DIR:~0,-1%"

echo ============================================================
echo   WaveServer - Configure ^& Patch Wave Client (%PROFILE%)
echo ============================================================
echo.
echo This will:
echo   1. Configure TheWaveVR_Data\NetworkManager.config for 127.0.0.1:%PORT%
echo   2. Apply clean-room client patches to Assembly-CSharp.dll
echo      (local Google Poly HTTP, DJ tutorial fix, Solo Trips toggle,
echo       and version-specific show/camera fixes)
echo.
echo One-time *.orig.bak backups are saved automatically so you can
echo restore original Steam files at any time (Configure-Client.ps1 -Restore).
echo.
echo NOTE: Your local AppData\LocalLow Wave cache will NOT be touched.
echo.

rem Auto-detect if unzipped directly into the Wave game directory!
set "AUTO_DIR="
if exist "%CUR_DIR%\TheWaveVR_Data\NetworkManager.config" (
    set "AUTO_DIR=%CUR_DIR%"
) else if exist "%CUR_DIR%\Wave\TheWaveVR_Data\NetworkManager.config" (
    set "AUTO_DIR=%CUR_DIR%\Wave"
)

if defined AUTO_DIR (
    echo Detected Wave installation right here:
    echo   !AUTO_DIR!
    echo.
    set /p "USE_AUTO=Configure and patch this folder? [Y/n]: "
    if not defined USE_AUTO set "USE_AUTO=Y"
    if /i "!USE_AUTO!"=="Y" (
        set "GAME_DIR=!AUTO_DIR!"
        goto DO_CONFIG
    )
    echo.
)

:ASK_DIR
set "GAME_DIR="
echo Paste or drag-and-drop your Wave game folder below, then press Enter.
echo (Example: C:\Program Files (x86)\Steam\steamapps\common\TheWaveVR)
echo.
set /p "GAME_DIR=Wave folder path (or Q to quit): "

if not defined GAME_DIR goto ASK_DIR
if /i "!GAME_DIR!"=="Q" exit /b 0

rem Strip surrounding double quotes and trailing backslash
set "GAME_DIR=!GAME_DIR:"=!"
if "!GAME_DIR:~-1!"=="\" set "GAME_DIR=!GAME_DIR:~0,-1!"

rem If user dropped a parent folder containing a Wave\ subfolder (e.g. CWaveBackup), step into it
if not exist "!GAME_DIR!\TheWaveVR_Data\NetworkManager.config" (
    if exist "!GAME_DIR!\Wave\TheWaveVR_Data\NetworkManager.config" (
        set "GAME_DIR=!GAME_DIR!\Wave"
    )
)

if not exist "!GAME_DIR!\TheWaveVR_Data\NetworkManager.config" (
    echo.
    echo [ERROR] Could not find "TheWaveVR_Data\NetworkManager.config" inside:
    echo   !GAME_DIR!
    echo Please check the path and try again.
    echo.
    goto ASK_DIR
)

:DO_CONFIG
echo.
echo Configuring: !GAME_DIR!
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%Configure-Client.ps1" -GameDir "!GAME_DIR!" -ServerPort %PORT%
if errorlevel 1 (
    echo.
    echo [ERROR] Configuration failed. See message above.
    echo.
    pause
    exit /b 1
)

echo.
echo ============================================================
echo   Setup complete!
echo ============================================================
echo   1. Start the WaveServer_*.exe in this folder.
echo   2. Launch TheWaveVR.exe from: !GAME_DIR!
echo.
echo   Tips:
echo   - Toggle single-player vs 2-player Trips in server.json ("SoloTrips": true/false).
echo   - Drop .glb / .gltf 3D models into data\models\ to import via Google Poly.
echo   - Drop local .mp3 files into %%USERPROFILE%%\Music\TheWaveVR\^<CrateName^>\
echo     (untagged MP3s default to 120 BPM; set DJ Tempo to 120 for clean playback).
echo ============================================================
echo.
pause
exit /b 0
