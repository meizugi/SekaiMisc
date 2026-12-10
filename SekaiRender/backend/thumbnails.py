"""On-demand local thumbnail extractor for character portraits and V2 costume icons."""

from __future__ import annotations

import concurrent.futures
import re
import threading
from typing import Any

import UnityPy
from PIL import Image, ImageOps

from .config import BUNDLES_DIR, THUMBS_DIR, UNITY_FALLBACK_VERSION
from .downloader import download_bundles, refresh_abcache_signatures

UnityPy.config.FALLBACK_UNITY_VERSION = UNITY_FALLBACK_VERSION

CHAR_BUNDLE = "character/character_select_small"
COSTUME_BUNDLE = "thumbnail/costume"
CHAR_THUMBS_DIR = THUMBS_DIR / "char"
COSTUME_THUMBS_DIR = THUMBS_DIR / "costume"
JACKET_THUMBS_DIR = THUMBS_DIR / "jacket"
EVENT_BANNER_THUMBS_DIR = THUMBS_DIR / "event_banner"
CARD_ART_THUMBS_DIR = THUMBS_DIR / "card_art"
AREA_BG_THUMBS_DIR = THUMBS_DIR / "area_bg"
VL_BANNER_THUMBS_DIR = THUMBS_DIR / "vl_banner"
MYSEKAI_FIXTURE_THUMBS_DIR = THUMBS_DIR / "mysekai_fixture"


