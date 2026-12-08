# SekaiRender (Bundled 3DMV + Gacha Standalone App)

**SekaiRender** bundles both the **Project SEKAI 3DMV Renderer** and the **3D Hatsune Miku Gacha Renderer** into a single Windows desktop application (`SekaiRender.exe`) and Windows Setup Wizard (`SekaiRender-Setup.exe`).

> **No game assets or `.exe` binaries are included in this repo.** Follow the build steps below to compile the unified Unity player once and package `SekaiRender.exe` + `SekaiRender-Setup.exe` locally.

## Features

- **Startup Mode Chooser + Top-Bar Switcher:** Prompts you on launch to pick **3DMV Renderer** or **Gacha Renderer**, and lets you switch anytime from the top bar.
- **3DMV Renderer:**
  - Full JP 3DMV catalog (`203` named MVs including `26` Solo Virtual Live MVs, plus Another 3DMV Cut-In scenes).
  - Full cast swapping (all 26 characters), body costumes + color variants, hairstyles, head accessories, handheld/band props, stage effects, and optional **Enable Depth of Field** setting (OFF by default).
  - Clean CRI HCA v3.0 song vocal decoding via `vgmstream-cli`.
  - On-demand anonymous JP CDN downloader with runtime Win64 texture/platform retargeting (`backend/bundle_retarget.py`).
- **3D Gacha Renderer:**
  - Custom **1-Pull** or **10-Pull** orb slot editor (`2★` Blue, `3★` Gold, `4★` Rainbow), **Roll Random** with Colorful Stage rates, and outcome override (`Auto`, `4★ Rainbow`, `3★→4★ Flip`, `3★ Gold`, `2★ Blue`).
  - Synced 3rd-Anniversary BGM (`BGM_GACHA_SCENE_3RD_ANV` 3-stage AISAC crossfade) + SE (`SE_GACHA_TAP_3RD_ANV`, `SE_GACHA_STAFF`, `SE_GACHA_BRANCH_{1,2}_3RD_ANV`) via `backend/gacha_audio.py`.
  - **Mute** checkbox + Live `M` hotkey, **Pause/Resume** during Live playback (`Space`) and MP4 export (`Pause` button / `render_pause.flag`).
- **Standalone Windows Packaging:** Single-file `SekaiRender-Setup.exe` installer (NSIS 3 MUI2 + LZMA) with per-user install, Desktop/Start Menu shortcuts, and embedded Proseka icon.

## Prerequisites

1. **Unity Editor 2022.3 LTS** (verified on `2022.3.62f2`) — required **only once** to compile `dist/player/SekaiMvPlayer.exe`.
2. **.NET 10 SDK** + a local clone of **[ReSekai](https://github.com/MetaSekaiLab/ReSekai)** and your own **Project SEKAI APK**.
3. **Python 3.11+** (recommended via `uv`) + **PyInstaller** (`uv pip install -r requirements.txt pyinstaller`).
4. **FFmpeg** (`ffmpeg.exe` in `tools/ffmpeg/` or on `PATH`) and **`vgmstream-cli.exe`** (+ DLLs in `tools/vgmstream/`).
5. **NSIS 3.x** (`makensis.exe`, optional — needed only to compile `SekaiRender-Setup.exe`).

## Build Guide (From Source)

### 1. Python Environment

```powershell
uv venv
uv pip install -r requirements.txt pyinstaller
```

### 2. Initialize `data/unity_project` & Build the Unified Unity Player (One-Time)

1. Export the base Unity project from your APK using `ReSekai` into `data/unity_project/`, recover scripts with `tools/Recover3DMV`, and apply `python tools/patch_project.py`.
2. Copy `unity/Assets/MvViewer.cs`, `unity/Assets/GachaViewer.cs`, `unity/Assets/SekaiShaderRegistry.cs`, and `unity/Assets/Editor/BuildMvScene.cs` into `data/unity_project/Assets/`.
3. Build the unified Win64 OpenGLCore standalone player (`dist/player/SekaiMvPlayer.exe`):

```powershell
& "C:\Program Files\Unity\Hub\Editor\2022.3.62f2\Editor\Unity.exe" `
  -batchmode -quit -force-glcore `
  -projectPath ".\data\unity_project" `
  -executeMethod BuildMvScene.BuildStandalonePlayer `
  -logFile ".\data\unity_build_player.log"
```

### 3. Run From Source (or Package Standalone EXE / Setup Installer)

Run directly from Python (uses `dist/player/SekaiMvPlayer.exe` automatically when present):

```powershell
.venv\Scripts\python.exe app.py
```

Package portable folder `dist/SekaiRender/SekaiRender.exe`:

```powershell
.venv\Scripts\python.exe tools\build_standalone.py --minimal-data
```

Package Windows Setup Wizard `dist/SekaiRender-Setup.exe`:

```powershell
.venv\Scripts\python.exe tools\build_installer.py --version 1.0.0
```
