# Sekai 3DMV Studio (`3dmv-renderer`)

Windows desktop application for offline **Project SEKAI: Colorful Stage! 3DMV** playback and deterministic MP4 export, featuring full cast/position swapping, body costumes + color variations, hairstyles, head accessories, handheld/band props, stage override textures & effects, official song vocals, and an on-demand anonymous JP CDN downloader.

> **Assets are not included.** You must supply your own Project SEKAI APK (for initial ReSekai Unity project & script recovery) and download/cache bundles on demand.

## Features

- **Full JP 3DMV Catalog (278 3DMVs):** Fast msgpack-cached startup (~37 ms warm), search by title/composer/ID, local/featured filters.
- **Full Cast, Position & Costume Editor:**
  - Swap any of the 26 characters into any Main or Insert position (automatically maps `gameCharacterUnitId` 27–56 to Virtual Singers while preserving unit costumes).
  - Offline local character portraits and on-demand `128×128` costume/hair/accessory thumbnails extracted directly from game bundles.
  - Searchable Body (+ color variations), Hair/Face, and Head Accessory picker with `[Local]` vs CDN size badges.
- **Full Props & Stage Effects:**
  - Band instruments & handheld props (`MusicItemModel`: guitars, bass, drum kit, keyboard, microphones, umbrellas, etc.) with character height/heel adjustment, `ModelPrefabType` (`Default` / `Sit` / `Guitar`), opacity, UV scroll, and scale-override tracks.
  - Stage override textures (`stage_override_texture/{mvId}`), `ControlGroupBase` stage bindings, `CharacterAdjuster`, `MeshFlarePara`, `HeightFog`, `LensFlareManager`, `WaterSurface`, `WaterEyePresetTable`, and `CameraDecoration`.
- **Clean HCA v3.0 Song Audio:**
  - Singer-labeled vocal tracks (SEKAI ver., Virtual Singer ver., Another Vocal with singer names).
  - Decodes CRI `.acb` / `.awb` HCA v3.0 via `vgmstream-cli` (avoiding FFmpeg's HCA v3.0 static noise bug) with mute toggle.
- **On-Demand Anonymous JP CDN Downloader & Incremental Unity Sync:**
  - Computes exact transitive bundle dependency closure for the selected MV, cast, costumes, props, and vocal track.
  - Downloads only missing bundles via `sssekai` (auto-refreshes expired CloudFront cookies) and incrementally syncs new bundles into `data/unity_project/` via `SyncBundles` without recompiling scripts.
- **Live 3D Mode & Deterministic MP4 Export:**
  - **Watch Live 3D:** Opens Unity (`-force-glcore`) maximized in interactive 60 fps Play Mode with audio sync and scrub HUD (`Space`, `←`/`→`, `M`, `H`, `R`).
  - **Export MP4:** Frame-stepped H.264 + AAC export at configurable resolution (720p/1080p/1440p), frame rate (30/60 fps), CRF, SpringBones, and clip range.

## Prerequisites (Clean-State Setup)

1. **Unity Editor 2022.3 LTS** (tested with `2022.3.62f2`).
2. **.NET 10 SDK** (for building `ReSekai`, `Recover3DMV`, and `SyncBundles`).
3. **Python 3.11+** (recommended via [`uv`](https://github.com/astral-sh/uv)) and **FFmpeg** on `PATH`.
4. **`vgmstream-cli`** (Windows build from [vgmstream releases](https://github.com/vgmstream/vgmstream/releases)) extracted into `tools/vgmstream/vgmstream-cli.exe` (with its companion DLLs).
5. **Your own Project SEKAI JP APK** (`merged_7.1.1.apk` or matching version) and a local clone of **[ReSekai](https://github.com/ReSekai/ReSekai)**.

## Clean-State Build Steps

### 1. Python environment

```powershell
uv venv
uv pip install -r requirements.txt
```

### 2. Build `Recover3DMV` and `SyncBundles`

Pass the path to your local `ReSekai` checkout if it is not at `..\..\..\temp\resekai_build\ReSekai`:

```powershell
dotnet build tools/Recover3DMV/Recover3DMV.csproj -c Release -p:ReSekaiSrc="C:\path\to\ReSekai\src"
dotnet build tools/SyncBundles/SyncBundles.csproj -c Release -p:ReSekaiRoot="C:\path\to\ReSekai"
```

### 3. Initialize `data/unity_project` (one-time)

1. Export the base Unity project from your APK using `ReSekai` into `data/unity_project/`.
2. Recover the 3DMV runtime scripts (`Recover3DMV.dll`) and apply offline Editor patches (`python tools/patch_project.py`).
3. Copy `unity/Assets/MvViewer.cs` and `unity/Assets/Editor/BuildMvScene.cs` into `data/unity_project/Assets/`.

### 4. Configure tool paths & launch

Set environment variables if your Unity Editor, APK, or ReSekai paths differ from the defaults in [`backend/config.py`](backend/config.py):

```powershell
$env:SEKAI_UNITY_EXE = "C:\Program Files\Unity\Hub\Editor\2022.3.62f2\Editor\Unity.exe"
$env:SEKAI_APK_PATH  = "C:\path\to\merged_7.1.1.apk"
```

Then double-click [`run.bat`](run.bat) or run:

```powershell
.venv\Scripts\python.exe app.py
```

## Directory Layout

- `app.py` — Desktop app entrypoint (`pywebview` + local HTTP preview server).
- `backend/` — Modular Python backend (`config`, `abcache_index`, `costume_catalog`, `mv_catalog`, `master_db`, `presets`, `bridge`, `http_preview`, `downloader`, `audio_decoder`, `project_sync`, `runner`, `thumbnails`).
- `ui/` — Daylight/Night ProSeka-themed frontend (`index.html`, `css/`, `js/`).
- `unity/Assets/` — Unity runtime (`MvViewer.cs`) and editor launch hooks (`Editor/BuildMvScene.cs`).
- `tools/` — `Recover3DMV`, `SyncBundles`, `patch_project.py`, type recovery lists (`extra_*.txt`).
