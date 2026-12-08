# 3DMV Renderer — Standalone (`3dmv-renderer/main`)

Standalone Windows 3DMV desktop app using a compiled Win64 OpenGLCore Unity player (`SekaiMvPlayer.exe`) and runtime Android-to-Win64 AssetBundle retargeting (`backend/bundle_retarget.py`). No Unity Editor or Python installation is required for end users after packaging.

> **No game assets or `.exe` binaries are included in this repo.**

## Highlights

- **203 Named JP 3DMVs** including `26` Solo Virtual Live MVs (`Solo VL` toggle + standalone `SOLO VL` entries) and Another 3DMV Cut-In scenes.
- **Desktop Shader Rebinding & DoF Toggle:** `SekaiShaderRegistry` compiles desktop OpenGLCore shaders into the standalone player; Depth of Field (`Enable Depth of Field`) defaults to OFF and can be toggled in Settings.
- **Clean HCA v3.0 Audio:** Uses `vgmstream-cli.exe` to decode CRI `.acb`/`.awb` song vocals cleanly.
- **Portable & Setup Installer Packaging:** `tools/build_standalone.py` (PyInstaller) and `tools/build_installer.py` + `tools/installer.nsi` (NSIS 3 MUI2).

## Build Guide

### 1. Python Environment

```powershell
uv venv
uv pip install -r requirements.txt pyinstaller
```

### 2. Build the Standalone Unity Player Once

1. Export the base Unity project from your APK using `ReSekai` into `data/unity_project/`, recover scripts via `tools/Recover3DMV`, and run `python tools/patch_project.py`.
2. Copy `unity/Assets/MvViewer.cs`, `unity/Assets/SekaiShaderRegistry.cs`, and `unity/Assets/Editor/BuildMvScene.cs` into `data/unity_project/Assets/`.
3. Compile `dist/player/SekaiMvPlayer.exe`:

```powershell
& "C:\Program Files\Unity\Hub\Editor\2022.3.62f2\Editor\Unity.exe" `
  -batchmode -quit -force-glcore `
  -projectPath ".\data\unity_project" `
  -executeMethod BuildMvScene.BuildStandalonePlayer `
  -logFile ".\data\unity_build_player.log"
```

### 3. Run or Package

Place `vgmstream-cli.exe` (+ DLLs) in `tools/vgmstream/` and `ffmpeg.exe` in `tools/ffmpeg/` (or on `PATH`).

```powershell
# Run directly against dist/player/SekaiMvPlayer.exe
.venv\Scripts\python.exe app.py

# Or build portable bundle / Windows Setup EXE
.venv\Scripts\python.exe tools\build_standalone.py --minimal-data
.venv\Scripts\python.exe tools\build_installer.py --version 1.0.0
```
