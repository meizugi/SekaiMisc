# Gacha Renderer — Standalone (`gacha-renderer/main`)

Standalone Win64 OpenGLCore renderer for the **Project SEKAI 3D Gacha Pull** animation with synced BGM/SE audio, mute, pause/resume, and dynamic Win64 bundle retargeting — no Unity Editor needed at runtime once the standalone player is built.

> **No game assets or `.exe` binaries are included in this repo.**

## Features

- **Dynamic Win64 Bundle Retargeting:** Decodes Android ASTC/ETC textures to RGBA32 and retargets bundles on first run into `./cache_win64/`.
- **Synced 3rd-Anniversary Audio (`gacha_audio.py`):** Decodes CRI `.acb` stems (`BGM_GACHA_SCENE_3RD_ANV` 3-stage AISAC + `SE_GACHA_TAP_3RD_ANV`, `SE_GACHA_STAFF`, `SE_GACHA_BRANCH_{1,2}_3RD_ANV`) via `vgmstream-cli.exe` and muxes clean stereo AAC into MP4 exports and live playback.
- **Interactive Controls & Export Pause:**
  - Live mode hotkeys: `Enter` Trigger pull, `Space` Pause/Resume, `M` Mute/Unmute, `1`–`4` Switch rarity (`2★` / `3★` / `4★` / `3★→4★ Flip`), `H` Toggle HUD, `R` Replay.
  - Export pause: create the `--pause-file` (default `./render_pause.flag`) to pause frame capture cleanly and delete it to resume.

## Step-by-Step Build & Usage Guide

### 1. Build the Standalone Player Once (Requires Unity 2022.3 LTS)

1. Follow [`../dev/README.md`](../dev/README.md) Steps 0–6 to create and recover the ReSekai Unity project (`./resekai_gacha`).
2. Copy `unity/Assets/GachaViewer.cs`, `unity/Assets/SekaiShaderRegistry.cs`, and `unity/Assets/Editor/BuildGachaStandalonePlayer.cs` into `./resekai_gacha/Assets/`.
3. Build `SekaiGachaPlayer.exe` via Unity batchmode:

```powershell
& "C:\Program Files\Unity\Hub\Editor\2022.3.62f2\Editor\Unity.exe" `
  -batchmode -quit -force-glcore `
  -projectPath ".\resekai_gacha" `
  -executeMethod BuildGachaStandalonePlayer.BuildPlayer `
  -logFile ".\build_gacha_player.log"
```

### 2. Install Python Dependencies & Audio Tools

```powershell
uv venv
uv pip install -r requirements.txt
```

Download `vgmstream-cli.exe` (with companion DLLs) and `ffmpeg.exe`. Ensure your `./bundles` folder contains the gacha scene bundles (`live_pv/sp/gacha/*`, `live_pv/model/characterv2/face/common`, `shader/*`) plus the audio bundles (`gacha/sound/se/se_gacha` and `sound/menu/menu_bgm/gacha_3rd`).

### 3. Watch Live 3D or Export MP4

```powershell
# Interactive Live 3D window with sound, Space pause, M mute
.venv\Scripts\python.exe render_gacha_standalone.py `
  --player .\resekai_gacha\dist\player\SekaiGachaPlayer.exe `
  --bundles .\bundles `
  --vgmstream .\vgmstream-cli.exe `
  --mode 4star --pull 4,2,2,2,2,3,2,2,2,2 --live

# Offline 1080p60 MP4 export with synced audio
.venv\Scripts\python.exe render_gacha_standalone.py `
  --player .\resekai_gacha\dist\player\SekaiGachaPlayer.exe `
  --bundles .\bundles `
  --vgmstream .\vgmstream-cli.exe `
  --mode 3to4 --pull 4,2,2,3,2,2,2,3,2,2 `
  --width 1920 --height 1080 --fps 60 --out .\gacha_flip_1080p60.mp4
```

Pass `--mute` to omit audio, or `--dof` to enable Depth of Field.
