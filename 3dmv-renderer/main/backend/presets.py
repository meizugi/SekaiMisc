"""Cast presets, rendered MP4 listing, safe file opening, and local cache disk stats."""

from __future__ import annotations

import json
import os
import time
from pathlib import Path
from typing import Any

from .config import AUDIO_DIR, BUNDLES_DIR, DATA_DIR, OUTPUT_DIR

PRESETS_PATH = DATA_DIR / "presets.json"


def compute_disk_stats() -> dict[str, int]:
    bundle_bytes = 0
    bundle_count = 0
    if BUNDLES_DIR.is_dir():
        for dirpath, _dirnames, filenames in os.walk(BUNDLES_DIR):
            for fn in filenames:
                try:
                    bundle_bytes += os.path.getsize(os.path.join(dirpath, fn))
                    bundle_count += 1
                except OSError:
                    pass
    audio_bytes = 0
    if AUDIO_DIR.is_dir():
        for p in AUDIO_DIR.glob("*.wav"):
            if p.is_file():
                audio_bytes += p.stat().st_size
    return {
        "downloadedBundleCount": bundle_count,
        "downloadedBytes": bundle_bytes,
        "decodedAudioBytes": audio_bytes,
    }


def list_renders(limit: int = 20) -> list[dict[str, Any]]:
    OUTPUT_DIR.mkdir(parents=True, exist_ok=True)
    files = sorted(
        (p for p in OUTPUT_DIR.glob("*.mp4") if p.is_file()),
        key=lambda p: p.stat().st_mtime,
        reverse=True,
    )
    return [
        {
            "name": p.name,
            "sizeBytes": p.stat().st_size,
            "mtime": int(p.stat().st_mtime),
        }
        for p in files[:limit]
    ]


def open_render_file(filename: str) -> dict[str, Any]:
    safe_name = Path(filename).name
    target = (OUTPUT_DIR / safe_name).resolve()
    if target.parent != OUTPUT_DIR.resolve() or not target.is_file():
        return {"ok": False, "error": "File not found in output directory."}
    os.startfile(str(target))
    return {"ok": True}


def open_output_folder() -> dict[str, Any]:
    OUTPUT_DIR.mkdir(parents=True, exist_ok=True)
    os.startfile(str(OUTPUT_DIR))
    return {"ok": True}


def list_presets() -> list[dict[str, Any]]:
    if not PRESETS_PATH.is_file():
        return []
    try:
        data = json.loads(PRESETS_PATH.read_text(encoding="utf-8"))
        if isinstance(data, list):
            return data
    except Exception:
        pass
    return []


def save_preset(name: str, mv_id: str, vocal_ab: str, slots: list[dict[str, Any]]) -> dict[str, Any]:
    clean = (name or "").strip()[:60]
    if not clean:
        return {"ok": False, "error": "Preset name is required."}
    cur = list_presets()
    entry = {
        "name": clean,
        "mvId": str(mv_id),
        "vocalAssetName": str(vocal_ab or ""),
        "savedAt": int(time.time()),
        "slots": slots,
    }
    cur = [p for p in cur if p.get("name") != clean]
    cur.insert(0, entry)
    PRESETS_PATH.parent.mkdir(parents=True, exist_ok=True)
    PRESETS_PATH.write_text(json.dumps(cur[:50], indent=2, ensure_ascii=False), encoding="utf-8")
    return {"ok": True, "presets": cur[:50]}


def delete_preset(name: str) -> dict[str, Any]:
    cur = [p for p in list_presets() if p.get("name") != name]
    PRESETS_PATH.parent.mkdir(parents=True, exist_ok=True)
    PRESETS_PATH.write_text(json.dumps(cur, indent=2, ensure_ascii=False), encoding="utf-8")
    return {"ok": True, "presets": cur}
