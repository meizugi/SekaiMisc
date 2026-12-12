"""Per-studio and full offline bulk asset downloader."""

from __future__ import annotations

import threading
from typing import Any, Callable

from .abcache_index import AbcacheIndex, scan_local_bundles
from .downloader import download_bundles, load_unavailable_bundles
from .master_db import (
    ensure_master_db,
    ensure_mysekai_master_db,
    ensure_story_master_db,
    ensure_vl_master_db,
)

_SHARED_SHADERS = ("shader/",)
_SHARED_CHARS = (
    "live_pv/model/characterv2/",
    "live_pv/model/character/head_optional/",
    "live_pv/model/character/color_variation/",
    "live_pv/model/another_character/",
    "live_pv/model/character_settings/",
    "character/character_select_small",
    "thumbnail/costume",
)

STUDIO_SPECS: list[dict[str, Any]] = [
    {
        "key": "3dmv",
        "label": "3DMV Renderer",
        "desc": "All 3DMV timelines, stages, props, song audio, jackets, and 3D character costumes.",
        "prefixes": (
            *_SHARED_SHADERS,
            *_SHARED_CHARS,
            "live_pv/mv_data/",
            "live_pv/timeline/",
            "live_pv/model/stage/",
            "live_pv/model/stage_decoration/",
            "live_pv/model/stage_override_texture/",
            "live_pv/model/camera_decoration/",
            "live_pv/model/height_fog/",
            "live_pv/model/mesh_flare_para/",
            "live_pv/model/sekai_lens_flare/",
            "live_pv/model/water_caustics",
            "live_pv/model/music_item/",
            "live_pv/model/penlight/",
            "music/long/",
            "music/jacket/",
        ),
        "master": ("base",),
    },
    {
        "key": "gacha",
        "label": "3D Gacha Renderer",
        "desc": "3rd Anniversary gacha stage, orb animations, effects, BGM, and SE audio.",
        "prefixes": (
            *_SHARED_SHADERS,
            "live_pv/sp/gacha/",
            "gacha/sound/se/se_gacha",
            "sound/menu/menu_bgm/gacha_3rd",
            "live_pv/model/characterv2/face/common",
            "live_pv/model/character_settings/water_eye_preset",
        ),
        "master": (),
    },
    {
        "key": "story",
        "label": "Live2D Story Reader",
        "desc": "Main, Event, Card Side Stories & Area Conversations: scripts, Live2D models, backgrounds, BGM, and voices.",
        "prefixes": (
            *_SHARED_SHADERS,
            "scenario/",
            "live2d/",
            "event_story/",
            "unit_story/",
            "sound/scenario/",
            "sound/card_scenario/",
            "sound/actionset/",
            "character/scenario_data",
            "character/member/",
            "character/member_small/",
            "home/banner/",
            "character_archive/",
            "area/area25",
            "area/area28",
        ),
        "master": ("base", "story"),
    },
    {
        "key": "costume",
        "label": "3D Costume Viewer",
        "desc": "All 26 characters' bodies, V1 & V2 accessories, hairstyles, eye presets, and wardrobe pose animations.",
        "prefixes": (
            *_SHARED_SHADERS,
            "live_pv/model/characterv2/",
            "live_pv/model/character/head_optional/",
            "live_pv/model/character/color_variation/",
            "live_pv/model/character_settings/",
            "character/motion/costume_setting/",
            "character/character_select_small",
            "thumbnail/costume",
        ),
        "master": ("base",),
    },
    {
        "key": "mysekai",
        "label": "MySEKAI Chibi Viewer",
        "desc": "All SD chibi models, idle/move/emote motions, facial presets, and interactive furniture models & timelines.",
        "prefixes": (
            "mysekai/character/",
            "mysekai/character_motion",
            "mysekai/character_alone_action",
            "mysekai/character_settings",
            "mysekai/fixture/",
            "mysekai/fixture_timeline/",
            "mysekai/effect/",
            "mysekai/thumbnail/fixture/",
        ),
        "master": ("base", "mysekai"),
    },
    {
        "key": "vl",
        "label": "Virtual Live Viewer",
        "desc": "All After Lives, Birthdays, Paid Solo Virtual Lives & Special Messages (stages, MCs, songs, motions, voices).",
        "prefixes": (
            *_SHARED_SHADERS,
            *_SHARED_CHARS,
            "virtual_live/mc/",
            "virtual_live/live/",
            "virtual_live/performer/",
            "virtual_live/stage_settings/",
            "virtual_live/sound/se",
            "virtual_live/select/banner/",
            "paid_virtual_live/thumbnail/",
            "live_pv/virtual_live/",
            "live_pv/mv_data/",
            "live_pv/timeline/",
            "live_pv/model/stage/",
            "live_pv/model/stage_decoration/",
            "live_pv/model/stage_override_texture/",
            "live_pv/model/height_fog/",
            "live_pv/model/mesh_flare_para/",
            "live_pv/model/sekai_lens_flare/",
            "live_pv/model/water_caustics",
            "live_pv/model/music_item/",
            "live_pv/model/penlight/",
            "music/long/",
        ),
        "master": ("base", "vl"),
    },
]

_SPEC_BY_KEY = {s["key"]: s for s in STUDIO_SPECS}


