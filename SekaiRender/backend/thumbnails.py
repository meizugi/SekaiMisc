"""On-demand local thumbnail extractor for character portraits and V2 costume icons."""

from __future__ import annotations

import threading
from pathlib import Path
from typing import Any

import UnityPy
from PIL import Image

from .config import BUNDLES_DIR, THUMBS_DIR, UNITY_FALLBACK_VERSION
from .downloader import download_bundles

UnityPy.config.FALLBACK_UNITY_VERSION = UNITY_FALLBACK_VERSION

CHAR_BUNDLE = "character/character_select_small"
COSTUME_BUNDLE = "thumbnail/costume"
CHAR_THUMBS_DIR = THUMBS_DIR / "char"
COSTUME_THUMBS_DIR = THUMBS_DIR / "costume"
JACKET_THUMBS_DIR = THUMBS_DIR / "jacket"


class ThumbnailStore:
    """Lazily extracts crisp WebP character portraits and costume icons from JP CDN bundles."""

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._costume_env: Any = None
        self._costume_objs: dict[str, Any] | None = None

    def ensure_char_thumbs(self) -> int:
        """Extract all 26 official character bust portraits into data/thumbs/char/{cid}.webp."""
        CHAR_THUMBS_DIR.mkdir(parents=True, exist_ok=True)
        existing = sum(1 for cid in range(1, 27) if (CHAR_THUMBS_DIR / f"{cid}.webp").is_file())
        if existing >= 26:
            return existing

        with self._lock:
            bundle_path = BUNDLES_DIR / CHAR_BUNDLE
            if not bundle_path.is_file():
                try:
                    download_bundles([CHAR_BUNDLE], workers=2)
                except Exception:
                    return existing
            if not bundle_path.is_file():
                return existing

            env = UnityPy.load(str(bundle_path))
            written = 0
            for obj in env.objects:
                if obj.type.name != "Texture2D":
                    continue
                tex = obj.read()
                name = str(tex.m_Name or "")
                if not name.startswith("chr_tl_"):
                    continue
                cid_str = name[len("chr_tl_") :]
                if not cid_str.isdigit():
                    continue
                out_p = CHAR_THUMBS_DIR / f"{int(cid_str)}.webp"
                if out_p.is_file():
                    written += 1
                    continue
                img = tex.image
                w, h = img.size
                side = min(w, h)
                crop = img.crop((0, 0, side, side)).resize((128, 128), Image.Resampling.LANCZOS)
                tmp = out_p.with_suffix(".tmp")
                crop.save(tmp, format="WEBP", quality=88)
                tmp.replace(out_p)
                written += 1
            return written

    def _load_costume_index(self) -> dict[str, Any]:
        if self._costume_objs is not None:
            return self._costume_objs
        bundle_path = BUNDLES_DIR / COSTUME_BUNDLE
        if not bundle_path.is_file():
            try:
                download_bundles([COSTUME_BUNDLE], workers=4)
            except Exception:
                return {}
        if not bundle_path.is_file():
            return {}

        env = UnityPy.load(str(bundle_path))
        index: dict[str, Any] = {}
        for obj in env.objects:
            if obj.type.name == "Texture2D":
                # Peek m_Name cheaply without decoding pixel buffers
                try:
                    name = obj.peek_name()
                except Exception:
                    name = obj.read().m_Name
                if name:
                    index[str(name)] = obj
        self._costume_env = env
        self._costume_objs = index
        return index

    def ensure_costume_thumbs(self, names: list[str]) -> int:
        """Extract only the requested costume/hair/head thumbnails not already cached on disk."""
        COSTUME_THUMBS_DIR.mkdir(parents=True, exist_ok=True)
        missing = sorted({n for n in names if n and not (COSTUME_THUMBS_DIR / f"{n}.webp").is_file()})
        if not missing:
            return 0

        with self._lock:
            still_missing = [n for n in missing if not (COSTUME_THUMBS_DIR / f"{n}.webp").is_file()]
            if not still_missing:
                return 0
            index = self._load_costume_index()
            if not index:
                return 0

            written = 0
            for name in still_missing:
                obj = index.get(name)
                if obj is None:
                    continue
                try:
                    tex = obj.read()
                    img = tex.image
                    out_p = COSTUME_THUMBS_DIR / f"{name}.webp"
                    tmp = out_p.with_suffix(".tmp")
                    img.save(tmp, format="WEBP", quality=88)
                    tmp.replace(out_p)
                    written += 1
                except Exception:
                    continue
            return written

    def ensure_jacket_thumbs(self, jacket_assets: list[str]) -> int:
        """Download and extract 200x200 WebP song jacket thumbnails into data/thumbs/jacket/{asset}.webp."""
        JACKET_THUMBS_DIR.mkdir(parents=True, exist_ok=True)
        missing = sorted({a for a in jacket_assets if a and not (JACKET_THUMBS_DIR / f"{a}.webp").is_file()})
        if not missing:
            return 0

        to_dl = [f"music/jacket/{a}" for a in missing if not (BUNDLES_DIR / f"music/jacket/{a}").is_file()]
        if to_dl:
            try:
                download_bundles(to_dl, workers=8)
            except Exception:
                pass

        written = 0
        for asset in missing:
            out_p = JACKET_THUMBS_DIR / f"{asset}.webp"
            if out_p.is_file():
                continue
            bp = BUNDLES_DIR / f"music/jacket/{asset}"
            if not bp.is_file():
                continue
            try:
                env = UnityPy.load(str(bp))
                for obj in env.objects:
                    if obj.type.name != "Texture2D":
                        continue
                    tex = obj.read()
                    img = tex.image
                    if img is None:
                        continue
                    resized = img.convert("RGB").resize((200, 200), Image.Resampling.LANCZOS)
                    tmp = out_p.with_suffix(".tmp")
                    resized.save(tmp, format="WEBP", quality=86)
                    tmp.replace(out_p)
                    written += 1
                    break
            except Exception:
                continue
        return written


thumbnail_store = ThumbnailStore()
