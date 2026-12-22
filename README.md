# WaveServer — TheWaveVR / Wave Local Preservation Emulator (2017–2020)

Message from SirPumpernickle:

Greetings to the Wavers from an age that feels so long ago.  I'll keep my message brief and to the point.  This project was assisted with Gemini 4 Neon.  It did all the programming and research. My role was more that of project manager and quality assurance.  There was an absurd amount of putting on the headset for testing to get as many features working as possible for a single player experience of the game. One of the strangest points of working on this was Gemini randomly saying "This is a really fun preservation project." 

The versions I chose to get working weren't clearly defined. It was more generic time periods that I knew certain experiences and features that existed in those versions, and if people wish to try out the many, many manifests that exist throughout this game's life cycle, the code available here should assist in those endeavors.  Here are the manifest numbers of the versions tested (from SteamDB):

App 453000
Depot 453001

Manifest Numbers

June 4, 2018
5409450837891655062

August 30, 2018
3083257744087381264

November 1, 2018
2233104813022460416

December 13, 2019
4399403021982961866

Last Version Released (v0.25.0)
7902176575392630657

There may still be a few bugs.  One thing of note is that the WaveMaker booth on the later versions during the tutorial may cause a bit of a lock on the booth if certain of the tutorial templates are selected.  If this occurs, go to the Expanse or a show and come back, or reload the game and server, and the Wakemaker tutorial should be completed.  The WaveMaker presets do not match the image shown due to the preset information was acquired from the server.

I hope you all enjoy this and I'll let Gemini's Readme do the rest of the talking.

EDIT:
I did forget to mention that the audio for The Glitch Mob show does not work on these versions.  The .wavepkg files are encrypted with AES-256 encryption, and The Glitch Mob is the only show that gets the audio from a .wavepkg file, and the keys for .wavepkg files were provided by the original server.   It is possible for new .wavepkg files to be generated with custom made keys that can be inputted into these servers, so restoral is possible for the show, but that is something not within the goal of this repository as the music is copyrighted.

End Message from SirPumpernickle


Clean-room standalone .NET 10 local server emulator and client patcher for offline preservation of **TheWaveVR / Wave** (Steam AppID `453000`). Supports both the **Photon** era (2017–2018) and the **TWNet / TonTon (Lidgren + MessagePack)** era (2019–2020), plus a built-in **local Google Poly 3D model server** (`.gltf` and `.glb`) and **toggleable Solo Trips**.

> **Clean-room preservation notice:** No Steam DRM is modified or bypassed, and no copyrighted game binaries, assets, or decryption keys are redistributed. Users supply their own Steam-owned copy of Wave, and `WaveClientPatcher.exe` patches `Assembly-CSharp.dll` locally with automatic `.orig.bak` backups.

---

## Release Packages (`packages\`)

