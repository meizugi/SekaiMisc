# SekaiRender (`v1.6.4`)

Standalone Windows desktop application (`SekaiRender.exe`) for **Project SEKAI: Colorful Stage! (JP)** 3D rendering, story playback, costume/chibi inspection, and free-roam Virtual Lives on Unity 2022.3 LTS (`OpenGLCore`).

> Game assets are not included in this repository. Bundles, master databases, and audio are downloaded on demand from the JP CDN or pre-cached via the built-in **Download All Assets** manager. Rebuilding the Unity player requires your own JP APK and a local [ReSekai](https://github.com/ReSekai/ReSekai) checkout.

## Features (6 Studios)

- **3DMV Renderer:** Full JP 3DMV catalog, cast/costume/hair/accessory/color/cut-in customization, vocal selector, URP SMAA High + exact SekaiDoF + water caustics, live 3D playback, and GPU NV12 hardware-accelerated MP4 export (`NVENC` / `AMF` / `QSV` / `x264`).
- **3D Gacha Renderer:** 3rd Anniversary gacha stage, 1/10-pull orb rarities, URP SMAA High, SekaiDoF bokeh, lens flares, synced audio, live playback, and GPU NV12 MP4 export.
- **Live2D Story Reader:** Main, Event, Card Side Stories, and Area Conversations with per-actor offscreen Live2D rendering (zero X-ray fade bleed + official Live2D shaders), official telop wipe-in/fade-out animations, Gaussian background blur, wipes/effects, native BGM loops, JP voice/BGM/SE, official dialogue UI, live playback, and MP4 export.
- **3D Costume Viewer:** Interactive orbit/pan/zoom wardrobe viewer for all 26 characters, URP SMAA High + official dressroom lighting/turntable backdrop, character self-shadows, `MATCHING SET` quick-equip, live outfit swapping, and clean transparent PNG snapshot export.
- **MySEKAI Chibi Viewer:** All 31 SD chibi models with pastel cel-toon shading and optional room backdrop, idle/walk/run/solo/emote motions, interactive furniture with Ground / Low Table / Table placement, customizable 2P/4P multi-character interactions with synced facials/lip-sync/blinks/emoticons/SE, and real-time chibi hair/cloth physics.
- **Virtual Live Viewer:** Free-roam 3D playback across all 509 JP Virtual Lives (MC & Music stages, URP SMAA High, animated water caustics, toggleable crowd penlights, subtitles toggle, stage/director cameras, chapter scrubber).
- **Offline Archive & Auto-Updater:** Download any single studio or **Everything (100% Offline)**, refresh CDN indexes in one click, and install GitHub Releases updates in-app.

## Requirements (Build from Source)

- Windows 10/11 (x64), OpenGL 4.5+ GPU, Edge WebView2
- **Unity Editor 2022.3 LTS** (`2022.3.62f2`, StandaloneWindows64 / Mono2x)
- **Python 3.11+** with [`uv`](https://github.com/astral-sh/uv)
- **NSIS** (`makensis`, only needed for full Setup `.exe` packaging)
- Bundled/PATH **`ffmpeg`** and **`vgmstream-cli`** (`tools/vgmstream/vgmstream-cli.exe`)
- Local Project SEKAI JP APK + [ReSekai](https://github.com/ReSekai/ReSekai) project under `data/unity_project`

## Rebuild from Repo

### 1. Set up Python environment
```powershell
uv venv
uv pip install -r requirements.txt
```

### 2. Patch Unity project & build `SekaiMvPlayer.exe`
```powershell
.venv\Scripts\python.exe tools/patch_project.py --project data/unity_project --strict
& "E:\2022.3.62f2\Editor\Unity.exe" -batchmode -quit `
  -projectPath "data/unity_project" `
  -executeMethod BuildMvScene.BuildStandalonePlayer
```

### 3. Run in dev mode
```powershell
.venv\Scripts\python.exe app.py
# Or serve the UI in a browser without pywebview:
.venv\Scripts\python.exe app.py --preview-port 8765
```

### 4. Package release artifacts
```powershell
# Portable folder (dist/SekaiRender/SekaiRender.exe)
.venv\Scripts\python.exe tools/build_standalone.py --minimal-data

# Full GitHub release (app-update zip + NSIS Setup exe + update_manifest.json)
.venv\Scripts\python.exe tools/build_release.py

# Fast Python/UI-only patch release (when SekaiMvPlayer.exe is unchanged)
.venv\Scripts\python.exe tools/build_release.py --patch-only
```

## Layout

- `app.py` — Desktop entrypoint (`pywebview`, preflight checks, local preview server)
- `backend/` — Asset index, CDN downloader, bundle retargeter, audio decoder, studio catalogs/launchers, updater, JS bridge
- `ui/` — Frontend (`index.html`, `css/`, `js/`)
- `unity/Assets/` — Unity C# studio viewers and `Editor/BuildMvScene.cs`
- `tools/` — Project patcher, standalone/installer/release builders, and repo sync script
