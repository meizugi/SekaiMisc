"""Centralized paths and build configuration for Sekai 3DMV Desktop App."""

from __future__ import annotations

import json
import os
from pathlib import Path

APP_ROOT = Path(__file__).resolve().parents[1]
WORKSPACE_ROOT = APP_ROOT.parent

DATA_DIR = APP_ROOT / "data"
BUNDLES_DIR = DATA_DIR / "bundles"
AUDIO_DIR = DATA_DIR / "audio"
THUMBS_DIR = DATA_DIR / "thumbs"
MASTER_DIR = DATA_DIR / "master"
ABCACHE_PATH = DATA_DIR / "abcache.db"
UNITY_PROJECT_DIR = DATA_DIR / "unity_project"
RECOVERED_SCRIPTS_DIR = DATA_DIR / "recovered_scripts"
OUTPUT_DIR = APP_ROOT / "output"
CONFIG_PATH = DATA_DIR / "mv_config.json"
APP_SETTINGS_PATH = DATA_DIR / "app_settings.json"

TOOLS_DIR = APP_ROOT / "tools"
RECOVER_3DMV_DLL = TOOLS_DIR / "Recover3DMV" / "bin" / "Release" / "net10.0" / "Recover3DMV.dll"
PATCH_PROJECT_PY = TOOLS_DIR / "patch_project.py"
VGMSTREAM_CLI_EXE = TOOLS_DIR / "vgmstream" / "vgmstream-cli.exe"

# External tool locations on this machine (overridable via app_settings.json or env vars)
DEFAULT_UNITY_EXE = Path(os.environ.get("SEKAI_UNITY_EXE", r"E:\2022.3.62f2\Editor\Unity.exe"))
DEFAULT_RESEKAI_EXE = Path(
    os.environ.get(
        "SEKAI_RESEKAI_EXE",
        str(WORKSPACE_ROOT / "temp" / "resekai_build" / "ReSekai" / "src" / "ReSekai" / "bin" / "Release" / "net10.0" / "resekai.exe"),
    )
)
DEFAULT_APK_PATH = Path(
    os.environ.get(
        "SEKAI_APK_PATH",
        str(WORKSPACE_ROOT / "temp" / "com.sega.pjsekai_v7.1.1" / "merged_7.1.1.apk"),
    )
)
DEFAULT_PYTHON_EXE = WORKSPACE_ROOT / ".venv" / "Scripts" / "python.exe"

MASTER_DB_BASE_URL = "https://raw.githubusercontent.com/Sekai-World/sekai-master-db-diff/main/"

# Verified JP 7.1.1 CDN parameters (2026-12, matched to merged_7.1.1.apk)
DEFAULT_CDN_CONFIG = {
    "app_region": "jp",
    "app_platform": "android",
    "app_version": "7.1.1",
    "app_hash": "6db704c5-ef80-4920-b7a4-bbddb7478093",
    "asset_host": "cf2d2388",
    "asset_version": "7.1.0.100",
    "asset_hash": "031ee347-8f39-4d65-91c1-00a91ad08f1d",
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
    "startSec": 0.0,
    "maxDurationSec": 0.0,
    "enableSpringBones": True,
    "theme": "light",
}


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
