"""Centralized paths and build configuration for SekaiRender Desktop App."""

from __future__ import annotations

import json
import os
import shutil
import sys
from pathlib import Path

IS_FROZEN = bool(getattr(sys, "frozen", False))
APP_VERSION = "1.6.10"
GITHUB_RELEASES_API = "https://api.github.com/repos/meizugi/SekaiMisc/releases/latest"
APP_ROOT = Path(sys.executable).resolve().parent if IS_FROZEN else Path(__file__).resolve().parents[1]
WORKSPACE_ROOT = APP_ROOT.parent
UI_DIR = (
    (APP_ROOT / "ui")
    if (APP_ROOT / "ui" / "index.html").is_file()
    else (Path(getattr(sys, "_MEIPASS", APP_ROOT)) / "ui")
)

def _is_dir_writable(path: Path) -> bool:
    try:
        path.mkdir(parents=True, exist_ok=True)
        probe = path / f".write_probe_{os.getpid()}"
        probe.write_bytes(b"ok")
        probe.unlink(missing_ok=True)
        return True
    except OSError:
        return False


def _resolve_runtime_roots() -> tuple[Path, Path]:
    """Use APP_ROOT/data and APP_ROOT/output when writable (portable or per-user install),
    falling back to %LocalAppData%/SekaiRender (Windows) or $XDG_DATA_HOME/SekaiRender (Linux)."""
    if IS_FROZEN and not _is_dir_writable(APP_ROOT / "data"):
        if os.name == "nt":
            base = Path(os.environ.get("LOCALAPPDATA") or (Path.home() / "AppData" / "Local")) / "SekaiRender"
        else:
            xdg = os.environ.get("XDG_DATA_HOME") or str(Path.home() / ".local" / "share")
            base = Path(xdg) / "SekaiRender"
        return base / "data", base / "output"
    return APP_ROOT / "data", APP_ROOT / "output"


BUNDLED_DATA_DIR = APP_ROOT / "data"
DATA_DIR, OUTPUT_DIR = _resolve_runtime_roots()
BUNDLES_DIR = DATA_DIR / "bundles"
AUDIO_DIR = DATA_DIR / "audio"
THUMBS_DIR = DATA_DIR / "thumbs"
MASTER_DIR = DATA_DIR / "master"
ABCACHE_PATH = DATA_DIR / "abcache.db"
UNITY_PROJECT_DIR = DATA_DIR / "unity_project"
RECOVERED_SCRIPTS_DIR = DATA_DIR / "recovered_scripts"
CONFIG_PATH = DATA_DIR / "mv_config.json"
APP_SETTINGS_PATH = DATA_DIR / "app_settings.json"

TOOLS_DIR = APP_ROOT / "tools"
RECOVER_3DMV_DLL = TOOLS_DIR / "Recover3DMV" / "bin" / "Release" / "net10.0" / "Recover3DMV.dll"
PATCH_PROJECT_PY = TOOLS_DIR / "patch_project.py"
VGMSTREAM_CLI_EXE = TOOLS_DIR / "vgmstream" / ("vgmstream-cli.exe" if os.name == "nt" else "vgmstream-cli")


def find_vgmstream_cli() -> Path | None:
    """Locate bundled vgmstream-cli first, falling back to SEKAI_VGMSTREAM_CLI or PATH."""
    env_p = os.environ.get("SEKAI_VGMSTREAM_CLI")
    if env_p and Path(env_p).is_file():
        return Path(env_p).resolve()
    if VGMSTREAM_CLI_EXE.is_file():
        return VGMSTREAM_CLI_EXE.resolve()
    found = shutil.which("vgmstream-cli")
    return Path(found).resolve() if found else None


def find_standalone_player() -> Path | None:
    """Locate the compiled standalone Unity Player (SekaiMvPlayer.exe on Windows, SekaiMvPlayer.x86_64 on Linux)."""
    candidates: list[Path] = []
    env_p = os.environ.get("SEKAI_PLAYER_EXE")
    if env_p:
        candidates.append(Path(env_p))
    if os.name == "nt":
        candidates.extend([
            APP_ROOT / "player" / "SekaiMvPlayer.exe",
            APP_ROOT / "dist" / "player" / "SekaiMvPlayer.exe",
            APP_ROOT / "SekaiMvPlayer.exe",
        ])
    else:
        candidates.extend([
            APP_ROOT / "player" / "SekaiMvPlayer.x86_64",
            APP_ROOT / "dist" / "player_linux" / "SekaiMvPlayer.x86_64",
            APP_ROOT / "dist" / "player" / "SekaiMvPlayer.x86_64",
            APP_ROOT / "SekaiMvPlayer.x86_64",
        ])
    for c in candidates:
        if c.is_file():
            return c.resolve()
    return None


