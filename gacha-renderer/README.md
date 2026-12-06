# Project SEKAI 3D Gacha Renderer

Render the official 3D **Project SEKAI: Colorful Stage!** gacha pull animation locally on your PC (GPU or CPU software OpenGL) using **Unity 2022.3 LTS** and **FFmpeg** — either interactively in Unity Play Mode or headlessly to an `.mp4` video with any custom 1-pull or 10-pull orb combination.

> **No game assets or proprietary binaries are included in this repository.**
> You must supply your own Project SEKAI `.apk`/`.xapk` and download/decrypt your own asset bundles.

---

## Features

- **All 4 outcome animations:** `2star` (Blue), `3star` (Gold), `4star` (Rainbow), and `flip` (`3★ → 4★` fakeout).
- **Custom 1-pull or 10-pull layouts:** Set any rarity (`2`, `3`, or `4`) on each of the 10 crystal orb slots.
- **Interactive Play Mode viewer:** Keyboard controls to switch rarities, pause/resume, trigger the spin, or toggle 1/10-pull inside Unity.
- **Headless PC MP4 export:** Configurable resolution, FPS, and x264 CRF via `tools/render_gacha.py` on either a hardware GPU (`OpenGLCore 4.5`) or CPU software OpenGL (`Mesa llvmpipe`).

---

## Step-by-Step Guide (From a Clean State)

Everything below assumes an empty working folder (for example `mkdir sekai_gacha_work && cd sekai_gacha_work`) and runs in exact order.

### Step 0 — Install Prerequisites

Install these tools first and make sure they are on your `PATH`:

1. **Unity 2022.3 LTS** via Unity Hub (verified on `2022.3.62f2`).
2. **FFmpeg** (`ffmpeg` on `PATH`, or pass `--ffmpeg <path>` when rendering).
3. **Python 3.10+** (standard library only for `patch_project.py` and `render_gacha.py`).
4. **.NET 10 SDK** (`dotnet` on `PATH`, required by `ReSekai` and `RecoverGacha`).
5. **Git**.
6. Your own **Project SEKAI `.apk` or `.xapk`** placed in your working folder (e.g. `./com.sega.pjsekai.xapk`, verified on JP `7.1.1`).

---

### Step 1 — Clone Repos & Install `sssekai`

```bash
git clone https://github.com/MetaSekaiLab/ReSekai.git
git clone https://github.com/meizugi/SekaiMisc.git

# Install latest sssekai from MetaSekaiLab (or use `uv pip install ...` inside a venv)
pip install --upgrade git+https://github.com/MetaSekaiLab/sssekai.git
```

---

### Step 2 — Extract `appVersion` and `appHash` From Your APK/XAPK

```bash
sssekai apphash --apk-src ./com.sega.pjsekai.xapk
```

This prints `<app_version> <region> <app_hash>` (for example `7.1.1 jp <app_hash>`). Use those values in Step 3.

---

### Step 3 — Download All Required Gacha & Shader AssetBundles

Run `sssekai abcache` to download and automatically deobfuscate all gacha scene bundles, character face common data, and the shader bundles needed so materials do not render magenta:

```bash
# Linux / macOS / Git Bash
sssekai abcache \
  --app-region jp \
  --app-platform android \
  --app-version <APP_VERSION> \
  --app-appHash <APP_HASH> \
  --download-dir ./bundles \
  --download-ensure-deps \
  --download-no-overwrite \
  --download-filter "^(live_pv/sp/gacha/|live_pv/model/characterv2/face/common$|shader/(common|extend_live|live|particles|rp_common|sandbox|unlit)$)"
```

Windows PowerShell equivalent:

```powershell
sssekai abcache `
  --app-region jp `
  --app-platform android `
  --app-version <APP_VERSION> `
  --app-appHash <APP_HASH> `
  --download-dir .\bundles `
  --download-ensure-deps `
  --download-no-overwrite `
  --download-filter "^(live_pv/sp/gacha/|live_pv/model/characterv2/face/common$|shader/(common|extend_live|live|particles|rp_common|sandbox|unlit)$)"
```

