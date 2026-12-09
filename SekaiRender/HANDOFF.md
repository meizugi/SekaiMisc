# SekaiRender — Project Handoff (`v1.4.0` Release State)

**Last Updated:** 2026-12-10  
**Target Game Build:** Project SEKAI (JP) `v7.1.1` (`com.sega.pjsekai`, data `7.1.0.110`)  
**Current Release:** `v1.4.0` (`meizugi/SekaiMisc` `main`)  
**Unity Editor:** `E:\2022.3.62f2\Editor\Unity.exe` (StandaloneWindows64, Mono2x, OpenGLCore 4.5)  
**Python Environment:** `E:\Sekai-Modding\.venv\Scripts\python.exe` (managed with `uv`)  
**Local Git Repo Checkout:** `E:\Sekai-Modding\temp\resekai_build\SekaiMisc`

---

## 1. Current Verified State (`v1.4.0`)

All 5 desktop studios are implemented in `E:\Sekai-Modding\sekai_3dmv` (`35,491` source LoC across `85` source files after splitting `backend/vl_mc_parser.py` out of `backend/vl_launcher.py`, `0` unused Python imports, `0` missing Bridge endpoints, `0` orphaned UI assets):
1. **3DMV Renderer** — live 3D + headless MP4 export, full cast/costume/hair/accessory/color/cut-in customization, unconditional per-slot `body`/`face`/`accessory` material cloning (fixed Demon Lord `mv_0767` red faces on duplicate/insert characters, verified in-game), `Trim silent intro` PCM RMS audio onset + 0.05s fade-lift probe (`MvViewer.Playback.cs`), Japanese font HUD (`MvViewer.Render.cs`).
2. **3D Gacha Renderer** — 3rd Anniversary gacha stage, 1/10-pull orb rarities, synced wait-loop audio, `LateUpdate()` hair/SpringBone stepping in Live mode (`GachaViewer.cs`).
3. **Live2D Story Reader** — Main/Event, Card Side Stories, and Area Conversations; Cubism 5.1.0 Live2D + official UI prefabs + live/MP4.
4. **3D Costume Viewer** — docked/pop-out orbit viewport, `MATCHING SET` bar, mid-animation outfit swap continuity, blink-safe `Replay Pose`, PNG snapshot.
5. **Virtual Live & Connect Live Free-Roam Viewer (`NEW in v1.4.0 — Initial Release`)** — all **533** JP Virtual Lives & Connect Lives (`backend/vl_catalog.py`, `backend/vl_launcher.py`, `backend/vl_mc_parser.py`, `unity/Assets/VirtualLiveViewer*.cs`, `ui/js/vl.js`, `ui/css/vl.css`):
   - All **468** Virtual Live / MCTimeline / SuperVirtualLive / Connect Live stub classes recovered in `tools/extra_virtuallive.txt` (`0` failed).
   - Fixed URP renderer index (`SetRenderer(5)` / `SekaiRendererLive`), `LayerID.LiveMV`, `SekaiGlobalSpotLight.Reset()` + `SetEnabled(false)`, `SekaiAmbientLight`, `SekaiGlobalSettings.ResetFog()`, `SekaiFlareLight`, per-slot `SekaiCharacterRimLight`, `Setup3DType.MusicVideo`, 180° stage orientation for standard VL MC & Music, `VirtualLivePerformerBundleBuildData` standing positions, `moverRoot` isolation (`applyRootMotion=false`), `0.30s` `AnimationMixerPlayable` crossfade, one-shot gesture pose hold (`hasLoopClip`), additive facial layer + blendshape reset, dynamic subtitle height, and authentic JP fonts.
   - VL Music pipeline: omits conflicting 3DMV `stage`/`light`/`effect`/`penlight` timelines when `live_pv/virtual_live/timeline/*` exists; calls `pd.Play()` on manual directors so `AmbientLightMixerBehaviour.OnGraphStart()` and `FogMixerBehaviour.OnGraphStart()` fire; binds `MeshTrack` spotlight beams (`SetTarget(..., Vector3.one)`) and `EffectTrack` particles (`SetParent(...)` + material rebind); supports `prefabType` (`sit_body`/`guitar_body`), `MusicItemModel` instruments + `CopyTransform`, `StageDecoration0..N`, `stage_override_texture`, `MusicExtension`, and exact `(0,0,0)` root-bone formation alignment.
   - **Visually verified across 9 diverse Virtual Lives (1280×720 live captures, `swap=0`, `ipost_null=0`):**
     - `Echo of a Prayer アフターライブ — 東京テディベア` (all 5 Leo/need instruments in hand, gym floor/X-screen decoration, red volumetric spotlights)
     - `Stay solid, No fold アフターライブ — 悪魔の踊り方` & `MC #1` (purple beam, street monitors, clean lighting, KAITO poses)
     - `HAPPY BIRTHDAYライブ 雫 2026 — Color of Drops` (legacy fallback without VL override timeline, stage decorations, V-formation)
     - `6th Anniversary スペシャルソロライブ（KAITO） — オールセーブチャレンジ` (Solo VL spotlight + particles)
     - `5th Anniversary Special Message（KAITO）` (Shibuya crossing + subtitle)
     - `記念ライブ Leo/need — MC #1` & `ロキ` (classic `mc_scenario` + classic music with all 5 instruments + `ROKIROKI` neon walls)
     - `コネクトライブ AWAKE Real Pulse DAY2 — メドレー1（第二）` (stage prefab loads; Connect Live `StageSwitchTrack`/SSE mocap remains experimental — deferred to `v1.4.1+`).