Run `.\scripts\Build-ReleasePackages.ps1` to generate clean, redistributable zip archives under `packages\`:

| Release Archive | Target Steam Build | Protocol | Ports (Master / Game) | Notes |
| --- | --- | --- | --- | --- |
| `WaveServer_2017Dec21_v0.7.4.zip` | `0.7.4.196beta` (Unity 5.6.1f1) | Photon | `5055` / `5056` | Classic 2017 venues (`DarkRockRoom`, `CubeRoom`, `HeavyGrinder`, `TiltBlocksVenue`, `TokiLand`, `AshKoosha`, `SLVR`). |
| `WaveServer_2018Jun4_v0.10.0.zip` | `0.10.0.282beta` (Unity 2017.3.0f3) | Photon | `5055` / `5056` | `GlitchMob`, `GratefulDead` (restored!), `RP1`, `RP1Robo`, `TokiLand`, `AshKoosha`, `SLVR`, `DevHub`. |
| `WaveServer_2018Aug30_v0.12.0.zip` | `0.12.0.331steam` (Unity 2017.3.0f3) | Photon | `5055` / `5056` | Adds `Imogen` & `SocialLobbyNext` plus Schwifty `GetUserRegion`/`GetBlocks`. |
| `WaveServer_2018Nov1_v0.13.0.zip` | `0.13.0.344steam` (Unity 2017.3.0f3) | Photon | `5055` / `5056` | Adds `WM_UI_Prototype_Master`, WaveMaker REST endpoints, and RP1 DJ booth spawn fix. |
| `WaveServer_2019Dec13_v0.23.2.zip` | `0.23.2.x.27steam` (Unity 2019.1.14f1) | TonTon (Lidgren) | `6055` / `6056` | Full WaveMaker + Poly + HDR skybox fix + optional `VDXR_OpenComposite\` for Virtual Desktop. |
| `WaveServer_2020CWave_v0.25.0.zip` | `0.25.0.x.46steam` (Unity 2019.1.14f1) | TonTon (Lidgren) | `6001` / `6002` | Final Steam VR era build + WaveMaker + Poly + HDR skybox fix + optional `VDXR_OpenComposite\`. |
| `WaveServer_Source.zip` | Full .NET 10 source code | — | — | Complete clean source for `WaveServer`, `WaveClientPatcher` (`PatchWaveCameras`), `WaveServer.Tests`, and build scripts. |

*(Only run one `WaveServer_*.exe` at a time, since Blockbuster uses port `4546` and Poly uses port `4547`.)*

---

## Quick Start (For End Users)

1. Download your matching Wave build from Steam (`app_453000` / `depot_453001`) and make sure **Steam is running**.
2. Unzip the matching `WaveServer_*.zip` package **directly into your Wave install folder** (or into its own separate folder).
3. Double-click **`Setup-WaveClient.bat`** once:
   - Automatically detects if it's inside your Wave folder (or lets you paste/drag-and-drop your Wave folder).
   - Backs up and updates `TheWaveVR_Data\NetworkManager.config` to connect to `127.0.0.1`.
   - Backs up and patches `TheWaveVR_Data\Managed\Assembly-CSharp.dll` via `WaveClientPatcher.exe` (local Poly HTTP, DJ tutorial fix, Solo Trips toggle, and version-specific show/camera fixes).
   - To undo everything and restore original Steam files at any time:
     ```powershell
     .\Configure-Client.ps1 -GameDir "<WaveFolder>" -Restore
     ```
4. Launch **`WaveServer_<Version>.exe`** (leave the console window open).
5. Launch **`TheWaveVR.exe`** from your Wave folder.

---

## Solo Trips (Single-Player Toggle)

Trips normally require a second player to highlight and pull trigger on your offered Trip item.

- **Single-player mode (default):** `"SoloTrips": true` in `server.json`.
  - Hold a Trip item in one hand and **hold its trigger** so it lights up.
  - Touch/highlight it with your **other hand** and pull your **other hand's trigger** to activate the Trip solo.
- **2-player LAN mode:** Change `"SoloTrips": false` in `server.json` and restart the server (no re-patching needed!).

---

## Local 3D Model Import (Google Poly Emulator)

`WaveClientPatcher.exe` redirects `PolyClient.BASE_URL` directly to `http://127.0.0.1:4547` — **no Administrator privileges, no `hosts` edits, and no TLS certificates required**.

Drop 3D models into `data\models\` next to `WaveServer_*.exe`:
- **Single `.glb` file** (e.g. `data\models\MyStage.glb` or subfolders full of `.glb` files) — unpacked and sanitized on the fly for Poly Toolkit's glTF2 loader!
- **Folder with `.gltf` + `.bin` + textures** (optional `thumbnail.png`/`thumbnail.jpg` and `metadata.json`).
- Models are re-scanned live every few seconds — drop in new files without restarting the server.

---

## Local DJ Booth MP3s

The server automatically grants the `"LocalSongLoading"` user tag. Drop `.mp3` files into subfolders under:
```
%USERPROFILE%\Music\TheWaveVR\<CrateName>\*.mp3
```
Or run `.\Sync-LocalSongPacks.ps1` to copy unencrypted MP3s from a build's `SongPacks\` directory.

> **Audio tip:** Wave defaults untagged local MP3s to **120 BPM**, while the DJ booth's master Tempo slider starts at **128 BPM** (stretching tracks through FMOD's FFT pitch shifter). Set the DJ booth Tempo slider to **120 BPM** (or tag your MP3s with their real BPM in the `TBPM` ID3 tag) for crisp, unstretched audio.

---

## Optional VDXR / Virtual Desktop Mode (2019Dec13 & 2020CWave)

The Unity 2019 release packages (`2019Dec13` and `2020CWave`) include a `VDXR_OpenComposite\` subfolder with OpenComposite OpenXR (`openvr_api.dll` + `opencomposite.ini`) so Quest / Virtual Desktop users can bypass SteamVR and launch directly through VDXR:
- Run `VDXR_OpenComposite\Install-VDXR.bat` (or `Install-VDXR.ps1 -Restore` to revert to SteamVR).
- Steam still needs to be running in the background for Steamworks login, and Virtual Desktop Streamer should be set to **VDXR**.

---

## Resetting User Data for Another Person

Run `Reset-UserData.bat` in the server folder to clear saved profiles, rooms, and WaveMaker projects while preserving `data\keys.json`, `data\shows.json`, and `data\models\`.

---

## Building from Source & Running Tests (.NET 10 SDK)

```powershell
# Build entire solution (WaveServer, WaveServer.Tests, WaveClientPatcher)
dotnet build WaveServer.slnx -c Release

# Run all 10 automated integration tests (Photon, Schwifty, Blockbuster, Poly, TonTon)
dotnet run --project tests\WaveServer.Tests\WaveServer.Tests.csproj -c Release

# Rebuild all 6 standalone server executables into releases\
.\scripts\Publish-AllVersions.ps1

# Build all 6 per-version release zips + WaveServer_Source.zip into packages\
.\scripts\Build-ReleasePackages.ps1
```
