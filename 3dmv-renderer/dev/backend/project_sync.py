"""Incremental sync of downloaded bundles into the ReSekai Unity project."""

from __future__ import annotations

import json
import shutil
import subprocess
import tempfile
from pathlib import Path
from typing import Callable

from .config import (
    BUNDLES_DIR,
    DATA_DIR,
    DEFAULT_APK_PATH,
    TOOLS_DIR,
    UNITY_PROJECT_DIR,
)

ProgressCallback = Callable[[dict], None]

SYNC_STATE_PATH = DATA_DIR / "synced_bundles.json"
SYNC_BUNDLES_DLL = TOOLS_DIR / "SyncBundles" / "bin" / "Release" / "net10.0" / "SyncBundles.dll"


def _load_synced_state() -> dict[str, int]:
    if SYNC_STATE_PATH.is_file():
        try:
            return json.loads(SYNC_STATE_PATH.read_text(encoding="utf-8"))
        except Exception:
            pass
    return {}


def _save_synced_state(state: dict[str, int]) -> None:
    SYNC_STATE_PATH.parent.mkdir(parents=True, exist_ok=True)
    SYNC_STATE_PATH.write_text(json.dumps(state, indent=2, sort_keys=True), encoding="utf-8")


def record_all_current_bundles_synced() -> int:
    """Snapshot all bundles currently in data/bundles as synced (call after initial ReSekai export)."""
    state: dict[str, int] = {}
    if BUNDLES_DIR.is_dir():
        for p in BUNDLES_DIR.rglob("*"):
            if p.is_file():
                rel = p.relative_to(BUNDLES_DIR).as_posix()
                state[rel] = p.stat().st_size
    _save_synced_state(state)
    return len(state)


def get_unsynced_bundles(bundle_names: list[str]) -> list[str]:
    state = _load_synced_state()
    unsynced: list[str] = []
    for b in bundle_names:
        if not b or b.startswith("music/long/"):
            # Audio bundles are decoded to WAV directly and don't need Unity YAML export
            continue
        p = BUNDLES_DIR / b
        if not p.is_file():
            continue
        if state.get(b) != p.stat().st_size:
            unsynced.append(b)
    return sorted(set(unsynced))


def sync_bundles_to_unity(
    required_bundles: list[str],
    all_with_deps: list[str],
    on_progress: ProgressCallback | None = None,
) -> dict:
    """Incrementally export any unsynced bundles into data/unity_project/Assets/Sekai/."""
    unsynced = get_unsynced_bundles(required_bundles)
    if not unsynced:
        if on_progress:
            on_progress({"stage": "sync", "percent": 100, "message": "Unity assets already synced."})
        return {"ok": True, "syncedCount": 0}

    if not SYNC_BUNDLES_DLL.is_file():
        raise FileNotFoundError(f"SyncBundles tool not built: {SYNC_BUNDLES_DLL}")
    if not (UNITY_PROJECT_DIR / ".resekai" / "libil2cpp.so").is_file():
        raise FileNotFoundError(f"Unity project not initialized: {UNITY_PROJECT_DIR}")
    if not DEFAULT_APK_PATH.is_file():
        raise FileNotFoundError(f"Base APK not found: {DEFAULT_APK_PATH}")

    # Stage unsynced bundles + all their transitive deps so PPtr references resolve cleanly
    stage_set = sorted(
        {
            b
            for b in (list(unsynced) + list(all_with_deps))
            if b and not b.startswith("music/long/") and (BUNDLES_DIR / b).is_file()
        }
    )

    if on_progress:
        on_progress(
            {
                "stage": "sync",
                "percent": 20,
                "message": f"Exporting {len(unsynced)} new bundle(s) ({len(stage_set)} with deps) to Unity...",
            }
        )

    with tempfile.TemporaryDirectory(prefix="sekai_sync_stage_") as stage_dir:
        stage_root = Path(stage_dir)
        for b in stage_set:
            src = BUNDLES_DIR / b
            dst = stage_root / b
            dst.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(src, dst)

        cmd = [
            "dotnet",
            str(SYNC_BUNDLES_DLL),
            "--project",
            str(UNITY_PROJECT_DIR),
            "--apk",
            str(DEFAULT_APK_PATH),
            "--bundles",
            str(stage_root),
        ]
        res = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        if res.returncode != 0:
            raise RuntimeError(f"SyncBundles failed (rc={res.returncode}): {(res.stderr or res.stdout)[-600:]}")

    state = _load_synced_state()
    for b in stage_set:
        p = BUNDLES_DIR / b
        if p.is_file():
            state[b] = p.stat().st_size
    _save_synced_state(state)

    if on_progress:
        on_progress({"stage": "sync", "percent": 100, "message": f"Synced {len(unsynced)} new bundle(s) to Unity."})
    return {"ok": True, "syncedCount": len(unsynced), "stagedCount": len(stage_set)}