> **Notes:**
> - Replace `--app-region jp` with `en` / `tw` / `kr` / `cn` (and add `--app-abVersion` for ROW regions) if your APK is not JP.
> - On JP/EN, if your server requires an AWS WAF token when registering a guest cache session, see `sssekai abcache --help` (`--waf-token` / `--app-asset-host` / `--app-asset-version` / `--app-asset-hash`).
> - **Offline alternative (from your own Android device):** Copy the matching bundles out of `Android/data/<package>/files/data/` into `./bundles_raw/`, then decrypt them into `./bundles/` with:
>   ```bash
>   sssekai abdecrypt ./bundles_raw ./bundles
>   ```
> - **Keep `./bundles` strictly clean:** `ReSekai` scans every file in `--resources` and aborts if any non-UnityFS file (such as `.json`, `.txt`, or `.DS_Store`) is inside that directory.

Exact bundle set downloaded for JP `7.1.1`:
- `live_pv/sp/gacha/main`, `effect`, `model/character`, `model/stage`, `signal`, `timeline`
- `live_pv/model/characterv2/face/common`
- `shader/common`, `shader/extend_live`, `shader/live`, `shader/particles`, `shader/rp_common`, `shader/sandbox`, `shader/unlit`

---

### Step 4 — Reconstruct the Unity Project With `ReSekai`

