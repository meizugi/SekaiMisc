# SekaiRender (Bundled 3DMV + Gacha + Story Standalone App)

**SekaiRender** bundles the **Project SEKAI 3DMV Renderer**, **3D Hatsune Miku Gacha Renderer**, and **1:1 Live2D Story Reader** into a single Windows desktop application (`SekaiRender.exe`) and Windows Setup Wizard (`SekaiRender-Setup.exe`).

> **No game assets or `.exe` binaries are included in this repo.** Grab prebuilt Windows releases from the [GitHub Releases](https://github.com/meizugi/SekaiMisc/releases) page, or follow the build guide below to compile the unified Unity player and package `SekaiRender.exe` + `SekaiRender-Setup.exe` locally.

## Features

- **Startup Mode Chooser + Top-Bar Switcher:** Prompts you on launch to pick **3DMV Renderer**, **Gacha Renderer**, or **Story Reader**, and lets you switch anytime from the top bar.
- **3DMV Renderer:**
  - Full JP 3DMV catalog (including Solo Virtual Live MVs and Another 3DMV Cut-In scenes) with automatic startup check against `sekai-master-db-diff` and a 1-click **New JP Songs · Refresh** top-bar pill.
  - Full cast swapping (all 26 characters), **Sync insert characters** lock/hide option, **Body → Accessory → Hairstyle** outfit modal matching in-game tab order, Matching Set quick-equip, color variants, paid costume & accessory transform support (`CharacterAccessoryTransformController` / `SekaiSpringBone`), handheld/band props, stage effects, and optional **Enable Depth of Field** setting.
  - Clean CRI HCA v3.0 song vocal decoding via `vgmstream-cli`.
  - On-demand anonymous JP CDN downloader with inactivity stall-watchdog retries (`backend/downloader.py`) and runtime Win64 texture/platform retargeting (`backend/bundle_retarget.py`).
- **3D Gacha Renderer:**
  - Custom **1-Pull** or **10-Pull** orb slot editor (`2★` Blue, `3★` Gold, `4★` Rainbow), **Roll Random** with Colorful Stage rates, and outcome override (`Auto`, `4★ Rainbow`, `3★→4★ Flip`, `3★ Gold`, `2★ Blue`).
  - Synced 3rd-Anniversary BGM (`BGM_GACHA_SCENE_3RD_ANV` 3-stage AISAC crossfade) + SE via `backend/gacha_audio.py`.
  - **Mute** checkbox + Live `M` hotkey, **Pause/Resume** during Live playback (`Space`) and MP4 export (`Pause` button / `render_pause.flag`).
- **1:1 Live2D Story Reader:**
  - Browse and play or export all **4,876+ JP story episodes** (Event Stories, Unit Stories, Card Side Stories, and Special Stories) with on-demand bundle download, Win64 texture retargeting, and `vgmstream-cli` voice/BGM/SE decoding.
  - Native Live2D Cubism 5.1.0 rendering with clipping masks, physics, blinking, breathing, voice RMS lip-sync, and exact official Project SEKAI UI prefabs (`TalkWindow`, `ScenarioTelop`, top-right `•••` menu, `FOT-RodinNTLG Pro` Japanese typography).
  - Supports Live interactive reading (Auto / Skip / Log / Hide UI / Mute) and headless MP4 export with frame-synced BGM, SE, and voice mixing.
- **1-Click In-App Auto-Updater & Standalone Packaging:**
  - Checks GitHub Releases on launch (and via **Settings → Check Updates**) and SHA-256-verifies either a fast `~41 MB` app patch zip (when `SekaiMvPlayer.exe` did not change) or a silent in-place NSIS installer upgrade (when the Unity player changed), preserving your `data/` and `output/` folders.

## Troubleshooting

- **App opens unstyled (Times New Roman, broken layout, stuck at `Initializing catalog... 0%`):**
  This happens when Windows does not have **Microsoft Edge WebView2 Runtime** installed, causing `pywebview` to fall back to legacy IE11 (`MSHTML`). Install the official [Microsoft Edge WebView2 Evergreen Runtime](https://go.microsoft.com/fwlink/p/?LinkId=2124703) (~1.7 MB bootstrapper) and restart SekaiRender — no reinstall required.

## Prerequisites (Building From Source)

1. **Unity Editor 2022.3 LTS** (verified on `2022.3.62f2`) — required **only once** to compile `dist/player/SekaiMvPlayer.exe`.
2. **.NET 10 SDK** + a local clone of **[ReSekai](https://github.com/MetaSekaiLab/ReSekai)** and your own **Project SEKAI APK**.
3. **Python 3.11+** (recommended via `uv`) + **PyInstaller** (`uv pip install -r requirements.txt pyinstaller`).
4. **FFmpeg** (`ffmpeg.exe` in `tools/ffmpeg/` or on `PATH`) and **`vgmstream-cli.exe`** (+ DLLs in `tools/vgmstream/`).
5. **NSIS 3.x** (`makensis.exe`, optional — needed only to compile `SekaiRender-Setup.exe`).
6. **Microsoft Edge WebView2 Runtime** (preinstalled on Windows 11 and most Windows 10 systems).

## Build Guide (From Source)

### 1. Python Environment

```powershell
uv venv
uv pip install -r requirements.txt pyinstaller
```

### 2. Initialize `data/unity_project` & Build the Unified Unity Player (One-Time)

1. Export the base Unity project from your APK using `ReSekai` into `data/unity_project/`.
2. Recover all required 3DMV/costume/rendering C# classes using `tools/Recover3DMV` (automatically loads `tools/recovery_extra_types.txt`).
3. Apply compatibility patches and copy `unity/Assets/` (`MvViewer*.cs`, `StoryViewer*.cs`, `GachaViewer.cs`, `SekaiShaderRegistry.cs`, `Editor/BuildMvScene.cs`) into `data/unity_project/Assets/`:

```powershell
.venv\Scripts\python.exe tools\patch_project.py --project .\data\unity_project --strict
```

4. Build the unified Win64 OpenGLCore standalone player (`dist/player/SekaiMvPlayer.exe`):

```powershell
& "C:\Program Files\Unity\Hub\Editor\2022.3.62f2\Editor\Unity.exe" `
  -batchmode -nographics -quit `
  -projectPath ".\data\unity_project" `
  -executeMethod BuildMvScene.BuildStandalonePlayer `
  -logFile ".\data\unity_build_player.log"
```

### 3. Run From Source or Package Releases

Run directly from Python (uses `dist/player/SekaiMvPlayer.exe` automatically when present):

```powershell
.venv\Scripts\python.exe app.py
```

Package portable folder `dist/SekaiRender/SekaiRender.exe`:

```powershell
.venv\Scripts\python.exe tools\build_standalone.py --minimal-data
```

Package full release (`SekaiRender-app-update-<ver>.zip`, `SekaiRender-Setup-<ver>.exe`, and `update_manifest.json` for GitHub Releases):

```powershell
.venv\Scripts\python.exe tools\build_release.py --version 1.1.2
```