def resolve_studio_bundles(abcache: AbcacheIndex, studio_key: str) -> list[str]:
    """Return sorted deduplicated bundle list (with transitive deps) for a studio key or 'all'."""
    key = (studio_key or "").strip().lower()
    if key == "all":
        prefixes: list[str] = []
        seen_p: set[str] = set()
        for spec in STUDIO_SPECS:
            for p in spec["prefixes"]:
                if p not in seen_p:
                    seen_p.add(p)
                    prefixes.append(p)
        pref_tuple = tuple(prefixes)
    else:
        spec = _SPEC_BY_KEY.get(key)
        if spec is None:
            raise ValueError(f"Unknown studio key: {studio_key}")
        pref_tuple = tuple(spec["prefixes"])

    unavailable = load_unavailable_bundles()
    roots = [name for name in abcache.sizes if name.startswith(pref_tuple) and name not in unavailable]
    return [b for b in abcache.expand_dependencies(roots) if b not in unavailable]


def compute_bulk_download_summary(abcache: AbcacheIndex) -> dict[str, Any]:
    """Compute exact total vs downloaded vs missing counts and bytes for each studio and 'all'."""
    local = scan_local_bundles()
    sizes = abcache.sizes

    def _entry(key: str, label: str, desc: str, bundles: list[str]) -> dict[str, Any]:
        total_files = len(bundles)
        total_bytes = 0
        downloaded_files = 0
        missing_bytes = 0
        for b in bundles:
            sz = int(sizes.get(b, 0))
            total_bytes += sz
            if b in local:
                downloaded_files += 1
            else:
                missing_bytes += sz
        missing_files = total_files - downloaded_files
        return {
            "key": key,
            "label": label,
            "desc": desc,
            "totalFiles": total_files,
            "downloadedFiles": downloaded_files,
            "missingFiles": missing_files,
            "totalBytes": total_bytes,
            "missingBytes": missing_bytes,
            "ready": missing_files == 0 and total_files > 0,
        }

    studios: list[dict[str, Any]] = []
    union_set: set[str] = set()
    for spec in STUDIO_SPECS:
        bundles = resolve_studio_bundles(abcache, spec["key"])
        union_set.update(bundles)
        studios.append(_entry(spec["key"], spec["label"], spec["desc"], bundles))

    all_entry = _entry(
        "all",
        "Everything (100% Offline)",
        "All 6 studios + Master databases",
        sorted(union_set),
    )

    return {
        "ok": True,
        "studios": studios,
        "all": all_entry,
    }


def download_studio_assets(
    abcache: AbcacheIndex,
    studio_key: str,
    on_progress: Callable[[dict[str, Any]], None] | None = None,
    cancel_event: threading.Event | None = None,
) -> dict[str, Any]:
    """Download all missing CDN bundles + master JSONs for the chosen studio (or 'all')."""
    key = (studio_key or "").strip().lower()
    if key != "all" and key not in _SPEC_BY_KEY:
        return {"ok": False, "error": f"Unknown studio key: {studio_key}"}

    label = "All 6 Studios" if key == "all" else _SPEC_BY_KEY[key]["label"]
    masters = {"base", "story", "vl", "mysekai"} if key == "all" else set(_SPEC_BY_KEY[key].get("master") or ())

    if on_progress:
        on_progress({"stage": "bulk", "percent": 2, "message": f"Syncing master databases for {label}..."})
    if "base" in masters:
        ensure_master_db(force=False)
    if "story" in masters:
        ensure_story_master_db(force=False)
    if "vl" in masters:
        ensure_vl_master_db(force=False)
    if "mysekai" in masters:
        ensure_mysekai_master_db(force=False)

    if cancel_event is not None and cancel_event.is_set():
        return {"ok": False, "cancelled": True, "error": "Download cancelled by user."}

    bundles = resolve_studio_bundles(abcache, key)
    local = scan_local_bundles()
    missing = [b for b in bundles if b not in local]

    if not missing:
        if on_progress:
            on_progress({"stage": "done", "percent": 100, "message": f"{label}: all {len(bundles):,} assets already downloaded."})
        return {
            "ok": True,
            "studio": key,
            "downloaded": 0,
            "skipped": len(bundles),
            "cancelled": False,
            "summary": compute_bulk_download_summary(abcache),
        }

    total_mb = sum(int(abcache.sizes.get(b, 0)) for b in missing) / (1024 * 1024)
    if on_progress:
        on_progress({
            "stage": "download",
            "percent": 4,
            "message": f"Downloading {label}: {len(missing):,} files ({total_mb:,.1f} MB)...",
        })

    res = download_bundles(
        missing,
        on_progress=on_progress,
        workers=12,
        cancel_event=cancel_event,
        skip_dead_cdn=True,
    )
    cancelled = bool(res.get("cancelled"))
    downloaded_n = int(res.get("downloaded", 0))
    if on_progress:
        if cancelled:
            on_progress({"stage": "idle", "percent": 0, "message": f"Cancelled {label} download ({downloaded_n:,} files saved)."})
        else:
            on_progress({"stage": "done", "percent": 100, "message": f"{label} offline assets ready ({downloaded_n:,} downloaded)."})

    return {
        "ok": not cancelled,
        "studio": key,
        "downloaded": downloaded_n,
        "skipped": int(res.get("skipped", 0)),
        "cancelled": cancelled,
        "summary": compute_bulk_download_summary(abcache),
    }
