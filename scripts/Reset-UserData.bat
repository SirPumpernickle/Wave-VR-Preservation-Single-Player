@echo off
setlocal enabledelayedexpansion

set "DATA_DIR=%~dp0data"

echo ============================================================
echo   WaveServer - Reset User Data (Prepare for New User)
echo ============================================================
echo.
echo Server folder: %~dp0
echo.
echo This will DELETE saved user/profile state in ".\data":
echo   - data\users.json      (Steam user profiles, XP, avatar, money)
echo   - data\rooms.json      (Home Cave room state)
echo   - data\projects.json   (WaveMaker project metadata)
echo   - data\documents\*     (Saved Home Cave / builder documents)
echo   - data\scenes\*        (Saved WaveMaker scenes)
echo.
echo This will KEEP:
echo   - data\keys.json       (Encryption keys, e.g. GlitchMobAudio)
echo   - data\shows.json      (Show schedule)
echo   - data\models\*        (Local 3D Poly models)
echo.
echo NOTE: Your local AppData\LocalLow Wave cache is NOT touched.
echo.

if not exist "%DATA_DIR%" (
    echo No ".\data" folder exists yet - already clean!
    echo.
    pause
    exit /b 0
)

set /p "CONFIRM=Reset saved user data now? [Y/N]: "
if /i not "%CONFIRM%"=="Y" (
    echo Cancelled. Nothing was deleted.
    echo.
    pause
    exit /b 0
)

echo.
if exist "%DATA_DIR%\users.json" (
    del /f /q "%DATA_DIR%\users.json"
    echo Removed data\users.json
)
if exist "%DATA_DIR%\rooms.json" (
    del /f /q "%DATA_DIR%\rooms.json"
    echo Removed data\rooms.json
)
if exist "%DATA_DIR%\projects.json" (
    del /f /q "%DATA_DIR%\projects.json"
    echo Removed data\projects.json
)
if exist "%DATA_DIR%\documents" (
    rmdir /s /q "%DATA_DIR%\documents"
    mkdir "%DATA_DIR%\documents"
    echo Cleared data\documents\
)
if exist "%DATA_DIR%\scenes" (
    rmdir /s /q "%DATA_DIR%\scenes"
    mkdir "%DATA_DIR%\scenes"
    echo Cleared data\scenes\
)

echo.
echo Done! User data has been cleared. The next Steam user who launches
echo Wave will automatically receive a fresh default profile.
echo.
pause
exit /b 0
