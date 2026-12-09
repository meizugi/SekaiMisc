# SekaiRender (`v1.4.0`)

Standalone Windows desktop application (`SekaiRender.exe`) for offline **Project SEKAI: Colorful Stage! (JP)** rendering, story reading, 3D wardrobe inspection, and free-roam Virtual Live / Connect Live playback — running natively on Unity 2022.3 LTS (`OpenGLCore 4.5`) with zero Unity Editor required for end users.

> **Game assets are not distributed in this repository.** Bundles, master databases, and audio are downloaded on demand from the anonymous JP CDN (or pre-downloaded via the built-in **Download All Assets** offline archive manager). Rebuilding the Unity player from scratch requires your own Project SEKAI JP APK and a local [ReSekai](https://github.com/ReSekai/ReSekai) checkout.

---

## Included Studios (5-in-1)

1. **3DMV Renderer (`3DMV`)**
   - Full JP 3DMV catalog (`278+` 3DMVs + Solo Virtual Live versions + Cut-In scenes) with official song jackets, search, local/featured/Solo VL filters, and fast msgpack-cached startup.
   - Full cast & position editor for all 26 characters (Main & Insert slots with optional linked-insert syncing), searchable Body (+ color variations), Accessory, and Hairstyle pickers, `MATCHING SET` quick-equip bar, and cast presets.
   - Full props & stage effects (`MusicItemModel` instruments/handheld props, stage override textures, `CharacterAdjuster`, `HeightFog`, `WaterSurface`, `WaterEyePresetTable`, `CameraDecoration`, Depth of Field toggle, SpringBones).
   - Official song vocal selector (SEKAI / Virtual Singer / Another Vocal) decoded cleanly from CRI HCA v3.0 via `vgmstream-cli`.
   - **Watch Live 3D** (interactive 60 fps playback with seek/pause/mute/HUD) and deterministic **Export MP4** (720p/1080p/1440p, 30/60 fps, configurable CRF, audio-onset silent-intro trim, clip range).

2. **3D Gacha Renderer (`Gacha`)**
   - Official 3rd Anniversary 3D gacha stage, crystal orb pull animations (1-Pull & 10-Pull), customizable rarity per orb (2★ Blue / 3★ Gold / 4★ Rainbow / 3★→4★ Flip fakeout), exact wait-loop audio sync, SpringBones, and live playback or MP4 export.

3. **Live2D Story Reader (`Story`)**
   - 3-category visual hub: **Main & Event Stories**, **Card Side Stories**, and **Area Conversations** (including collab areas such as Sanrio, Tamagotchi, Astro Fes, and Window SEKAI).
   - Native Cubism 5.1.0 Live2D models, lip-synced JP voices, BGM/SE, official dialogue box/nameplate/log/3-dots UI, live interactive reader, and deterministic MP4 export.

4. **3D Costume Viewer (`Costume`)**
   - Interactive docked or pop-out 3D wardrobe viewport for all 26 characters with left-drag orbit, right-drag pan, scroll zoom, framing presets (`Full` / `Upper` / `Face` / `Back`), lighting/background swatches, turntable spin, SpringBones toggle, seamless mid-animation outfit swapping, `MATCHING SET` quick-equip bar, and transparent/opaque PNG snapshot capture.

5. **Virtual Live & Connect Live Viewer (`Virtual Live`)**
   - Browse all **533** JP Virtual Lives & Connect Lives (Event After Lives, Birthday & Anniversary Lives, Paid Solo Virtual Lives, 5th Anniv Special Messages, and Paid Connect Lives).
   - Per-chapter setlist inspector (`MC`, `MCTimeline`, Classic & V2 `Music`, Connect Live song timelines, and full archived Connect Live concerts).
   - Free-roam 3D concert stage (`Drag` look, `WASD / Q / E` fly, `Shift` fast, `1–5` venue presets, `C` Stage/Director Camera toggle, `Space` pause/resume, forward/backward timeline scrubber, chapter drawer, authentic JP subtitles, and synced voice/BGM/song audio).

### Built-In Offline & Maintenance Tools
- **Download All Assets (`Offline Archive Manager`):** Accessible from the Mode Picker, top bar, or Settings. Shows exact file count and size for each of the 5 studios plus a deduplicated **Everything (100% Offline)** option (`~61 GB` raw bundles across all 5 studios), with cancel/resume support.
- **1-Click CDN Index Refresh & Auto-Updater:** Checks JP CDN for newly released songs/costumes and checks GitHub Releases for delta app patches or full installers while keeping user settings, cache, presets, and rendered MP4s intact.
- **Startup Preflight Check:** Verifies OpenGL 4.5+ GPU driver support, WebView2 runtime, and executable directory permissions on launch.

---

## Requirements

### For End Users (Portable / Installer Release)
- **OS:** Windows 10 / 11 (64-bit)
- **GPU:** DirectX 11 / OpenGL 4.5+ capable GPU with up-to-date graphics drivers
- **Runtime:** Microsoft Edge WebView2 (pre-installed on Windows 11)
- **Disk Space:** ~250 MB for the app + on-demand cache (or ~61 GB + retarget cache if downloading all 5 studios for full offline use)

### For Developers Building from Source
1. **Unity Editor 2022.3 LTS** (verified with `2022.3.62f2`, StandaloneWindows64 / Mono2x).
2. **.NET 10 SDK** (for `Recover3DMV` and `SyncBundles`).
3. **Python 3.11+** managed via [`uv`](https://github.com/astral-sh/uv), **FFmpeg**, and **`vgmstream-cli`** (`tools/vgmstream/vgmstream-cli.exe`).
4. **Your own Project SEKAI JP APK** (`v7.1.1`) and a local clone of **[ReSekai](https://github.com/ReSekai/ReSekai)**.

---

## Developer Build & Run

### 1. Python Environment
```powershell
uv venv
uv pip install -r requirements.txt
```

### 2. Patch & Build Standalone Unity Player (`dist/player/SekaiMvPlayer.exe`)
```powershell
.venv\Scripts\python.exe tools/patch_project.py --project data/unity_project --strict
& "E:\2022.3.62f2\Editor\Unity.exe" -batchmode -nographics -quit `
  -projectPath "E:\Sekai-Modding\sekai_3dmv\data\unity_project" `
  -executeMethod BuildMvScene.BuildStandalonePlayer
```

### 3. Run Desktop App (Dev Mode)
```powershell
.venv\Scripts\python.exe app.py
# Or preview UI in a browser without pywebview:
.venv\Scripts\python.exe app.py --preview-port 8765
```

### 4. Package Standalone Portable App (`dist/SekaiRender/SekaiRender.exe`)
```powershell
.venv\Scripts\python.exe tools/build_standalone.py --minimal-data
```

---

## Directory Layout

- `app.py` — Desktop app entrypoint (`pywebview` + startup preflight + local HTTP preview server).
- `backend/` — Modular Python backend (`config`, `abcache_index`, `bulk_downloader`, `bundle_retarget`, `costume_catalog`, `costume_viewer`, `mv_catalog`, `story_catalog`, `story_launcher`, `vl_catalog`, `vl_launcher`, `master_db`, `downloader`, `audio_decoder`, `gacha_audio`, `presets`, `preflight`, `thumbnails`, `runner`, `updater`, `bridge`, `http_preview`).
- `ui/` — Daylight / Stage Night ProSeka-themed frontend (`index.html`, `css/`, `js/`).
- `unity/Assets/` — Unity C# viewers (`MvViewer*.cs`, `GachaViewer.cs`, `StoryViewer*.cs`, `CostumeViewer.cs`, `VirtualLiveViewer*.cs`, `SekaiShaderRegistry.cs`) and player build hooks (`Editor/BuildMvScene.cs`).
- `tools/` — `Recover3DMV`, `SyncBundles`, `patch_project.py`, `build_standalone.py`, `build_installer.py`, and script recovery lists (`extra_*.txt`).