6. **Download All Assets (`Offline Archive Manager`, `NEW in v1.4.0`)** — `backend/bulk_downloader.py`, `backend/bridge.py`, `ui/index.html`, `ui/js/settings.js`, `ui/css/vl.css`:
   - Measured JP `abcache.db` (v11 slim index) offline totals:
     - **3DMV Renderer:** `25,799` files (`25.93 GB`)
     - **3D Gacha Renderer:** `17` files (`0.01 GB`)
     - **Live2D Story Reader:** `15,999` files (`19.49 GB`)
     - **3D Costume Viewer:** `20,291` files (`15.13 GB`)
     - **Virtual Live & Connect Live:** `32,388` files (`41.27 GB`)
     - **Everything (100% Offline, deduplicated union):** `49,323` files (`60.94 GB` raw bundles)

### Consumer & Audit Hardening Included in `v1.4.0`
- **Read-only install safety (`backend/config.py`, `backend/updater.py`):** fixed `bundles/shader` `FileNotFoundError` when installed under `Program Files`, seeded pre-bundled Gacha bundles & portraits/jackets, added `app_dir_writable` check, and UTF-8 BOM (`utf-8-sig`) on `apply_update.ps1` for Unicode paths.
- **Upgrade settings preservation (`tools/build_standalone.py`):** no longer bundles developer `app_settings.json` into portable builds.
- **Process lifecycle (`app.py`, `backend/http_preview.py`, `backend/bridge.py`):** unified `shutdown_all_viewers()` terminates all Unity child processes (`costume_viewer`, `runner`, `_story_procs`, `_vl_procs`) on app exit, `Clear Cache`, and updater restart.
- **Frontend fixes:** Settings 4 checkboxes arranged in a 2×2 grid (`.settings-check-grid`); VL chooser card sizing + generation-safe `pumpBannerQueue()` + `readyKeys` (no blank scrolled rows); `file://` thumbnail fallback; mode-picker startup race fixed across Costume/Story/VL; `abcache` v11 includes Gacha audio, Virtual Live, Connect Live, and thumbnail bundles.

---

## 2. Known Ground-Truth Caveats & `v1.4.1+` Follow-ups

- **Virtual Live Viewer (`v1.4.0` initial release):** Standard After Lives, Birthday Lives, Solo Virtual Lives, Special Messages, Classic MCs, and Modern MCTimelines render cleanly, though minor quirks may still appear across the 533-live catalog.
- **Connect Live (`streaming_live`, 25 lives — experimental in `v1.4.0`):** Stage prefabs and concert audio load, but Connect Live's `StageSwitchTrack`/`RenderAmbientLightTrack` lighting and live-streamed SSE/recorded `streaming_live/archive/*` mocap playback still need dedicated `StreamingLive` support in `v1.4.1+`.
- **Offline completeness:** Once **Everything (100% Offline)** is downloaded (`60.94 GB` raw bundles + master JSONs), all 5 studios run 100% offline. First playback of any newly touched bundle performs local CPU Win64 retargeting (`data/bundles_win64/`) and local `vgmstream-cli` HCA->WAV decoding (`data/audio/`), which requires no internet access.
- **God-file follow-ups (`v1.4.1+`):** `unity/Assets/CostumeViewer.cs` (`1,473` LoC) and `unity/Assets/VirtualLiveViewer.Playback.cs` (`1,285` LoC) can be split into partial files (`CostumeViewer.Scene.cs`/`Ui.cs`, `VirtualLiveViewer.Mc.cs`/`Music.cs`) in a future pass.
- **Deferred (Separate Project Later):** Android port (`sekai_render_android`, Android only — native ASTC bundles without Win64 retargeting) and low-end GPU BC7/DXT5 optimization.