Export the Unity `2022.3` project with stub scripts first (fast; Step 5 recovers only the C# assemblies/types required for gacha rendering):

```bash
dotnet run --project ./ReSekai/src/ReSekai -c Release -- \
  ./com.sega.pjsekai.xapk ./resekai_gacha \
  --resources ./bundles \
  --scripts stubs
```

This creates `./resekai_gacha/` along with `./resekai_gacha/.resekai/libil2cpp.so` and `./resekai_gacha/.resekai/global-metadata.dat`, reconstructed GLSL shaders, materials, prefabs, and animation timelines.

---

### Step 5 — Recover Required C# Assemblies & Gacha Types

ReSekai's `--scripts stubs` leaves URP, Timeline, SpringBone, and gacha controller methods as `throw null;` stubs. Run `RecoverGacha` to decompile only the 11 engine/utility assemblies and ~240 targeted `Assembly-CSharp` types needed by the gacha scene:

```bash
dotnet run --project ./SekaiMisc/gacha-renderer/tools/RecoverGacha/RecoverGacha.csproj \
  -p:ReSekaiSrc=./ReSekai/src -- \
  --project ./resekai_gacha \
  --extra-types ./SekaiMisc/gacha-renderer/tools/extra_types.txt
```

> On Windows PowerShell, pass an absolute path for `-p:ReSekaiSrc` if relative resolution fails (e.g. `-p:ReSekaiSrc="$PWD\ReSekai\src"`).

---

### Step 6 — Patch the Unity Project & Install `GachaViewer`

Run `patch_project.py` to copy `GachaViewer.cs` and `BuildGachaViewerScene.cs` into `./resekai_gacha/Assets/` and apply the minimal compile/runtime fixes (`TimelinePlayable` per-track isolation, offline `CharacterModel` guards, `NativeImports` visibility, `SpringBone` asmdef reference, and `Sekai.Extensions` helpers):

```bash
python ./SekaiMisc/gacha-renderer/tools/patch_project.py --project ./resekai_gacha
```

> Pass `--dry-run` first if you want to preview changes without modifying files.

---

### Step 7 — Render the Gacha Animation

#### Option A — Headless MP4 Render (CLI)

Make sure Unity Editor does **not** have `./resekai_gacha` open, then run `render_gacha.py`:

```bash
# 1080p @ 60fps on GPU (slot 0 = 4*, slot 5 = 3*, others = 2*)
python ./SekaiMisc/gacha-renderer/tools/render_gacha.py \
  --project ./resekai_gacha \
  --pull "4,2,2,2,2,3,2,2,2,2" \
  --mode 4star \
  --width 1920 --height 1080 --fps 60 --crf 18 \
  --output ./gacha_1080p60.mp4
```

More examples:

```bash
# 3* -> 4* fakeout flip at 720p @ 30fps
python ./SekaiMisc/gacha-renderer/tools/render_gacha.py \
  --project ./resekai_gacha \
  --pull "4,3,2,2,2,2,2,2,2,2" \
  --mode flip \
  --width 1280 --height 720 --fps 30 --crf 22 \
  --output ./gacha_flip_720p30.mp4

# Single 4* pull
python ./SekaiMisc/gacha-renderer/tools/render_gacha.py \
  --project ./resekai_gacha \
  --pull "4" \
  --output ./gacha_single_4star.mp4
```

If Unity or FFmpeg is installed in a non-default location, pass `--unity <path/to/Unity>` and/or `--ffmpeg <path/to/ffmpeg>`.

#### GPU vs. CPU Rendering Notes

ReSekai reconstructs mobile **GLES3** shaders, so Unity **must** run with `-force-glcore` (OpenGL 4.5 Core). Unity's `-nographics` flag cannot render cameras to a `RenderTexture`, so rendering works in two ways:

- **Hardware GPU (`--backend gpu`, default):** Uses your system OpenGL 4.5 GPU driver. Typical render time on a modern desktop GPU is ~30–60 seconds for a 19.4 s video (including Unity headless startup).
- **CPU-only PC (`--backend cpu`):** Uses **Mesa3D `llvmpipe`** software OpenGL 4.5:
  - **Linux:** Install `libgl1-mesa-dri` and `xvfb`, then run with `--backend cpu`. The script automatically sets `LIBGL_ALWAYS_SOFTWARE=1` and wraps Unity with `xvfb-run` if `DISPLAY` is unset.
  - **Windows:** Download a Windows Mesa3D `llvmpipe` build (`opengl32.dll` x64) and pass `--mesa-dir <path/to/mesa_x64>` (or place `opengl32.dll` next to `Unity.exe`), then run with `--backend cpu`.
  - CPU software rendering is much slower than GPU; use `--width 1280 --height 720 --fps 30` for reasonable render times.

#### Option B — Interactive Unity Play Mode

1. Launch **Unity 2022.3 LTS** on `./resekai_gacha` with `-force-glcore` (required on Windows so GLES3 shaders render instead of falling back to magenta on D3D11).
2. In the menu bar, click **ReSekai → Build Gacha Viewer Scene** (`Assets/GachaViewer.unity`).
3. Press **Play**:
   - `1` / `2` / `3` / `4` — switch outcome (`2★ Blue`, `3★ Gold`, `4★ Rainbow`, `3★→4★ Flip`)
   - `Enter` or Left Click — trigger the orb spin
   - `Space` — pause / resume
   - `T` — toggle 1-pull / 10-pull
   - `R` — replay
   - `H` — hide / show on-screen HUD

---

## Known Limitations

- **Video only (no audio yet):** The output MP4 has no BGM/SE audio track unless you mux your own extracted gacha audio with FFmpeg.
- **OpenGLCore required:** On Windows, opening the project under D3D11 renders magenta materials because ReSekai outputs GLSL (`GLSLPROGRAM`) shaders. Always use `-force-glcore`.
- **SpringBone bangs:** `GachaViewer` defaults to `--spring-bones` off so Miku's front bangs stay cleanly aligned with the authored keyframe pose during the upside-down camera spin. Pass `--spring-bones` to enable UTJ `SpringBone` hair physics.
- **Tested build:** Verified end-to-end on **Project SEKAI JP `7.1.1`** with **Unity `2022.3.62f2`**. Other game versions may require adjusting asset paths in `BuildGachaViewerScene.cs` or extra type names in `tools/extra_types.txt`.
