"""Facade combining AbcacheIndex, MvCatalog, and lazy CostumeCatalog."""

from __future__ import annotations

import json
import os
import threading
import urllib.request
from pathlib import Path
from typing import Any

from .abcache_index import AbcacheIndex
from .config import APP_VERSION, MASTER_DB_BASE_URL, MASTER_DIR
from .costume_catalog import CostumeCatalog
from .mv_catalog import MvCatalog

MASTER_FILES = [
    "versions.json",
    "musics.json",
    "musicVocals.json",
    "musicVideoCharacters.json",
    "musicDanceMembers.json",
    "gameCharacters.json",
    "gameCharacterUnits.json",
    "outsideCharacters.json",
    "costume3ds.json",
    "costume3dModels.json",
    "costume3dModelOptionals.json",
    "costume3dModelDefaultHairs.json",
    "cardCostume3ds.json",
    "cards.json",
]

# Story Reader master DB tables (loaded lazily by Story mode so 3DMV-only startup stays lightweight)
STORY_MASTER_FILES = [
    "character2ds.json",
    "events.json",
    "eventStories.json",
    "unitStories.json",
    "specialStories.json",
    "cardEpisodes.json",
    "cards.json",
    "areas.json",
    "actionSets.json",
]

# Virtual Live / Connect Live master DB tables (loaded lazily by Virtual Live Viewer)
VL_MASTER_FILES = [
    "virtualLives.json",
    "paidVirtualLives.json",
    "streamingLiveArchives.json",
    "character3ds.json",
]

# MySEKAI Chibi & Interactive Furniture master DB tables (loaded lazily by MySEKAI Studio)
MYSEKAI_MASTER_FILES = [
    "mysekaiFixtures.json",
    "mysekaiCharacterTalkMotions.json",
    "mysekaiCharacterTalkSoloActions.json",
    "mysekaiCharacterTalkFixtureTimelines.json",
    "mysekaiCharacterTalkNoTalkMysekaiFixtureActions.json",
]


def download_master_file(fn: str, timeout: float = 30.0, cancel_event: Any = None) -> Path:
    """Atomically download and JSON-validate a single master DB file."""
    if cancel_event is not None and cancel_event.is_set():
        raise InterruptedError("Cancelled")
    MASTER_DIR.mkdir(parents=True, exist_ok=True)
    dst = MASTER_DIR / fn
    tmp = MASTER_DIR / f"{fn}.tmp.{os.getpid()}.{threading.get_ident()}"
    moved = False
    try:
        req = urllib.request.Request(
            MASTER_DB_BASE_URL + fn,
            headers={"User-Agent": f"SekaiRender/{APP_VERSION}"},
        )
        with urllib.request.urlopen(req, timeout=timeout) as resp, open(tmp, "wb") as f:
            while True:
                if cancel_event is not None and cancel_event.is_set():
                    raise InterruptedError("Cancelled")
                chunk = resp.read(256 * 1024)
                if not chunk:
                    break
                f.write(chunk)
        # Validate complete JSON before replacing the live file
        json.loads(tmp.read_text(encoding="utf-8"))
        tmp.replace(dst)
        moved = True
        return dst
    finally:
        if not moved:
            try:
                tmp.unlink(missing_ok=True)
            except OSError:
                pass


def ensure_master_db(force: bool = False, cancel_event: Any = None) -> None:
    MASTER_DIR.mkdir(parents=True, exist_ok=True)
    for fn in MASTER_FILES:
        dst = MASTER_DIR / fn
        if force or not dst.is_file() or dst.stat().st_size == 0:
            download_master_file(fn, cancel_event=cancel_event)


def ensure_story_master_db(force: bool = False, cancel_event: Any = None) -> None:
    """Ensure all Story Reader JP master JSON tables exist locally and are valid JSON."""
    MASTER_DIR.mkdir(parents=True, exist_ok=True)
    for fn in STORY_MASTER_FILES:
        dst = MASTER_DIR / fn
        if force or not dst.is_file() or dst.stat().st_size == 0:
            download_master_file(fn, cancel_event=cancel_event)