def use_standalone_player() -> bool:
    return find_standalone_player() is not None


def find_ffmpeg_exe() -> str:
    """Locate bundled portable ffmpeg first, falling back to PATH."""
    env_p = os.environ.get("SEKAI_FFMPEG_EXE")
    if env_p and Path(env_p).is_file():
        return str(Path(env_p).resolve())
    exe_name = "ffmpeg.exe" if os.name == "nt" else "ffmpeg"
    for c in (
        APP_ROOT / "tools" / "ffmpeg" / exe_name,
        APP_ROOT / exe_name,
    ):
        if c.is_file():
            return str(c.resolve())
    found = shutil.which("ffmpeg")
    return found or "ffmpeg"

def _discover_unity_exe() -> Path:
    env_val = (os.environ.get("SEKAI_UNITY_EXE") or "").strip()
    if env_val:
        return Path(env_val)
    if os.name == "nt":
        candidates = [
            Path(r"C:\Program Files\Unity\Hub\Editor\2022.3.62f2\Editor\Unity.exe"),
            Path(r"E:\2022.3.62f2\Editor\Unity.exe"),
        ]
        for c in candidates:
            if c.is_file():
                return c
    found = shutil.which("Unity")
    if found:
        return Path(found)
    return Path("Unity.exe" if os.name == "nt" else "unity-editor")


# External tool locations (overridable via app_settings.json or env vars)
DEFAULT_UNITY_EXE = _discover_unity_exe()
DEFAULT_RESEKAI_EXE = Path(
    os.environ.get(
        "SEKAI_RESEKAI_EXE",
        str(WORKSPACE_ROOT / "temp" / "resekai_build" / "ReSekai" / "src" / "ReSekai" / "bin" / "Release" / "net10.0" / "resekai.exe"),
    )
)
DEFAULT_APK_PATH = Path(
    os.environ.get(
        "SEKAI_APK_PATH",
        str(WORKSPACE_ROOT / "temp" / "pjsekai.apk"),
    )
)
DEFAULT_PYTHON_EXE = WORKSPACE_ROOT / ".venv" / "Scripts" / "python.exe"

MASTER_DB_BASE_URL = "https://raw.githubusercontent.com/Sekai-World/sekai-master-db-diff/main/"

# Verified JP 7.2.0 CDN parameters (2026-12-30, verified live against production versions.json & sssekai abcache)
DEFAULT_CDN_CONFIG = {
    "app_region": "jp",
    "app_platform": "android",
    "app_version": "7.2.0",
    "app_hash": "26c5fc54-a5bf-4a00-9f1b-f1bf93275465",
    "asset_host": "cf2d2388",
    "asset_version": "7.2.0.50",
    "asset_hash": "e370763c-8b19-4373-b124-a3f6d99fa924",
}

UNITY_FALLBACK_VERSION = "2022.3.62f2"

UNIT_COLORS = {
    "light_sound": "#4455dd",
    "idol": "#88dd44",
    "street": "#ee1166",
    "theme_park": "#ff9900",
    "school_refusal": "#884499",
    "piapro": "#33ccbb",
}

UNIT_LABELS = {
    "light_sound": "Leo/need",
    "idol": "MORE MORE JUMP!",
    "street": "Vivid BAD SQUAD",
    "theme_park": "Wonderlands×Showtime",
    "school_refusal": "25-ji, Nightcord de.",
    "piapro": "VIRTUAL SINGER",
}


