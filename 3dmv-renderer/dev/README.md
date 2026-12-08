# 3DMV Renderer — Unity Editor Dev (`3dmv-renderer/dev`)

Developer workflow for the Project SEKAI 3DMV Studio desktop app running directly against **Unity Editor 2022.3 LTS** (`SEKAI_FORCE_UNITY_EDITOR=1`) with `SyncBundles` incremental bundle syncing.

> For the standalone no-Unity-Editor runtime, see [`../main/`](../main/) or the bundled desktop app [`../../SekaiRender/`](../../SekaiRender/).
> **No game assets or `.exe` binaries are included in this repo.**

## Prerequisites

1. **Unity Editor 2022.3 LTS** (verified on `2022.3.62f2`).
2. **.NET 10 SDK** (for building `tools/Recover3DMV` and `tools/SyncBundles` against a local `ReSekai` clone).
3. **Python 3.11+** (`uv`) + **FFmpeg** on `PATH` + **`vgmstream-cli.exe`** (+ DLLs) in `tools/vgmstream/`.
4. Your own Project SEKAI APK (verified on JP `7.1.1`).

## Setup & Run

```powershell
uv venv
uv pip install -r requirements.txt

dotnet build tools/Recover3DMV/Recover3DMV.csproj -c Release -p:ReSekaiSrc="C:\path\to\ReSekai\src"
dotnet build tools/SyncBundles/SyncBundles.csproj -c Release -p:ReSekaiRoot="C:\path\to\ReSekai"
```

1. Export the base Unity project into `data/unity_project/` with `ReSekai`, run `Recover3DMV`, and apply `python tools/patch_project.py`.
2. Copy `unity/Assets/MvViewer.cs` and `unity/Assets/Editor/BuildMvScene.cs` into `data/unity_project/Assets/`.
3. Launch via `run.bat` (sets `SEKAI_FORCE_UNITY_EDITOR=1` automatically):

```powershell
$env:SEKAI_FORCE_UNITY_EDITOR = "1"
.venv\Scripts\python.exe app.py
```
