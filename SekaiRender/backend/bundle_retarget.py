"""Convert downloaded JP Android UnityFS AssetBundles into cached Windows x64 LZ4 bundles.

Unity StandaloneWindows64 Players reject Android AssetBundles (BuildTarget 13 / version 0.0.0)
and NVIDIA desktop OpenGLCore does not support Android ASTC compressed textures. This module
retargets each bundle once into `data/bundles_win64/` by:
  1. Decoding mobile-only Texture2D formats (ASTC / ETC / EAC / PVRTC) to lossless RGBA32.
  2. Patching UnityFS version_engine and inner SerializedFile headers to 2022.3.62f2 / Win64 (19).
  3. Repacking with LZ4 so AssetBundle.LoadFromFile() loads cleanly and quickly at runtime.
"""

from __future__ import annotations

import concurrent.futures
import json
import os
import sys
import threading
import warnings
from typing import Callable

import UnityPy
from PIL import Image
from UnityPy.enums import BuildTarget, TextureFormat

from .config import BUNDLES_DIR, DATA_DIR, UNITY_FALLBACK_VERSION

UnityPy.config.FALLBACK_UNITY_VERSION = UNITY_FALLBACK_VERSION
warnings.filterwarnings("ignore", category=UserWarning, module=r"UnityPy(\.|$)")

ProgressCallback = Callable[[dict], None]

_IS_LINUX = sys.platform.startswith("linux")
_TARGET_PLATFORM = BuildTarget.StandaloneLinux64 if _IS_LINUX else BuildTarget.StandaloneWindows64
WIN64_BUNDLES_DIR = DATA_DIR / ("bundles_linux64" if _IS_LINUX else "bundles_win64")
RETARGET_STATE_PATH = WIN64_BUNDLES_DIR / ".retarget_state.json"
RETARGET_VERSION = 4

_MOBILE_TEX_TAGS = ("ASTC", "ETC", "EAC", "PVRTC")
_POSTPROCESS_SHADOW_PREFIXES = (
    "Hidden/Sekai/V2/",
    "Hidden/SekaiRP/PostEffect/",
    "Hidden/CP/PostEffect/",
    "Hidden/Sekai/SubpixelMorphologicalAntialiasing",
    "Hidden/Sekai/Live/HeightFog",
    "Hidden/Sekai/Live/ApplyDistortion",
)
_STATE_LOCK = threading.Lock()
_BUNDLE_LOCKS_LOCK = threading.Lock()
_BUNDLE_LOCKS: dict[str, threading.Lock] = {}
_RETARGETED_SIGS: dict[str, tuple[int, int]] = {}


def _get_bundle_lock(rel: str) -> threading.Lock:
    norm = rel.replace("\\", "/").lstrip("/")
    with _BUNDLE_LOCKS_LOCK:
        lock = _BUNDLE_LOCKS.get(norm)
        if lock is None:
            lock = threading.Lock()
            _BUNDLE_LOCKS[norm] = lock
        return lock


def _is_mobile_tex_format(fmt_val: int) -> bool:
    try:
        name = TextureFormat(fmt_val).name
    except ValueError:
        return False
    return any(tag in name for tag in _MOBILE_TEX_TAGS)


