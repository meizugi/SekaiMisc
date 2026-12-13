"""Cast presets, rendered MP4 listing, safe file opening, and local cache disk stats."""

from __future__ import annotations

import json
import os
import subprocess
import sys
import time
from pathlib import Path
from typing import Any

from .config import AUDIO_DIR, BUNDLES_DIR, DATA_DIR, OUTPUT_DIR, THUMBS_DIR

PRESETS_PATH = DATA_DIR / "presets.json"
WIN64_BUNDLES_DIR = DATA_DIR / "bundles_win64"

# Core pre-bundled shader & Gacha files kept intact when the user clears downloaded 3DMV/costume cache.
CORE_PRESERVED_BUNDLES = frozenset({
    "shader/common",
    "shader/live",
    "shader/extend_live",
    "shader/particles",
    "shader/rp_common",
    "shader/sandbox",
    "shader/unlit",
    "live_pv/model/characterv2/face/common",
    "live_pv/model/character_settings/water_eye_preset",
    "live_pv/sp/gacha/main",
    "live_pv/sp/gacha/effect",
    "live_pv/sp/gacha/model/character",
    "live_pv/sp/gacha/model/stage",
    "live_pv/sp/gacha/signal",
    "live_pv/sp/gacha/timeline",
    "gacha/sound/se/se_gacha",
    "sound/menu/menu_bgm/gacha_3rd",
})


def _norm_rel(base: Path, full: Path) -> str:
    return full.relative_to(base).as_posix()


def _prune_empty_dirs(root: Path) -> None:
    if not root.is_dir():
        return
    for dirpath, _dirnames, _filenames in os.walk(root, topdown=False):
        p = Path(dirpath)
        if p == root:
            continue
        try:
            if not any(p.iterdir()):
                p.rmdir()
        except OSError:
            pass


CLEARABLE_THUMB_SUBDIRS = ("costume", "card_art", "event_banner", "area_bg", "vl_banner", "mysekai_fixture")


def _scan_dir_stats(
    root: Path,
    *,
    skip_names: frozenset[str] = frozenset(),
    preserved: frozenset[str] = frozenset(),
) -> tuple[int, int, int, int]:
    """Fast recursive os.scandir() size & clearable file counter (zero extra stat syscalls on Windows)."""
    if not root.is_dir():
        return 0, 0, 0, 0
    total_bytes = 0
    total_files = 0
    clear_bytes = 0
    clear_files = 0
    stack: list[tuple[str, str]] = [(str(root), "")]
    check_preserved = bool(preserved)
    while stack:
        cur_dir, rel_prefix = stack.pop()
        try:
            with os.scandir(cur_dir) as it:
                for entry in it:
                    name = entry.name
                    try:
                        if entry.is_dir(follow_symlinks=False):
                            sub_rel = f"{rel_prefix}{name}/" if check_preserved else ""
                            stack.append((entry.path, sub_rel))
                            continue
                        if name in skip_names:
                            continue
                        sz = entry.stat(follow_symlinks=False).st_size
                    except OSError:
                        continue
                    total_bytes += sz
                    total_files += 1
                    if not check_preserved or (rel_prefix + name) not in preserved:
                        clear_bytes += sz
                        clear_files += 1
        except OSError:
            continue
    return total_bytes, total_files, clear_bytes, clear_files


def compute_disk_stats() -> dict[str, int]:
    bundle_bytes, bundle_count, b_clear_b, b_clear_n = _scan_dir_stats(
        BUNDLES_DIR, preserved=CORE_PRESERVED_BUNDLES
    )
    win64_bytes, _w_cnt, w_clear_b, w_clear_n = _scan_dir_stats(
        WIN64_BUNDLES_DIR,
        skip_names=frozenset({".retarget_state.json"}),
        preserved=CORE_PRESERVED_BUNDLES,
    )
    audio_bytes, _a_cnt, a_clear_b, a_clear_n = _scan_dir_stats(AUDIO_DIR)

    costume_thumb_bytes = 0
    t_clear_b = 0
    t_clear_n = 0
    for sub in CLEARABLE_THUMB_SUBDIRS:
        sb, _sc, scb, scn = _scan_dir_stats(THUMBS_DIR / sub)
        costume_thumb_bytes += sb
        t_clear_b += scb
        t_clear_n += scn

    clearable_bytes = b_clear_b + w_clear_b + a_clear_b + t_clear_b
    clearable_files = b_clear_n + w_clear_n + a_clear_n + t_clear_n

    return {
        "downloadedBundleCount": bundle_count,
        "downloadedBytes": clearable_bytes,
        "rawBundleBytes": bundle_bytes,
        "win64Bytes": win64_bytes,
        "decodedAudioBytes": audio_bytes,
        "costumeThumbBytes": costume_thumb_bytes,
        "totalCacheBytes": bundle_bytes + win64_bytes + audio_bytes + costume_thumb_bytes,
        "clearableBytes": clearable_bytes,
        "clearableFileCount": clearable_files,
    }


