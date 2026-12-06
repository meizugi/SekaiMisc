# Project SEKAI 3D Gacha Renderer

Render the official 3D **Project SEKAI: Colorful Stage!** gacha pull animation locally on your PC (GPU or CPU software OpenGL) using **Unity 2022.3 LTS** and **FFmpeg** — either interactively in Unity Play Mode or headlessly to an `.mp4` video with any custom 1-pull or 10-pull orb combination.

> **No game assets or proprietary binaries are included in this repository.**
> You must supply your own Project SEKAI APK/XAPK and decrypted asset bundles.

---

## Features

- **All 4 outcome animations:** `2star` (Blue), `3star` (Gold), `4star` (Rainbow), and `flip` (`3★ → 4★` fakeout).
- **Custom 1-pull or 10-pull layouts:** Set any rarity (`2`, `3`, or `4`) on each of the 10 crystal orb slots.
- **Interactive Play Mode viewer:** Keyboard controls to switch rarities, pause/resume, trigger the spin, or toggle 1/10-pull inside Unity.
- **Headless PC MP4 export:** Configurable resolution, FPS, and x264 CRF via `tools/render_gacha.py` on either a hardware GPU (`OpenGLCore 4.5`) or CPU software OpenGL (`Mesa llvmpipe`).

---

## Prerequisites

