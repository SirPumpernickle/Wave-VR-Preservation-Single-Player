@echo off
setlocal enabledelayedexpansion

set "SCRIPT_DIR=%~dp0"
set "CUR_DIR=%SCRIPT_DIR:~0,-1%"
for %%I in ("%CUR_DIR%\..") do set "PARENT_DIR=%%~fI"

echo ============================================================
echo   WaveServer - Optional VDXR (OpenComposite OpenXR) Setup
echo ============================================================
echo.
echo Replaces TheWaveVR_Data\Plugins\openvr_api.dll with OpenComposite
echo so Wave launches directly via Virtual Desktop VDXR without SteamVR.
echo (Steam must still be running in the background for Steam login.)
echo.
echo [1] Install VDXR (OpenComposite)
echo [2] Restore original SteamVR openvr_api.dll
echo [Q] Quit
echo.
set /p "MODE=Choose [1/2/Q]: "
if /i "!MODE!"=="Q" exit /b 0
set "RESTORE_ARG="
if "!MODE!"=="2" set "RESTORE_ARG=-Restore"
if not "!MODE!"=="1" if not "!MODE!"=="2" exit /b 0

set "AUTO_DIR="
if exist "%PARENT_DIR%\TheWaveVR_Data\Plugins" (
    set "AUTO_DIR=%PARENT_DIR%"
) else if exist "%PARENT_DIR%\Wave\TheWaveVR_Data\Plugins" (
    set "AUTO_DIR=%PARENT_DIR%\Wave"
)

if defined AUTO_DIR (
    echo.
    echo Detected Wave installation at:
    echo   !AUTO_DIR!
    set /p "USE_AUTO=Use this folder? [Y/n]: "
    if not defined USE_AUTO set "USE_AUTO=Y"
    if /i "!USE_AUTO!"=="Y" (
        set "GAME_DIR=!AUTO_DIR!"
        goto DO_VDXR
    )
)

:ASK_DIR
set "GAME_DIR="
echo.
echo Paste or drag-and-drop your Wave game folder below, then press Enter.
set /p "GAME_DIR=Wave folder path (or Q to quit): "
if not defined GAME_DIR goto ASK_DIR
if /i "!GAME_DIR!"=="Q" exit /b 0
set "GAME_DIR=!GAME_DIR:"=!"
if "!GAME_DIR:~-1!"=="\" set "GAME_DIR=!GAME_DIR:~0,-1!"

:DO_VDXR
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%Install-VDXR.ps1" -GameDir "!GAME_DIR!" %RESTORE_ARG%
if errorlevel 1 (
    echo.
    echo [ERROR] VDXR operation failed. See message above.
    pause
    exit /b 1
)
echo.
pause
exit /b 0