def _collect_clearable_files() -> list[Path]:
    targets: list[Path] = []
    for root_dir in (BUNDLES_DIR, WIN64_BUNDLES_DIR):
        if not root_dir.is_dir():
            continue
        for dirpath, _dirnames, filenames in os.walk(root_dir):
            for fn in filenames:
                if fn == ".retarget_state.json":
                    continue
                full = Path(dirpath) / fn
                if _norm_rel(root_dir, full) in CORE_PRESERVED_BUNDLES:
                    continue
                targets.append(full)

    if AUDIO_DIR.is_dir():
        for dirpath, _dirnames, filenames in os.walk(AUDIO_DIR):
            for fn in filenames:
                targets.append(Path(dirpath) / fn)

    for sub in CLEARABLE_THUMB_SUBDIRS:
        sub_dir = THUMBS_DIR / sub
        if not sub_dir.is_dir():
            continue
        for dirpath, _dirnames, filenames in os.walk(sub_dir):
            for fn in filenames:
                targets.append(Path(dirpath) / fn)

    return targets


def clear_local_cache() -> dict[str, Any]:
    """Delete downloaded 3DMV/costume/story bundles, Win64 retarget cache, decoded audio, and clearable thumbnails.

    Always preserves exported MP4s (output/), master DB, abcache, presets, app_settings,
    character portraits, song jackets, and core pre-bundled shader/gacha bundles.
    """
    freed = 0
    removed = 0

    # Retry up to 3 passes so files briefly released after stopping Unity are 100% removed in one click
    pending = _collect_clearable_files()
    for attempt in range(3):
        still_locked: list[Path] = []
        for full in pending:
            try:
                if not full.exists():
                    continue
                sz = full.stat().st_size
                full.unlink()
                freed += sz
                removed += 1
            except OSError:
                if full.exists():
                    still_locked.append(full)
        if not still_locked:
            break
        pending = still_locked
        if attempt < 2:
            time.sleep(0.18)

    for root_dir in (BUNDLES_DIR, WIN64_BUNDLES_DIR, AUDIO_DIR):
        _prune_empty_dirs(root_dir)
    for sub in CLEARABLE_THUMB_SUBDIRS:
        _prune_empty_dirs(THUMBS_DIR / sub)

    state_path = WIN64_BUNDLES_DIR / ".retarget_state.json"
    if state_path.is_file():
        try:
            raw = json.loads(state_path.read_text(encoding="utf-8"))
            if isinstance(raw, dict):
                kept = {k: v for k, v in raw.items() if k == "_v" or k in CORE_PRESERVED_BUNDLES}
                state_path.write_text(json.dumps(kept, indent=2), encoding="utf-8")
        except Exception:
            try:
                state_path.unlink()
            except OSError:
                pass

    return {
        "ok": True,
        "freedBytes": freed,
        "removedFiles": removed,
        "disk": compute_disk_stats(),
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


def _open_path_in_os(target: Path) -> None:
    if os.name == "nt":
        os.startfile(str(target))
    elif sys.platform == "darwin":
        subprocess.Popen(["open", str(target)])
    else:
        subprocess.Popen(["xdg-open", str(target)])


def open_render_file(filename: str) -> dict[str, Any]:
    safe_name = Path(filename).name
    target = (OUTPUT_DIR / safe_name).resolve()
    if target.parent != OUTPUT_DIR.resolve() or not target.is_file():
        return {"ok": False, "error": "File not found in output directory.", "renders": list_renders()}
    _open_path_in_os(target)
    return {"ok": True}


def delete_render_file(filename: str) -> dict[str, Any]:
    safe_name = Path(filename or "").name
    if not safe_name or not safe_name.lower().endswith(".mp4"):
        return {"ok": False, "error": "Invalid MP4 filename.", "renders": list_renders()}
    target = (OUTPUT_DIR / safe_name).resolve()
    if target.parent != OUTPUT_DIR.resolve():
        return {"ok": False, "error": "Invalid output path.", "renders": list_renders()}
    if target.is_file():
        try:
            target.unlink()
        except OSError as exc:
            return {"ok": False, "error": f"Could not delete file: {exc}", "renders": list_renders()}
    return {"ok": True, "deleted": safe_name, "renders": list_renders()}


def open_output_folder() -> dict[str, Any]:
    OUTPUT_DIR.mkdir(parents=True, exist_ok=True)
    _open_path_in_os(OUTPUT_DIR)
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
