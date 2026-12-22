$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $repoRoot "src\WaveServer\WaveServer.csproj"
$releasesRoot = Join-Path $repoRoot "releases"

$targets = @(
    @{ Profile = "2017Dec21"; Folder = "2017Dec21_v0.7.4";       Exe = "WaveServer_2017Dec21"; Port = 5055; GameDir = "H:\WaveVersionBackups\2017Dec21" },
    @{ Profile = "2018Jun4";  Folder = "2018Jun4_v0.10.0";       Exe = "WaveServer_2018Jun4";  Port = 5055; GameDir = "H:\WaveVersionBackups\2018Jun4-Redownload" },
    @{ Profile = "2018Aug30"; Folder = "2018Aug30_v0.12.0";      Exe = "WaveServer_2018Aug30"; Port = 5055; GameDir = "H:\WaveVersionBackups\2018Aug30" },
    @{ Profile = "2018Nov1";  Folder = "2018Nov1_v0.13.0";       Exe = "WaveServer_2018Nov1";  Port = 5055; GameDir = "H:\WaveVersionBackups\2018Nov1" },
    @{ Profile = "2019Dec13"; Folder = "2019Dec13_v0.23.2";      Exe = "WaveServer_2019Dec13"; Port = 6055; GameDir = "H:\WaveVersionBackups\2019Dec13" },
    @{ Profile = "2020CWave"; Folder = "2020_CWaveBackup_v0.25.0"; Exe = "WaveServer_2020CWave"; Port = 6001; GameDir = "H:\WaveVersionBackups\CWaveBackup\Wave" }
)

New-Item -ItemType Directory -Force -Path $releasesRoot | Out-Null

foreach ($t in $targets) {
    $outDir = Join-Path $releasesRoot $t.Folder
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null

    Write-Host "=== Publishing $($t.Exe).exe (Profile=$($t.Profile)) ===" -ForegroundColor Cyan
    dotnet publish $proj -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true `
        -p:DefaultVersionProfile=$($t.Profile) `
        -p:AssemblyName=$($t.Exe) `
        -o $outDir
    if ($LASTEXITCODE -ne 0) { throw "Publish failed for $($t.Profile)" }

    # Remove any stray pdb files if generated
    Get-ChildItem $outDir -Filter "*.pdb" -ErrorAction SilentlyContinue | Remove-Item -Force

    # Copy helper scripts into each standalone release folder
    Copy-Item -Force (Join-Path $repoRoot "scripts\Setup-LocalPoly.ps1") (Join-Path $outDir "Setup-LocalPoly.ps1")
    Copy-Item -Force (Join-Path $repoRoot "scripts\Sync-LocalSongPacks.ps1") (Join-Path $outDir "Sync-LocalSongPacks.ps1")

    # Create a pre-configured Configure-Client.ps1 pointing at this version's backup directory & port
    $cfgScript = Get-Content (Join-Path $repoRoot "scripts\Configure-WaveClient.ps1") -Raw
    $cfgScript = $cfgScript.Replace('H:\WaveVersionBackups\2018Jun4-Redownload', $t.GameDir)
    $cfgScript = $cfgScript.Replace('[int]$ServerPort = 5055,', "[int]`$ServerPort = $($t.Port),")
    [System.IO.File]::WriteAllText((Join-Path $outDir "Configure-Client.ps1"), $cfgScript, [System.Text.UTF8Encoding]::new($false))

    # Copy user-friendly .bat helpers (Reset-UserData.bat and Setup-WaveClient.bat)
    $resetBat = ((Get-Content (Join-Path $repoRoot "scripts\Reset-UserData.bat") -Raw) -replace "`r?`n", "`r`n")
    [System.IO.File]::WriteAllText((Join-Path $outDir "Reset-UserData.bat"), $resetBat, [System.Text.Encoding]::ASCII)
    $setupBat = ((Get-Content (Join-Path $repoRoot "scripts\Setup-WaveClient.bat") -Raw) -replace "`r?`n", "`r`n")
    $setupBat = $setupBat.Replace('__PROFILE__', $t.Folder).Replace('__PORT__', "$($t.Port)")
    [System.IO.File]::WriteAllText((Join-Path $outDir "Setup-WaveClient.bat"), $setupBat, [System.Text.Encoding]::ASCII)
}

# Also refresh legacy h:\GeminiWave\publish\WaveServer.exe (defaulting to 2018Jun4)
Write-Host "=== Refreshing publish\WaveServer.exe (2018Jun4) ===" -ForegroundColor Cyan
dotnet publish $proj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:DefaultVersionProfile=2018Jun4 `
    -p:AssemblyName=WaveServer `
    -o (Join-Path $repoRoot "publish")
if ($LASTEXITCODE -ne 0) { throw "Publish failed for legacy publish\WaveServer.exe" }

Write-Host ""
Write-Host "All 6 standalone version executables published under: $releasesRoot" -ForegroundColor Green
