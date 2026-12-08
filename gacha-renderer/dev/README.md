# Gacha Renderer — Unity Editor Dev (`gacha-renderer/dev`)

Developer / Unity Editor workflow for rendering the 3D **Project SEKAI: Colorful Stage!** gacha pull animation inside **Unity 2022.3 LTS** with synced audio, mute, and pause support.

> For the standalone no-Unity-Editor runtime, see [`../main/`](../main/) or the bundled desktop app [`../../SekaiRender/`](../../SekaiRender/).
> **No game assets or `.exe` binaries are included in this repo.**

## Features

- **All 4 outcomes:** `2star` (Blue), `3star` (Gold), `4star` (Rainbow), and `3to4` / `flip` (`3★ → 4★` fakeout).
- **Custom 1-pull or 10-pull orb slots** via `tools/render_gacha.py --pull ...`.
- **Synced BGM & SE Audio (`tools/gacha_audio.py`):** Decodes `gacha/sound/se/se_gacha` and `sound/menu/menu_bgm/gacha_3rd` via `vgmstream-cli.exe` into `gacha_normal.wav` and `gacha_rainbow.wav`.
- **Interactive Play Mode Controls:** `Enter` trigger pull, `Space` pause/resume, `M` mute/unmute, `1`–`4` switch rarity, `H` toggle HUD, `R` replay.
- **Headless Export Pause:** Set `SEKAI_PAUSE_FILE` to pause/resume an active headless render cleanly.

## Step-by-Step Guide (From Clean State)

1. Install **Unity 2022.3 LTS** (`2022.3.62f2`), **.NET 10 SDK**, **Python 3.11+**, **FFmpeg**, **`vgmstream-cli.exe`**, and `sssekai`.
2. Download the gacha bundles + shaders + audio bundles with `sssekai abcache`:

```powershell
sssekai abcache `
  --app-region jp --app-platform android --app-version <APP_VERSION> --app-appHash <APP_HASH> `
  --download-dir .\bundles --download-ensure-deps --download-no-overwrite `
  --download-filter "^(live_pv/sp/gacha/|live_pv/model/characterv2/face/common$|shader/(common|extend_live|live|particles|rp_common|sandbox|unlit)$|gacha/sound/se/se_gacha$|sound/menu/menu_bgm/gacha_3rd$)"
```

3. Reconstruct `./resekai_gacha` with `ReSekai --resources .\bundles --scripts stubs`, run `tools/RecoverGacha`, apply `python tools/patch_project.py .\resekai_gacha`, and copy `unity/Assets/*` into `.\resekai_gacha\Assets\`.
4. Generate the synced audio WAVs once:

```powershell
python tools/gacha_audio.py --bundles .\bundles --vgmstream .\vgmstream-cli.exe --out-dir .\audio --variant both
```

5. Build the scene (`Sekai Gacha -> Build Gacha Viewer Scene`) and either hit **Play** in Unity Editor (using `Space` to pause, `M` to mute, `Enter` to trigger) or render headlessly to MP4 with audio:

```powershell
python tools/render_gacha.py `
  --project .\resekai_gacha `
  --mode 4star --pull 4,2,2,2,2,3,2,2,2,2 `
  --audio-wav .\audio\gacha_rainbow.wav `
  --width 1920 --height 1080 --fps 60 --out .\gacha_4star.mp4
```

Pass `--mute` to disable audio.