def ensure_dirs() -> None:
    for d in (DATA_DIR, BUNDLES_DIR, AUDIO_DIR, THUMBS_DIR, MASTER_DIR, OUTPUT_DIR):
        d.mkdir(parents=True, exist_ok=True)
    # If running from a read-only install folder (e.g. Program Files), seed initial catalog/shaders/gacha once
    if DATA_DIR != BUNDLED_DATA_DIR and BUNDLED_DATA_DIR.is_dir():
        for fname in ("abcache.db", "abcache_slim.msgpack", "costumes_index.msgpack"):
            src = BUNDLED_DATA_DIR / fname
            dst = DATA_DIR / fname
            if src.is_file() and not dst.is_file():
                shutil.copy2(src, dst)
        for sub in (
            "master",
            "bundles/shader",
            "bundles/live_pv/sp/gacha",
            "bundles/live_pv/model/characterv2/face/common",
            "bundles/live_pv/model/character_settings/water_eye_preset",
            "thumbs/char",
            "thumbs/jacket",
        ):
            src_d = BUNDLED_DATA_DIR / sub
            dst_d = DATA_DIR / sub
            if src_d.is_dir() and (not dst_d.is_dir() or not any(dst_d.iterdir())):
                dst_d.parent.mkdir(parents=True, exist_ok=True)
                shutil.copytree(src_d, dst_d, dirs_exist_ok=True)
        for frel in ("bundles/gacha/sound/se/se_gacha", "bundles/sound/menu/menu_bgm/gacha_3rd"):
            src_f = BUNDLED_DATA_DIR / frel
            dst_f = DATA_DIR / frel
            if src_f.is_file() and not dst_f.is_file():
                dst_f.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(src_f, dst_f)


def get_body_type(figure: str, breast_size: str) -> str:
    """Convert gameCharacters.json figure + breastSize into V2 bundle bodyType."""
    fig = (figure or "ladies").lower()
    if fig in ("mens", "boys"):
        return fig
    bs = (breast_size or "m").lower()
    if bs in ("ss", "s", "m", "l"):
        return f"ladies_{bs}"
    return "ladies_m"


DEFAULT_EXPORT_SETTINGS = {
    "resolution": "1920x1080",
    "fps": 60,
    "crf": 18,
    "videoEncoder": "nv12_auto",
    "startSec": 0.0,
    "maxDurationSec": 0.0,
    "enableSpringBones": True,
    "enableDof": True,
    "trimSilentIntro": True,
    "syncInsertCharacters": True,
    "theme": "light",
}


def _normalize_video_encoder(val: str) -> str:
    v = (val or "").strip().lower()
    if v in ("", "auto", "nv12", "nv12_auto"):
        return "nv12_auto"
    if v in ("nv12_x264", "c_x264"):
        return "nv12_x264"
    if v in ("libx264", "legacy_x264", "rgba", "rgba_x264"):
        return "libx264"
    return "nv12_auto"


def load_app_settings() -> dict:
    """Load persisted desktop UI & export preferences from data/app_settings.json."""
    cfg = dict(DEFAULT_EXPORT_SETTINGS)
    if APP_SETTINGS_PATH.is_file():
        try:
            raw = json.loads(APP_SETTINGS_PATH.read_text(encoding="utf-8"))
            if isinstance(raw, dict):
                for k in DEFAULT_EXPORT_SETTINGS:
                    if k in raw and raw[k] is not None:
                        cfg[k] = raw[k]
                cfg["videoEncoder"] = _normalize_video_encoder(str(cfg.get("videoEncoder") or ""))
        except Exception:
            pass
    return cfg


def save_app_settings(updates: dict) -> dict:
    """Merge and persist UI/export preferences without clobbering CDN overrides in app_settings.json."""
    ensure_dirs()
    existing: dict = {}
    if APP_SETTINGS_PATH.is_file():
        try:
            raw = json.loads(APP_SETTINGS_PATH.read_text(encoding="utf-8"))
            if isinstance(raw, dict):
                existing = raw
        except Exception:
            pass
    for k in DEFAULT_EXPORT_SETTINGS:
        if k in updates and updates[k] is not None:
            existing[k] = updates[k]
    APP_SETTINGS_PATH.write_text(json.dumps(existing, indent=2, ensure_ascii=False), encoding="utf-8")
    return load_app_settings()


def load_cdn_config() -> dict[str, str]:
    cfg = dict(DEFAULT_CDN_CONFIG)
    vpath = MASTER_DIR / "versions.json"
    if vpath.is_file():
        try:
            v = json.loads(vpath.read_text(encoding="utf-8"))
            if v.get("appVersion"):
                cfg["app_version"] = v["appVersion"]
            if v.get("appHash"):
                cfg["app_hash"] = v["appHash"]
            if v.get("assetVersion"):
                cfg["asset_version"] = v["assetVersion"]
            if v.get("assetHash"):
                cfg["asset_hash"] = v["assetHash"]
        except Exception:
            pass
    if APP_SETTINGS_PATH.is_file():
        try:
            s = json.loads(APP_SETTINGS_PATH.read_text(encoding="utf-8"))
            for k in cfg:
                if s.get(k):
                    cfg[k] = s[k]
        except Exception:
            pass
    return cfg