def ensure_vl_master_db(force: bool = False, cancel_event: Any = None) -> None:
    """Ensure all Virtual Live / Connect Live JP master JSON tables exist locally and are valid JSON."""
    MASTER_DIR.mkdir(parents=True, exist_ok=True)
    for fn in VL_MASTER_FILES:
        dst = MASTER_DIR / fn
        if force or not dst.is_file() or dst.stat().st_size == 0:
            download_master_file(fn, cancel_event=cancel_event)


def ensure_mysekai_master_db(force: bool = False, cancel_event: Any = None) -> None:
    """Ensure all MySEKAI Chibi & Furniture JP master JSON tables exist locally and are valid JSON."""
    MASTER_DIR.mkdir(parents=True, exist_ok=True)
    for fn in MYSEKAI_MASTER_FILES:
        dst = MASTER_DIR / fn
        if force or not dst.is_file() or dst.stat().st_size == 0:
            download_master_file(fn, cancel_event=cancel_event)


def check_catalog_update(timeout: float = 6.0) -> dict[str, Any]:
    """Compare local data/master/versions.json against GitHub sekai-master-db-diff/versions.json."""
    local_ver: dict[str, Any] = {}
    local_path = MASTER_DIR / "versions.json"
    if local_path.is_file():
        try:
            local_ver = json.loads(local_path.read_text(encoding="utf-8"))
        except Exception:
            local_ver = {}

    try:
        req = urllib.request.Request(
            MASTER_DB_BASE_URL + "versions.json",
            headers={"User-Agent": "SekaiRender/1.1"},
        )
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            remote_ver = json.loads(resp.read().decode("utf-8"))
    except Exception as exc:
        return {"ok": False, "updateAvailable": False, "error": str(exc)}

    loc_asset = str(local_ver.get("assetVersion") or "")
    loc_data = str(local_ver.get("dataVersion") or "")
    rem_asset = str(remote_ver.get("assetVersion") or "")
    rem_data = str(remote_ver.get("dataVersion") or "")
    rem_app = str(remote_ver.get("appVersion") or "")

    changed = bool((rem_asset and rem_asset != loc_asset) or (rem_data and rem_data != loc_data))
    return {
        "ok": True,
        "updateAvailable": changed,
        "localAssetVersion": loc_asset,
        "remoteAssetVersion": rem_asset,
        "localDataVersion": loc_data,
        "remoteDataVersion": rem_data,
        "remoteAppVersion": rem_app,
    }


class MasterCatalog:
    """Fast unified catalog for JP 3DMVs, characters, vocals, and lazy-loaded V2 costumes."""

    def __init__(self) -> None:
        self.abcache = AbcacheIndex()
        self.costumes = CostumeCatalog(self.abcache)
        self.mvs = MvCatalog(self.abcache, self.costumes)
        self._loaded = False

    def load(self, force_reload: bool = False) -> None:
        if self._loaded and not force_reload:
            return
        ensure_master_db(force=False)
        self.abcache.load(force_rebuild=force_reload)
        self.mvs.load()
        self.costumes.reset(self.mvs.characters)
        self._loaded = True

    @property
    def bundle_sizes(self) -> dict[str, int]:
        return self.abcache.sizes

    @property
    def characters(self) -> dict[int, dict[str, Any]]:
        return self.mvs.characters

    @property
    def musics(self) -> dict[int, dict[str, Any]]:
        return self.mvs.musics

    @property
    def vocals_by_music(self) -> dict[int, list[dict[str, Any]]]:
        return self.mvs.vocals_by_music

    @property
    def mv_list(self) -> list[dict[str, Any]]:
        return self.mvs.mv_list

    def read_mv_data(self, mv_id: str) -> dict[str, Any] | None:
        return self.mvs.read_mv_data(mv_id)

    def collect_mv_bundles(
        self,
        mv_id: str,
        slots: list[dict[str, Any]],
        vocal_bundle: str | None = None,
        enable_cutin: bool = False,
    ) -> dict[str, Any]:
        return self.mvs.collect_mv_bundles(mv_id, slots, vocal_bundle, enable_cutin=enable_cutin)

    def search_costumes(self, character_id: int, search: str = "", limit: int = 0) -> dict[str, Any]:
        return self.costumes.search_for_char(character_id, search, limit)