1. **Unity 2022.3 LTS** (verified on `2022.3.62f2`) installed via Unity Hub.
2. **FFmpeg** installed and available on `PATH` (or passed via `--ffmpeg`).
3. **Python 3.10+** (standard library only — no third-party Python packages needed for `patch_project.py` or `render_gacha.py`).
4. **.NET 10 SDK** (for building/running ReSekai and `tools/RecoverGacha`).
5. **External community tools (cloned separately):**
   - [ReSekai](https://github.com/MetaSekaiLab/ReSekai) — reconstructs a Unity project and GLES3/OpenGLCore shaders from your game files.
   - [sssekai](https://github.com/mos9527/sssekai) — downloads/decrypts your required on-demand asset bundles.
6. **Your own Project SEKAI files:**
   - Game `.apk` / `.xapk` containing `libil2cpp.so` (ARM64) and `global-metadata.dat` (verified on JP `7.1.1`).
   - Decrypted on-demand asset bundles for the gacha scene and shaders (see Step 1 below).

---

## Setup Guide (Supply Your Own Assets)

### 1. Gather your game bundles

Extract `libil2cpp.so` and `global-metadata.dat` from your APK/XAPK, and decrypt/collect the required on-demand bundles into one folder (e.g. `./bundles_decrypted/`) using `sssekai` (or from your own device):

- **Gacha scene & effects:** `live_pv/sp/gacha/*` (including `main`, `effect`, `model`, `timeline`, `signal`)
- **Shaders (required so materials do not render magenta):**
  - `shader/common`
  - `shader/extend_live`
  - `shader/live`
  - `shader/particles`
  - `shader/rp_common`
  - `shader/sandbox`
  - `shader/unlit`

### 2. Reconstruct the Unity project with ReSekai

Run **ReSekai** on your APK/XAPK + decrypted bundles folder (with `--scripts stubs` first so ReSekai builds the project layout, assets, materials, and reconstructed GLSL shaders quickly):

```bash
# Example (adjust paths to your ReSekai checkout, APK, and decrypted bundles)
dotnet run --project /path/to/ReSekai/src/ReSekai -- \
  --apk /path/to/pjsekai.xapk \
  --bundles /path/to/bundles_decrypted \
  --out /path/to/resekai_gacha \
  --scripts stubs
```

Make sure `<unity_project>/.resekai/libil2cpp.so` and `<unity_project>/.resekai/global-metadata.dat` are present before Step 3.

### 3. Recover the required C# assemblies & gacha types

ReSekai's `--scripts stubs` leaves URP, Timeline, SpringBone, and gacha controller methods as `throw null;` stubs. Run `tools/RecoverGacha` (pointing `-p:ReSekaiSrc` at your local `ReSekai/src` directory) to decompile only the 11 engine/utility assemblies and ~240 targeted `Assembly-CSharp` types needed for the gacha animation:

```bash
dotnet run --project gacha-renderer/tools/RecoverGacha/RecoverGacha.csproj \
  -p:ReSekaiSrc=/path/to/ReSekai/src -- \
  --project /path/to/resekai_gacha \
  --extra-types gacha-renderer/tools/extra_types.txt
```

### 4. Apply compatibility patches & install `GachaViewer`

Run `patch_project.py` to copy `GachaViewer.cs` and `BuildGachaViewerScene.cs` into your Unity project and apply the minimal compile/runtime fixes (`TimelinePlayable` track isolation, `CharacterModel` offline guards, `NativeImports` visibility, `SpringBone` asmdef reference, and `Sekai.Extensions` helpers):

```bash
python gacha-renderer/tools/patch_project.py --project /path/to/resekai_gacha
```

> Use `--dry-run` first if you want to preview the files that will be copied or patched.

---

## Usage

### Option A — Headless MP4 Render (CLI)

Close the Unity Editor if the project is open, then run `render_gacha.py`:

```bash
# 1080p @ 60fps on GPU (1x 4* in slot 0, 1x 3* in slot 5, 8x 2* in the rest)
python gacha-renderer/tools/render_gacha.py \
  --project /path/to/resekai_gacha \
  --pull "4,2,2,2,2,3,2,2,2,2" \
  --mode 4star \
  --width 1920 --height 1080 --fps 60 --crf 18 \
  --output gacha_1080p60.mp4
```

Other examples:

```bash
# 3* -> 4* fakeout flip at 720p @ 30fps
python gacha-renderer/tools/render_gacha.py \
  --project /path/to/resekai_gacha \
  --pull "4,3,2,2,2,2,2,2,2,2" \
  --mode flip \
  --width 1280 --height 720 --fps 30 --crf 22 \
  --output gacha_flip_720p30.mp4

# Single 4* pull
python gacha-renderer/tools/render_gacha.py \
  --project /path/to/resekai_gacha \
  --pull "4" \
  --output gacha_single_4star.mp4
```

### GPU vs. CPU Rendering Notes

ReSekai reconstructs mobile **GLES3** shaders, so Unity **must** run with `-force-glcore` (OpenGL 4.5 Core). Unity's `-nographics` flag cannot render cameras to a `RenderTexture`, so rendering works in two ways:

- **Hardware GPU (`--backend gpu`, default):** Uses your system OpenGL 4.5 GPU driver. Typical render time on a modern desktop GPU is ~30–60 seconds for a 19.4 s video (including Unity headless startup).
- **CPU-only PC (`--backend cpu`):** Uses **Mesa3D `llvmpipe`** software OpenGL 4.5:
  - **Linux:** Install `mesa-vulkan-drivers` / `libgl1-mesa-dri` and `xvfb`, then run with `--backend cpu`. The script automatically sets `LIBGL_ALWAYS_SOFTWARE=1` and wraps Unity with `xvfb-run` if `DISPLAY` is unset.
  - **Windows:** Download a Windows Mesa3D `llvmpipe` build (`opengl32.dll` x64) and pass `--mesa-dir /path/to/mesa_x64` (or place `opengl32.dll` alongside `Unity.exe`), then run with `--backend cpu`.
  - Expect CPU software rendering to be significantly slower than GPU (use `--width 1280 --height 720 --fps 30` for reasonable render times on CPU).

### Option B — Interactive Unity Play Mode

1. Open your Unity project in **Unity 2022.3 LTS** (launched with `-force-glcore` on Windows so GLES3 shaders render instead of falling back to magenta on D3D11).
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
- **OpenGLCore required:** On Windows, launching Unity with D3D11 will show broken/magenta shaders because ReSekai outputs GLSL (`GLSLPROGRAM`) shaders. Always use `-force-glcore`.
- **SpringBone bangs:** `GachaViewer` defaults to `--spring-bones` off so Miku's front bangs stay cleanly aligned with the authored keyframe pose during the upside-down camera spin. Pass `--spring-bones` if you want live UTJ `SpringBone` simulation enabled.
- **Tested build:** Verified end-to-end on **Project SEKAI JP `7.1.1`** with **Unity `2022.3.62f2`**. Other game versions may require adjusting asset paths in `BuildGachaViewerScene.cs` or extra type names in `tools/extra_types.txt`.