def _set_rgba32_straight_mips(tex, img: Image.Image, mipmap_count: int) -> None:
    """Write RGBA32 pixels and straight-alpha mipmaps into a UnityPy Texture2D.

    Pillow's RGBA resize premultiplies RGB by alpha, turning transparent white
    pixels ([255,255,255,0] on Multiply-blended textures) into black ([0,0,0,0])
    in mip levels 1+. Resizing RGB and A independently preserves straight-alpha RGB.
    """
    rgba = img if img.mode == "RGBA" else img.convert("RGBA")
    width, height = rgba.size
    flipped = rgba.transpose(Image.Transpose.FLIP_TOP_BOTTOM)

    chunks = [flipped.tobytes("raw", "RGBA")]
    actual_mips = 1

    if mipmap_count > 1 and (width > 1 or height > 1):
        rgb = flipped.convert("RGB")
        alpha = flipped.getchannel("A")
        w, h = width, height
        for _ in range(mipmap_count - 1):
            nw = max(1, w // 2)
            nh = max(1, h // 2)
            if nw == w and nh == h:
                break
            w, h = nw, nh
            rgb = rgb.resize((w, h), Image.Resampling.BILINEAR)
            alpha = alpha.resize((w, h), Image.Resampling.BILINEAR)
            r, g, b = rgb.split()
            chunks.append(Image.merge("RGBA", (r, g, b, alpha)).tobytes("raw", "RGBA"))
            actual_mips += 1

    img_data = b"".join(chunks)
    tex.m_Width = width
    tex.m_Height = height
    if getattr(tex, "m_MipMap", None) is not None:
        tex.m_MipMap = actual_mips > 1
    if getattr(tex, "m_MipCount", None) is not None:
        tex.m_MipCount = actual_mips
    tex.image_data = img_data
    tex.m_CompleteImageSize = len(img_data)
    tex.m_TextureFormat = TextureFormat.RGBA32
    stream_data = getattr(tex, "m_StreamData", None)
    if stream_data is not None:
        stream_data.path = ""
        stream_data.offset = 0
        stream_data.size = 0


def _load_state() -> dict[str, int]:
    if RETARGET_STATE_PATH.is_file():
        try:
            raw = json.loads(RETARGET_STATE_PATH.read_text(encoding="utf-8"))
            if isinstance(raw, dict) and raw.get("_v") == RETARGET_VERSION:
                return {k: int(v) for k, v in raw.items() if k != "_v"}
        except Exception:
            pass
    return {}


def _save_state(state: dict[str, int]) -> None:
    WIN64_BUNDLES_DIR.mkdir(parents=True, exist_ok=True)
    payload: dict[str, int] = {"_v": RETARGET_VERSION}
    payload.update(state)
    tmp = RETARGET_STATE_PATH.with_name(f".retarget_state.json.tmp.{os.getpid()}")
    moved = False
    try:
        tmp.write_text(json.dumps(payload, indent=2, sort_keys=True), encoding="utf-8")
        tmp.replace(RETARGET_STATE_PATH)
        moved = True
    finally:
        if not moved:
            try:
                tmp.unlink(missing_ok=True)
            except OSError:
                pass


def _retarget_one(rel: str) -> tuple[str, int, int]:
    norm_rel = rel.replace("\\", "/").lstrip("/")
    with _get_bundle_lock(norm_rel):
        src = BUNDLES_DIR / norm_rel
        dst = WIN64_BUNDLES_DIR / norm_rel
        src_st = src.stat()
        src_size = src_st.st_size
        src_sig = (src_size, src_st.st_mtime_ns)

        if dst.is_file():
            with _STATE_LOCK:
                cached_sig = _RETARGETED_SIGS.get(str(dst))
                if cached_sig is not None:
                    already_done = cached_sig == src_sig
                else:
                    already_done = _load_state().get(norm_rel) == src_size
            if already_done:
                return norm_rel, src_size, 0

        dst.parent.mkdir(parents=True, exist_ok=True)

        with open(src, "rb") as src_f:
            env = UnityPy.load(src_f)
            bf = env.file
            transcoded = 0

            is_shader_bundle = norm_rel.startswith("shader/")
            for obj in env.objects:
                if obj.type.name == "Texture2D":
                    tex = obj.read()
                    fmt_val = int(tex.m_TextureFormat)
                    if _is_mobile_tex_format(fmt_val):
                        orig_mips = int(getattr(tex, "m_MipCount", 1) or 1)
                        img = tex.image
                        if img is None:
                            raise RuntimeError(f"Failed to decode mobile Texture2D {getattr(tex, 'm_Name', '?')} (fmt={fmt_val}) in {norm_rel}")
                        _set_rgba32_straight_mips(tex, img, max(1, orig_mips))
                        tex.save()
                        transcoded += 1
                elif is_shader_bundle and obj.type.name == "Shader":
                    sh = obj.read()
                    pf = getattr(sh, "m_ParsedForm", None)
                    nm = getattr(pf, "m_Name", "") if pf is not None else ""
                    if nm and any(nm.startswith(pref) for pref in _POSTPROCESS_SHADOW_PREFIXES):
                        pf.m_Name = "_AndroidShadow_" + nm
                        sh.save()

            if hasattr(bf, "version_engine"):
                bf.version_engine = UNITY_FALLBACK_VERSION

            for sub in bf.files.values():
                if hasattr(sub, "_m_target_platform") or hasattr(sub, "target_platform"):
                    sub.unity_version = UNITY_FALLBACK_VERSION
                    sub._m_target_platform = int(_TARGET_PLATFORM)
                    sub.target_platform = _TARGET_PLATFORM
                    if hasattr(sub, "mark_changed"):
                        sub.mark_changed()
                    else:
                        sub.is_changed = True

            packed = bf.save(packer="lz4")

        tmp = dst.with_name(f"{dst.name}.tmp.{os.getpid()}.{threading.get_ident()}")
        moved = False
        try:
            tmp.write_bytes(packed)
            tmp.replace(dst)
            moved = True
        finally:
            if not moved:
                try:
                    tmp.unlink(missing_ok=True)
                except OSError:
                    pass
        with _STATE_LOCK:
            _RETARGETED_SIGS[str(dst)] = src_sig
        return norm_rel, src_size, transcoded


def ensure_win64_bundles(
    rel_bundles: list[str],
    on_progress: ProgressCallback | None = None,
    workers: int = 8,
) -> list[str]:
    """Ensure all requested relative bundles exist in `data/bundles_win64/` and return their paths."""
    WIN64_BUNDLES_DIR.mkdir(parents=True, exist_ok=True)

    ordered_rels: list[str] = []
    seen: set[str] = set()

    def add_rel(rel: str) -> None:
        r = rel.replace("\\", "/").lstrip("/")
        if not r or r.startswith("music/long/"):
            return
        if r in seen:
            return
        if not (BUNDLES_DIR / r).is_file():
            return
        seen.add(r)
        ordered_rels.append(r)

    # Always include all local shader/* bundles first so material PPtr<Shader> names resolve cleanly
    shader_dir = BUNDLES_DIR / "shader"
    if shader_dir.is_dir():
        for f in sorted(shader_dir.iterdir()):
            if f.is_file():
                add_rel(f"shader/{f.name}")

    # Optional shared character settings
    add_rel("live_pv/model/character_settings/water_eye_preset")

    for r in rel_bundles:
        add_rel(r)

    with _STATE_LOCK:
        state = _load_state()
        todo = [
            r
            for r in ordered_rels
            if not (WIN64_BUNDLES_DIR / r).is_file() or state.get(r) != (BUNDLES_DIR / r).stat().st_size
        ]

    if todo:
        total = len(todo)
        done = 0
        if on_progress:
            on_progress({
                "stage": "sync",
                "percent": 10,
                "message": f"Preparing {total} bundle(s) for Windows GPU...",
            })
        updates: dict[str, int] = {}
        with concurrent.futures.ThreadPoolExecutor(max_workers=max(1, min(workers, total))) as pool:
            futs = {pool.submit(_retarget_one, r): r for r in todo}
            for fut in concurrent.futures.as_completed(futs):
                rel, src_size, _tex_cnt = fut.result()
                updates[rel] = src_size
                done += 1
                if on_progress and (done == total or done % 4 == 0):
                    pct = 10 + int(done * 85 / max(1, total))
                    on_progress({
                        "stage": "sync",
                        "percent": pct,
                        "message": f"Preparing bundles for Windows GPU ({done}/{total})...",
                    })
        with _STATE_LOCK:
            state = _load_state()
            state.update(updates)
            _save_state(state)

    return [str((WIN64_BUNDLES_DIR / r).resolve()) for r in ordered_rels if (WIN64_BUNDLES_DIR / r).is_file()]