class ThumbnailStore:
    """Lazily extracts crisp WebP character portraits and costume icons from JP CDN bundles."""

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._costume_env: Any = None
        self._costume_objs: dict[str, Any] | None = None

    def reset_costume_cache(self) -> None:
        with self._lock:
            self._costume_env = None
            self._costume_objs = None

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

    @staticmethod
    def _safe_area_bg_key(bg: str) -> str:
        return re.sub(r"[^A-Za-z0-9_.-]+", "_", bg)

    def ensure_area_bg_thumbs(self, bg_names: list[str]) -> int:
        """Download and extract clean full-bleed 384x216 WebP area location backgrounds into data/thumbs/area_bg/{safe_key}.webp.
        Supports both scenario/background names ('bg_i000113') and bundle:texture refs ('area/area25:bg')."""
        AREA_BG_THUMBS_DIR.mkdir(parents=True, exist_ok=True)
        missing = sorted({b for b in bg_names if b and not (AREA_BG_THUMBS_DIR / f"{self._safe_area_bg_key(b)}.webp").is_file()})
        if not missing:
            return 0

        def _parse_bg_ref(bg: str) -> tuple[str, str]:
            if ":" in bg:
                bundle_rel, tex_name = bg.split(":", 1)
                return bundle_rel, tex_name.lower()
            return f"scenario/background/{bg}", ""

        to_dl = sorted({
            _parse_bg_ref(b)[0]
            for b in missing
            if not (BUNDLES_DIR / _parse_bg_ref(b)[0]).is_file()
        })
        if to_dl:
            try:
                download_bundles(to_dl, workers=16)
            except Exception:
                pass

        def _extract_one(bg: str) -> int:
            out_p = AREA_BG_THUMBS_DIR / f"{self._safe_area_bg_key(bg)}.webp"
            if out_p.is_file():
                return 0
            bundle_rel, target_tex = _parse_bg_ref(bg)
            bp = BUNDLES_DIR / bundle_rel
            if not bp.is_file():
                return 0
            try:
                env = UnityPy.load(str(bp))
                chosen_img = None
                fallback_img = None
                sky_img = None
                for obj in env.objects:
                    if obj.type.name != "Texture2D":
                        continue
                    try:
                        pname = str(obj.peek_name() or "").lower()
                    except Exception:
                        pname = ""
                    if target_tex and pname and pname not in (target_tex, "sky"):
                        continue
                    tex = obj.read()
                    tname = str(tex.m_Name or "").lower()
                    img = tex.image
                    if img is None:
                        continue
                    if tname == "sky":
                        sky_img = img
                    if fallback_img is None:
                        fallback_img = img
                    if not target_tex or tname == target_tex:
                        chosen_img = img
                        if not target_tex or sky_img is not None:
                            break
                img = chosen_img or fallback_img
                if img is None:
                    return 0
                if img.mode == "RGBA" and img.getextrema()[3][0] < 255:
                    # Composite transparent sky cutout (e.g. area28:house) cleanly over the bundle's sky layer
                    base = (
                        sky_img.convert("RGBA").resize(img.size, Image.Resampling.LANCZOS)
                        if sky_img is not None
                        else Image.new("RGBA", img.size, (118, 208, 238, 255))
                    )
                    img = Image.alpha_composite(base, img).convert("RGB")
                else:
                    img = img.convert("RGB")
                fitted = ImageOps.fit(img, (384, 216), method=Image.Resampling.LANCZOS)
                tmp = out_p.with_suffix(".tmp")
                fitted.save(tmp, format="WEBP", quality=86)
                tmp.replace(out_p)
                return 1
            except Exception:
                return 0

        with concurrent.futures.ThreadPoolExecutor(max_workers=min(8, len(missing))) as pool:
            return sum(pool.map(_extract_one, missing))

    def ensure_event_banners(self, banner_assets: list[str]) -> int:
        """Download and extract wide 488x208 WebP event banners in parallel into data/thumbs/event_banner/{asset}.webp."""
        EVENT_BANNER_THUMBS_DIR.mkdir(parents=True, exist_ok=True)
        missing = sorted({a for a in banner_assets if a and not (EVENT_BANNER_THUMBS_DIR / f"{a}.webp").is_file()})
        if not missing:
            return 0

        to_dl = [f"home/banner/{a}" for a in missing if not (BUNDLES_DIR / f"home/banner/{a}").is_file()]
        if to_dl:
            try:
                download_bundles(to_dl, workers=16)
            except Exception:
                pass

        def _extract_one(asset: str) -> int:
            out_p = EVENT_BANNER_THUMBS_DIR / f"{asset}.webp"
            if out_p.is_file():
                return 0
            bp = BUNDLES_DIR / f"home/banner/{asset}"
            if not bp.is_file():
                return 0
            try:
                env = UnityPy.load(str(bp))
                for obj in env.objects:
                    if obj.type.name != "Texture2D":
                        continue
                    tex = obj.read()
                    img = tex.image
                    if img is None:
                        continue
                    tmp = out_p.with_suffix(".tmp")
                    img.convert("RGB").save(tmp, format="WEBP", quality=85, method=4)
                    tmp.replace(out_p)
                    return 1
            except Exception:
                pass
            return 0

        with concurrent.futures.ThreadPoolExecutor(max_workers=min(8, len(missing))) as pool:
            return sum(pool.map(_extract_one, missing))

    def ensure_card_arts(self, card_assets: list[str]) -> int:
        """Download and extract wide 480x270 WebP card_normal artwork in parallel into data/thumbs/card_art/{asset}.webp."""
        CARD_ART_THUMBS_DIR.mkdir(parents=True, exist_ok=True)
        missing = sorted({a for a in card_assets if a and not (CARD_ART_THUMBS_DIR / f"{a}.webp").is_file()})
        if not missing:
            return 0

        to_dl = [
            f"character/member_small/{a}"
            for a in missing
            if not (BUNDLES_DIR / f"character/member_small/{a}").is_file()
        ]
        if to_dl:
            try:
                download_bundles(to_dl, workers=16)
            except Exception:
                pass

        def _extract_one(asset: str) -> int:
            out_p = CARD_ART_THUMBS_DIR / f"{asset}.webp"
            if out_p.is_file():
                return 0
            bp = BUNDLES_DIR / f"character/member_small/{asset}"
            if not bp.is_file():
                return 0
            try:
                env = UnityPy.load(str(bp))
                chosen_img = None
                fallback_img = None
                for obj in env.objects:
                    if obj.type.name != "Texture2D":
                        continue
                    tex = obj.read()
                    name = str(tex.m_Name or "").lower()
                    img = tex.image
                    if img is None:
                        continue
                    if fallback_img is None:
                        fallback_img = img
                    if "normal" in name:
                        chosen_img = img
                        break
                img = chosen_img or fallback_img
                if img is None:
                    return 0
                resized = img.convert("RGB").resize((480, 270), Image.Resampling.LANCZOS)
                tmp = out_p.with_suffix(".tmp")
                resized.save(tmp, format="WEBP", quality=84, method=4)
                tmp.replace(out_p)
                return 1
            except Exception:
                pass
            return 0

        with concurrent.futures.ThreadPoolExecutor(max_workers=min(8, len(missing))) as pool:
            return sum(pool.map(_extract_one, missing))

    @staticmethod
    def _crop_vl_ticket_banner(img: Image.Image) -> Image.Image:
        """Trim the blank right-hand ticket tear-off stub and transparent/black outer frame from VL ticket banners."""
        w, h = img.size
        if h <= 0 or w <= 0:
            return img
        ar = w / float(h)
        # Ticket-shaped VL banners (~792x240, AR ~3.29) have ~8px transparent/rounded border padding on
        # left/top/bottom plus a blank tear-off stub past ~82.2% width; 2:1 full-art banners (~2.02) have none.
        if ar >= 2.6:
            x0_min = max(1, int(round(w * 0.026)))
            y_min = max(1, int(round(h * 0.055)))
            x0 = x0_min
            y0 = y_min
            y1 = max(y0 + 1, h - y_min)
            if img.mode in ("RGBA", "LA") or "transparency" in img.info:
                rgba = img.convert("RGBA")
                alpha = rgba.getchannel("A")
                mid_y = h // 2
                mid_x = min(w - 1, int(w * 0.45))
                lx = next((x for x in range(min(w // 6, 40)) if alpha.getpixel((x, mid_y)) >= 245), 0)
                ty = next((y for y in range(min(h // 4, 40)) if alpha.getpixel((mid_x, y)) >= 245), 0)
                by = next((h - 1 - y for y in range(h - 1, max(h - 40, h * 3 // 4), -1) if alpha.getpixel((mid_x, y)) >= 245), 0)
                x0 = max(x0_min, lx + 12)
                y0 = max(y_min, ty + 6)
                y1 = min(y1, h - max(y_min, by + 6))
            x1 = max(x0 + 1, int(round(w * 0.822)))
            y1 = max(y0 + 1, y1)
            img = img.crop((x0, y0, x1, y1))
        return img

    def ensure_vl_banners(self, items: list[dict[str, str]]) -> int:
        """Download and extract Virtual Live banner textures into data/thumbs/vl_banner/{key}.webp."""
        VL_BANNER_THUMBS_DIR.mkdir(parents=True, exist_ok=True)
        # One-time migration: re-crop older ticket banners that still had left/top/bottom black frame padding
        crop_marker = VL_BANNER_THUMBS_DIR / ".crop_v3"
        if not crop_marker.is_file():
            for old_webp in VL_BANNER_THUMBS_DIR.glob("virtual_live_select_banner_*.webp"):
                try:
                    with Image.open(old_webp) as im:
                        ow, oh = im.size
                    if oh > 0 and (ow / float(oh)) >= 2.35:
                        old_webp.unlink(missing_ok=True)
                except Exception:
                    pass
            try:
                crop_marker.write_text("v3", encoding="utf-8")
            except Exception:
                pass

        missing: list[tuple[str, str]] = []
        seen: set[str] = set()
        for it in items:
            key = str(it.get("key") or "")
            bundle = str(it.get("bundle") or "")
            if not key or not bundle or key in seen:
                continue
            seen.add(key)
            if not (VL_BANNER_THUMBS_DIR / f"{key}.webp").is_file():
                missing.append((key, bundle))
        if not missing:
            return 0

        to_dl = sorted({b for _, b in missing if not (BUNDLES_DIR / b).is_file()})
        if to_dl:
            try:
                download_bundles(to_dl, workers=12)
            except Exception:
                pass
            still_missing = [b for b in to_dl if not (BUNDLES_DIR / b).is_file()]
            if still_missing:
                try:
                    refresh_abcache_signatures()
                    download_bundles(still_missing, workers=8)
                except Exception:
                    pass

        def _extract_one(pair: tuple[str, str]) -> int:
            key, bundle = pair
            out_p = VL_BANNER_THUMBS_DIR / f"{key}.webp"
            if out_p.is_file():
                return 0
            bp = BUNDLES_DIR / bundle
            if not bp.is_file():
                return 0
            try:
                env = UnityPy.load(str(bp))
                best_img = None
                best_area = 0
                for obj in env.objects:
                    if obj.type.name != "Texture2D":
                        continue
                    tex = obj.read()
                    img = tex.image
                    if img is None:
                        continue
                    area = img.size[0] * img.size[1]
                    if area > best_area:
                        best_area = area
                        best_img = img
                if best_img is None:
                    return 0
                best_img = self._crop_vl_ticket_banner(best_img)
                w, h = best_img.size
                if w > 480:
                    nh = max(1, int(round(h * 480.0 / w)))
                    best_img = best_img.resize((480, nh), Image.Resampling.BILINEAR)
                tmp = out_p.with_suffix(".tmp")
                best_img.convert("RGB").save(tmp, format="WEBP", quality=82, method=2)
                tmp.replace(out_p)
                return 1
            except Exception:
                pass
            return 0

        with concurrent.futures.ThreadPoolExecutor(max_workers=min(12, len(missing))) as pool:
            return sum(pool.map(_extract_one, missing))

    def ensure_mysekai_fixture_thumbs(self, items: list[dict[str, str]]) -> int:
        """Download and extract MySEKAI furniture icons into data/thumbs/mysekai_fixture/{key}.webp."""
        MYSEKAI_FIXTURE_THUMBS_DIR.mkdir(parents=True, exist_ok=True)
        missing: list[tuple[str, str]] = []
        seen: set[str] = set()
        for it in items:
            key = str(it.get("key") or "")
            bundle = str(it.get("bundle") or "")
            if not key or not bundle or key in seen:
                continue
            seen.add(key)
            if not (MYSEKAI_FIXTURE_THUMBS_DIR / f"{key}.webp").is_file():
                missing.append((key, bundle))
        if not missing:
            return 0

        to_dl = sorted({b for _, b in missing if not (BUNDLES_DIR / b).is_file()})
        if to_dl:
            try:
                download_bundles(to_dl, workers=12)
            except Exception:
                pass
            still_missing = [b for b in to_dl if not (BUNDLES_DIR / b).is_file()]
            if still_missing:
                try:
                    refresh_abcache_signatures()
                    download_bundles(still_missing, workers=8)
                except Exception:
                    pass

        def _extract_one(pair: tuple[str, str]) -> int:
            key, bundle = pair
            out_p = MYSEKAI_FIXTURE_THUMBS_DIR / f"{key}.webp"
            if out_p.is_file():
                return 0
            bp = BUNDLES_DIR / bundle
            if not bp.is_file():
                return 0
            try:
                env = UnityPy.load(str(bp))
                best_img = None
                best_area = 0
                for obj in env.objects:
                    if obj.type.name != "Texture2D":
                        continue
                    tex = obj.read()
                    img = tex.image
                    if img is None:
                        continue
                    area = img.size[0] * img.size[1]
                    if area > best_area:
                        best_area = area
                        best_img = img
                if best_img is None:
                    return 0
                best_img = best_img.convert("RGBA")
                best_img.thumbnail((160, 160), Image.Resampling.LANCZOS)
                tmp = out_p.with_suffix(".tmp")
                best_img.save(tmp, format="WEBP", quality=84, method=3)
                tmp.replace(out_p)
                return 1
            except Exception:
                pass
            return 0

        with concurrent.futures.ThreadPoolExecutor(max_workers=min(12, len(missing))) as pool:
            return sum(pool.map(_extract_one, missing))


thumbnail_store = ThumbnailStore()
