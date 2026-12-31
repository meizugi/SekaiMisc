"""Fast abcache.db reader with a slim msgpack disk cache and O(1) local bundle scanning."""

from __future__ import annotations

import os
from pathlib import Path
from typing import Any

import msgpack

from .config import ABCACHE_PATH, BUNDLES_DIR, DATA_DIR

CACHE_MAGIC = b"SSSKCACHE"
SLIM_CACHE_PATH = DATA_DIR / "abcache_slim.msgpack"
SLIM_CACHE_VERSION = 15

# Root prefixes needed by 3DMV, Gacha, Story Reader, Costume Viewer, Virtual Live Viewer, and MySEKAI Chibi Studio
RELEVANT_PREFIXES = (
    "live_pv/",
    "music/",
    "shader/",
    "gacha/",
    "sound/menu/",
    "scenario/",
    "live2d/",
    "event_story/",
    "unit_story/",
    "sound/scenario/",
    "sound/card_scenario/",
    "sound/actionset/",
    "character/scenario_data",
    "character/character_select_small",
    "character/member/",
    "character/member_small/",
    "character/motion/costume_setting/",
    "thumbnail/costume",
    "home/banner/",
    "character_archive/",
    "area/area25",
    "area/area28",
    "virtual_live/",
    "paid_virtual_live/",
    "streaming_live/",
    "model3d/model/stage_object/",
    "mysekai/character/",
    "mysekai/character_motion",
    "mysekai/character_alone_action",
    "mysekai/character_settings",
    "mysekai/fixture/",
    "mysekai/fixture_timeline/",
    "mysekai/thumbnail/fixture/",
    "mysekai/effect/fixture/",
    "mysekai/effect/emoticon/",
    "mysekai/sound/se/fixture/",
    "mysekai/site/field/home",
    "mysekai/site/field/my_room_asset/skin/ext0001",
)


def scan_local_bundles(root: Path = BUNDLES_DIR) -> set[str]:
    """Scan data/bundles once into a set of POSIX relative paths (avoids 50k+ stat() calls)."""
    found: set[str] = set()
    if not root.is_dir():
        return found
    root_str = str(root)
    prefix_len = len(root_str) + 1
    for dirpath, _dirnames, filenames in os.walk(root_str):
        if not filenames:
            continue
        rel_dir = dirpath[prefix_len:].replace("\\", "/") if len(dirpath) > len(root_str) else ""
        if rel_dir:
            for fn in filenames:
                found.add(f"{rel_dir}/{fn}")
        else:
            for fn in filenames:
                found.add(fn)
    return found


class AbcacheIndex:
    """Lightweight index of bundle sizes and dependencies built directly from raw msgpack."""

    def __init__(self) -> None:
        self.sizes: dict[str, int] = {}
        self.deps: dict[str, list[str]] = {}
        self.total_count: int = 0
        self.source_sig: tuple[int, int] = (0, 0)

    def load(self, force_rebuild: bool = False) -> None:
        self.sizes.clear()
        self.deps.clear()
        self.total_count = 0
        if not ABCACHE_PATH.is_file():
            self.source_sig = (0, 0)
            return

        st = ABCACHE_PATH.stat()
        sig = (st.st_size, st.st_mtime_ns)
        self.source_sig = sig

        if not force_rebuild and self._try_load_slim(sig):
            return

        self._parse_raw_abcache()
        self._write_slim(sig)

    def _try_load_slim(self, sig: tuple[int, int]) -> bool:
        if not SLIM_CACHE_PATH.is_file():
            return False
        try:
            payload = msgpack.unpackb(SLIM_CACHE_PATH.read_bytes(), raw=False, strict_map_key=False)
            if (
                isinstance(payload, dict)
                and payload.get("v") == SLIM_CACHE_VERSION
                and tuple(payload.get("sig", ())) == sig
            ):
                self.sizes = payload["sizes"]
                self.deps = payload["deps"]
                self.total_count = int(payload.get("total", len(self.sizes)))
                return True
        except Exception:
            pass
        return False

    def _parse_raw_abcache(self) -> None:
        raw = ABCACHE_PATH.read_bytes()
        if not raw.startswith(CACHE_MAGIC) or len(raw) <= len(CACHE_MAGIC) + 1:
            raise ValueError(f"Unsupported abcache.db format at {ABCACHE_PATH}")
        data: dict[str, Any] = msgpack.unpackb(raw[len(CACHE_MAGIC) + 1 :], raw=False, strict_map_key=False)
        idx = data.get("sekai_abcache_index") or {}
        bundles: dict[str, dict[str, Any]] = idx.get("bundles") or {}
        self.total_count = len(bundles)

        sizes = self.sizes
        deps = self.deps
        queue = [name for name in bundles if name.startswith(RELEVANT_PREFIXES)]
        while queue:
            name = queue.pop()
            if name in sizes:
                continue
            entry = bundles.get(name)
            if not entry:
                continue
            sizes[name] = int(entry.get("fileSize") or 0)
            d = entry.get("dependencies")
            if d:
                d_list = list(d)
                deps[name] = d_list
                for dep in d_list:
                    if dep not in sizes and dep in bundles:
                        queue.append(dep)

    def _write_slim(self, sig: tuple[int, int]) -> None:
        try:
            SLIM_CACHE_PATH.parent.mkdir(parents=True, exist_ok=True)
            blob = msgpack.packb(
                {
                    "v": SLIM_CACHE_VERSION,
                    "sig": list(sig),
                    "total": self.total_count,
                    "sizes": self.sizes,
                    "deps": self.deps,
                },
                use_bin_type=True,
            )
            tmp = SLIM_CACHE_PATH.with_suffix(".tmp")
            tmp.write_bytes(blob)
            tmp.replace(SLIM_CACHE_PATH)
        except Exception:
            pass

    def expand_dependencies(self, root_bundles: list[str]) -> list[str]:
        """Recursively expand bundle dependencies and return sorted deduplicated list."""
        seen: set[str] = set()
        sizes = self.sizes
        deps = self.deps
        queue = [b for b in root_bundles if b and b in sizes]
        while queue:
            cur = queue.pop()
            if cur in seen:
                continue
            seen.add(cur)
            for dep in deps.get(cur, ()):
                if dep in sizes and dep not in seen:
                    queue.append(dep)
        return sorted(seen)
