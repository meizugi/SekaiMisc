"""JS-callable DesktopApi bridge exposed to pywebview and the local preview server."""

from __future__ import annotations

import json
import os
import threading
import webbrowser
from typing import Any

from .bundle_retarget import ensure_win64_bundles
from .bulk_downloader import (
    compute_bulk_download_summary,
    download_studio_assets as _download_studio_assets,
)
from .config import (
    ABCACHE_PATH,
    APP_VERSION,
    BUNDLES_DIR,
    OUTPUT_DIR,
    THUMBS_DIR,
    UNITY_PROJECT_DIR,
    ensure_dirs,
    load_app_settings,
    load_cdn_config,
    save_app_settings,
    use_standalone_player,
)
from .costume_viewer import CostumeViewerController
from .downloader import download_bundles, refresh_abcache
from .gacha_audio import GACHA_AUDIO_BUNDLES, ensure_gacha_audio_wav
from .master_db import (
    MasterCatalog,
    check_catalog_update,
    ensure_master_db,
    ensure_mysekai_master_db,
    ensure_story_master_db,
    ensure_vl_master_db,
)
from .mv_catalog import BASE_SHADER_BUNDLES, resolve_music_id
from .mysekai_catalog import MysekaiCatalog
from .mysekai_viewer import MysekaiViewerController
from .presets import (
    clear_local_cache,
    compute_disk_stats,
    delete_preset,
    delete_render_file,
    list_presets,
    list_renders,
    open_output_folder,
    open_render_file,
    save_preset,
)
from .preflight import run_preflight
from .project_sync import get_unsynced_bundles, sync_bundles_to_unity
from .runner import UnityRunner, write_gacha_config, write_mv_config
from .story_catalog import StoryCatalog
from .story_launcher import run_story_session
from .thumbnails import thumbnail_store
from .updater import check_app_update, download_and_stage_update
from .vl_catalog import VirtualLiveCatalog
from .vl_launcher import launch_virtual_live

GACHA_UNITY_BUNDLES = [
    "live_pv/sp/gacha/main",
    "live_pv/sp/gacha/effect",
    "live_pv/sp/gacha/model/character",
    "live_pv/sp/gacha/model/stage",
    "live_pv/sp/gacha/signal",
    "live_pv/sp/gacha/timeline",
]


class DesktopApi:
    """Thread-safe API bridge for the SekaiRender frontend (3DMV + Gacha)."""

    def __init__(self, preflight_report: dict[str, Any] | None = None) -> None:
        ensure_dirs()
        self.catalog = MasterCatalog()
        self.story_catalog = StoryCatalog(self.catalog.abcache)
        self.vl_catalog = VirtualLiveCatalog(self.catalog.abcache, self.catalog)
        self.mysekai_catalog = MysekaiCatalog(self.catalog.abcache, self.catalog)
        self.costume_viewer = CostumeViewerController(self.catalog)
        self.mysekai_viewer = MysekaiViewerController(self.mysekai_catalog)
        self.runner = UnityRunner()
        self._story_procs: list[Any] = []
        self._vl_procs: list[Any] = []
        self._preflight: dict[str, Any] | None = preflight_report
        self._window: Any = None
        self._busy = False
        self._lock = threading.Lock()
        self._cancel_event = threading.Event()
        self._last_progress: dict[str, Any] = {"stage": "idle", "percent": 0, "message": "Ready"}

    def attach_window(self, window: Any) -> None:
        self._window = window
        self.costume_viewer.attach_window(window)
        self.mysekai_viewer.attach_window(window)

    def _emit_progress(self, payload: dict[str, Any]) -> None:
        self._last_progress = dict(payload)
        if self._window is not None:
            try:
                js = f"window.__onProgress && window.__onProgress({json.dumps(payload, ensure_ascii=False)});"
                self._window.evaluate_js(js)
            except Exception:
                pass

    def _enrich_slots(self, slots: list[dict[str, Any]]) -> list[dict[str, Any]]:
        enriched: list[dict[str, Any]] = []
        for s in slots:
            copy = dict(s)
            ch = self.catalog.characters.get(int(copy["characterId"]), {})
            copy["bodyType"] = ch.get("bodyType", "ladies_m")
            copy["heightCm"] = float(ch.get("height", 158.0))
            copy["isMale"] = ch.get("figure") in ("mens", "boys")
            copy["skinColor"] = ch.get("skinColor", "#fff5e8")
            copy["skinShadow1"] = ch.get("skinShadow1", "#f4b6cd")
            copy["skinShadow2"] = ch.get("skinShadow2", "#e982a5")
            enriched.append(copy)
        return enriched

    def save_settings(self, updates: dict[str, Any]) -> dict[str, Any]:
        return {"ok": True, "settings": save_app_settings(updates or {})}

    def init_app(self) -> dict[str, Any]:
        self.catalog.load()
        thumbnail_store.ensure_char_thumbs()
        # Resolve exact default & BNW body thumbs from costume index if already cached, else fallback pattern
        chars_out = []
        for ch in self.catalog.characters.values():
            copy = dict(ch)
            cid = copy["id"]
            if self.catalog.costumes._loaded:
                copy["defaultBodyThumb"] = self.catalog.costumes.resolve_thumb(cid, "body", copy["defaultBody"]) or copy["defaultBodyThumb"]
                copy["bnwBodyThumb"] = self.catalog.costumes.resolve_thumb(cid, "body", copy["bnwBody"]) or copy["bnwBodyThumb"]
                copy["defaultFaceThumb"] = self.catalog.costumes.resolve_thumb(cid, "hair", copy["defaultFace"]) or copy["defaultFaceThumb"]
            chars_out.append(copy)
        disk = compute_disk_stats()
        cfg = load_cdn_config()
        preflight = self._preflight if self._preflight is not None else run_preflight()
        self._preflight = preflight
        return {
            "ok": True,
            "appVersion": APP_VERSION,
            "preflight": {
                "ok": bool(preflight.get("ok")),
                "opengl": (preflight.get("opengl") or {}).get("detail", ""),
                "webview2": (preflight.get("webview2") or {}).get("detail", ""),
                "warnings": list(preflight.get("warnings") or []),
            },
            "mvs": self.catalog.mv_list,
            "characters": chars_out,
            "settings": load_app_settings(),
            "thumbsBaseUrl": THUMBS_DIR.as_uri(),
            "unityReady": use_standalone_player() or (UNITY_PROJECT_DIR / "Assets" / "MvViewer.cs").is_file(),
            "abcacheReady": ABCACHE_PATH.is_file(),
            "cdnVersion": f"{cfg['app_region'].upper()} {cfg['app_version']} ({cfg['asset_version']})",
            "totalCatalogBundles": self.catalog.abcache.total_count,
            "downloadedBundleCount": disk["downloadedBundleCount"],
            "downloadedBytes": disk["downloadedBytes"],
            "decodedAudioBytes": disk["decodedAudioBytes"],
            "clearableBytes": disk["clearableBytes"],
            "clearableFileCount": disk["clearableFileCount"],
            "outputDir": str(OUTPUT_DIR),
            "renders": list_renders(),
            "presets": list_presets(),
        }

    def get_mv_details(self, mv_id: str) -> dict[str, Any]:
        self.catalog.load()
        mv_bundle = f"live_pv/mv_data/{mv_id}"
        if not (BUNDLES_DIR / mv_bundle).is_file() and mv_bundle in self.catalog.bundle_sizes:
            self._emit_progress({"stage": "mv_data", "percent": 30, "message": f"Fetching mv_data/{mv_id}..."})
            download_bundles([mv_bundle], on_progress=self._emit_progress, workers=4)
            self._emit_progress({"stage": "idle", "percent": 100, "message": "Loaded MV metadata."})

        mv_data = self.catalog.read_mv_data(mv_id)
        if mv_data is None:
            return {"ok": False, "error": f"Could not load mv_data/{mv_id}"}

        mv_data["slots"] = self._enrich_slots(mv_data["slots"])
        slot_thumbs = []
        for s in mv_data["slots"]:
            for k in ("bodyThumb", "faceThumb", "headThumb"):
                if s.get(k):
                    slot_thumbs.append(s[k])
        thumbnail_store.ensure_costume_thumbs(slot_thumbs)

        music_id = resolve_music_id(mv_id)
        m = self.catalog.musics.get(music_id, {})
        vocals = self.catalog.vocals_by_music.get(music_id, [])
        for v in vocals:
            v["downloaded"] = (BUNDLES_DIR / v["bundle"]).is_file()

        default_vocal = next((v["assetbundleName"] for v in vocals if v["type"] == "sekai"), "")
        if not default_vocal and vocals:
            default_vocal = vocals[0]["assetbundleName"]

        has_cutin = bool(mv_data.get("cutInChildIds")) and f"live_pv/timeline/{mv_id}/cutin" in self.catalog.bundle_sizes
        is_solo_vl = len(mv_id) == 6 and mv_id.startswith("3") and mv_id.isdigit()
        if is_solo_vl:
            base_cand = mv_id[1:5]
            base_mv_id = base_cand if f"live_pv/mv_data/{base_cand}" in self.catalog.bundle_sizes else mv_id
            solo_vl_mv_id = mv_id
        else:
            base_mv_id = mv_id
            solo_cand = f"3{mv_id}0"
            solo_vl_mv_id = solo_cand if f"live_pv/mv_data/{solo_cand}" in self.catalog.bundle_sizes else ""

        return {
            "ok": True,
            "mvId": mv_id,
            "baseMvId": base_mv_id,
            "soloVlMvId": solo_vl_mv_id,
            "isSoloVl": is_solo_vl,
            "title": m.get("title") or f"MV {mv_id}",
            "composer": m.get("composer") or "",
            "fillerSec": float(m.get("fillerSec", 0.0) or 0.0),
            "durationEst": float(m.get("secForMusicScoreMaker", 120.0) or 120.0),
            "jacketAsset": m.get("assetbundleName") or "",
            "hasCutIn": has_cutin,
            "mvData": mv_data,
            "vocals": vocals,
            "defaultVocal": default_vocal,
        }

    def get_char_costumes(self, character_id: int, search: str = "", limit: int = 0) -> dict[str, Any]:
        self.catalog.load()
        res = self.catalog.search_costumes(character_id, search, limit)
        # Pre-warm first 60 unique base costumes per tab so the initial grouped view renders immediately
        thumbs: list[str] = []
        for tab in ("body", "head", "hair"):
            seen_assets: set[str] = set()
            for it in res.get(tab, ()):
                t = it.get("thumb")
                if not t:
                    continue
                ab = it.get("groupKey") or it.get("assetName") or t
                if ab in seen_assets:
                    continue
                seen_assets.add(ab)
                thumbs.append(t)
                if len(seen_assets) >= 60:
                    break
        thumbnail_store.ensure_costume_thumbs(thumbs)
        return res

    def ensure_thumbs(self, names: list[str]) -> dict[str, Any]:
        written = thumbnail_store.ensure_costume_thumbs(names or [])
        return {"ok": True, "written": written}

    def ensure_jackets(self, names: list[str]) -> dict[str, Any]:
        written = thumbnail_store.ensure_jacket_thumbs(names or [])
        return {"ok": True, "written": written}

    def resolve_char_defaults(self, character_id: int, use_bnw: bool = True) -> dict[str, Any]:
        self.catalog.load()
        cid = int(character_id)
        ch = self.catalog.characters.get(cid)
        if not ch:
            return {"ok": False}
        body_name = ch["bnwBody"] if use_bnw else ch["defaultBody"]
        face_name = ch["defaultFace"]
        body_disp = self.catalog.costumes.resolve_name(cid, "body", body_name, body_name)
        body_thumb = self.catalog.costumes.resolve_thumb(cid, "body", body_name)
        face_disp = self.catalog.costumes.resolve_name(cid, "hair", face_name, face_name)
        face_thumb = self.catalog.costumes.resolve_thumb(cid, "hair", face_name)
        thumbnail_store.ensure_costume_thumbs([body_thumb, face_thumb])
        return {
            "ok": True,
            "bodyName": body_name,
            "bodyDisplayName": body_disp,
            "bodyThumb": body_thumb,
            "faceName": face_name,
            "faceDisplayName": face_disp,
            "faceThumb": face_thumb,
        }

    def _resolve_runtime_bundle_files(self, req_all: list[str], on_progress: Any = None) -> list[str]:
        """Prepare and return Windows x64 retargeted AssetBundle paths for standalone playback."""
        return ensure_win64_bundles(req_all, on_progress=on_progress)

    def check_assets(self, mv_id: str, slots: list[dict[str, Any]], vocal_ab: str = "", enable_cutin: bool = False) -> dict[str, Any]:
        self.catalog.load()
        vocal_bundle = f"music/long/{vocal_ab}" if vocal_ab else None
        req = self.catalog.collect_mv_bundles(mv_id, slots, vocal_bundle, enable_cutin=bool(enable_cutin))
        standalone = use_standalone_player()
        unsynced = [] if standalone else get_unsynced_bundles(req["all"])
        disk = compute_disk_stats()
        return {
            "ok": True,
            "totalCount": req["totalCount"],
            "missingCount": req["missingCount"],
            "unsyncedCount": len(unsynced),
            "totalBytes": req["totalBytes"],
            "missingBytes": req["missingBytes"],
            "missing": req["missing"][:40],
            "readyToPlay": req["missingCount"] == 0 and len(unsynced) == 0,
            "standalone": standalone,
            "downloadedBundleCount": disk["downloadedBundleCount"],
            "downloadedBytes": disk["downloadedBytes"],
        }

    def download_and_sync(self, mv_id: str, slots: list[dict[str, Any]], vocal_ab: str = "", enable_cutin: bool = False) -> dict[str, Any]:
        with self._lock:
            if self._busy:
                return {"ok": False, "error": "Another operation is already running."}
            self._busy = True
            self._cancel_event.clear()
        try:
            self.catalog.load()
            vocal_bundle = f"music/long/{vocal_ab}" if vocal_ab else None
            req = self.catalog.collect_mv_bundles(mv_id, slots, vocal_bundle, enable_cutin=bool(enable_cutin))
            dl_res = download_bundles(req["all"], on_progress=self._emit_progress, workers=8, cancel_event=self._cancel_event)
            if dl_res.get("cancelled"):
                self._emit_progress({"stage": "idle", "percent": 0, "message": "Download cancelled."})
                return {"ok": False, "cancelled": True, "error": "Download cancelled by user."}
            if use_standalone_player():
                self._resolve_runtime_bundle_files(req["all"], on_progress=self._emit_progress)
                sync_res = {"ok": True, "syncedCount": 0, "retargetedStandalone": True}
                self._emit_progress({"stage": "done", "percent": 100, "message": "Assets downloaded and ready."})
            else:
                sync_res = sync_bundles_to_unity(req["all"], req["all"], on_progress=self._emit_progress)
                self._emit_progress({"stage": "done", "percent": 100, "message": "Assets downloaded and synced."})
            return {"ok": True, "download": dl_res, "sync": sync_res}
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}
        finally:
            with self._lock:
                self._busy = False

    def refresh_cdn_index(self) -> dict[str, Any]:
        with self._lock:
            if self._busy:
                return {"ok": False, "error": "Another operation is already running."}
            self._busy = True
            self._cancel_event.clear()
        try:
            self._emit_progress({"stage": "master", "percent": 10, "message": "Updating JP master DB..."})
            ensure_master_db(force=True)
            try:
                ensure_story_master_db(force=True)
            except Exception:
                pass
            try:
                ensure_vl_master_db(force=True)
            except Exception:
                pass
            try:
                ensure_mysekai_master_db(force=True)
            except Exception:
                pass
            refresh_abcache(on_progress=self._emit_progress)
            self.catalog.load(force_reload=True)
            self.story_catalog._loaded = False
            self.vl_catalog.reset()
            self.mysekai_catalog.reset()
            self._emit_progress(
                {"stage": "done", "percent": 100, "message": f"Index updated ({self.catalog.abcache.total_count} bundles)."}
            )
            return {"ok": True, "bundleCount": self.catalog.abcache.total_count, "mvCount": len(self.catalog.mv_list)}
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}
        finally:
            with self._lock:
                self._busy = False

    def _resolve_cutin_run_opts(self, mv_id: str, enable_cutin: bool) -> dict[str, Any]:
        if not enable_cutin:
            return {"enableCutIn": False, "cutInChildIds": [], "officialSlotCharIds": []}
        mv_data = self.catalog.read_mv_data(mv_id) or {}
        return {
            "enableCutIn": bool(mv_data.get("cutInChildIds")),
            "cutInChildIds": mv_data.get("cutInChildIds") or [],
            "officialSlotCharIds": [int(s["characterId"]) for s in (mv_data.get("slots") or [])],
        }

    def _resolve_slots_for_unity(self, slots: list[dict[str, Any]]) -> list[dict[str, Any]]:
        """Resolve paired (Hairstyle, Accessory) UI slots into runtime Unity (faceName, headName, headColorBundle)."""
        out: list[dict[str, Any]] = []
        for s in slots:
            copy = dict(s)
            cid = int(copy["characterId"])
            eff_face, eff_head, eff_hcb = self.catalog.costumes.resolve_effective_head_face(
                cid,
                copy.get("faceName") or f"{cid:02d}/0001",
                copy.get("headName") or "",
                copy.get("headColorBundle") or "",
            )
            copy["faceName"] = eff_face
            copy["headName"] = eff_head
            copy["headColorBundle"] = eff_hcb
            out.append(copy)
        return out

    def launch_live(self, payload: dict[str, Any]) -> dict[str, Any]:
        mv_id = str(payload["mvId"])
        slots = self._enrich_slots(list(payload["slots"]))
        vocal_ab = str(payload.get("vocalAssetName") or "")
        enable_cutin = bool(payload.get("enableCutIn", False))
        check = self.check_assets(mv_id, slots, vocal_ab, enable_cutin=enable_cutin)
        if not check["readyToPlay"]:
            dl = self.download_and_sync(mv_id, slots, vocal_ab, enable_cutin=enable_cutin)
            if not dl.get("ok"):
                return dl

        self.catalog.load()
        vocal_bundle = f"music/long/{vocal_ab}" if vocal_ab else None
        req = self.catalog.collect_mv_bundles(mv_id, slots, vocal_bundle, enable_cutin=enable_cutin)
        bundle_files = self._resolve_runtime_bundle_files(req["all"], on_progress=self._emit_progress) if use_standalone_player() else []

        cutin_opts = self._resolve_cutin_run_opts(mv_id, enable_cutin)
        cfg = write_mv_config(
            mv_id=mv_id,
            title=str(payload.get("title") or f"MV {mv_id}"),
            slots=self._resolve_slots_for_unity(slots),
            filler_sec=float(payload.get("fillerSec", 0.0) or 0.0),
            vocal_assetbundle_name=vocal_ab or None,
            mute_audio=bool(payload.get("muteAudio", False)),
            mode="live",
            export_opts={
                "enableSpringBones": bool(payload.get("enableSpringBones", True)),
                "enableDof": bool(payload.get("enableDof", True)),
                "trimSilentIntro": bool(payload.get("trimSilentIntro", True)),
                **cutin_opts,
            },
            bundle_files=bundle_files,
        )
        res = self.runner.launch_live(on_progress=self._emit_progress)
        return {"ok": True, "runner": res, "config": cfg}

    def export_mp4(self, payload: dict[str, Any]) -> dict[str, Any]:
        with self._lock:
            if self._busy:
                return {"ok": False, "error": "Another operation is already running."}
            self._busy = True
            self._cancel_event.clear()
        try:
            mv_id = str(payload["mvId"])
            slots = self._enrich_slots(list(payload["slots"]))
            vocal_ab = str(payload.get("vocalAssetName") or "")
            enable_cutin = bool(payload.get("enableCutIn", False))

            self.catalog.load()
            vocal_bundle = f"music/long/{vocal_ab}" if vocal_ab else None
            req = self.catalog.collect_mv_bundles(mv_id, slots, vocal_bundle, enable_cutin=enable_cutin)
            if req["missingCount"] > 0:
                dl = download_bundles(req["all"], on_progress=self._emit_progress, workers=8, cancel_event=self._cancel_event)
                if dl.get("cancelled"):
                    self._emit_progress({"stage": "idle", "percent": 0, "message": "Export cancelled."})
                    return {"ok": False, "cancelled": True, "error": "Export cancelled during download."}
            if not use_standalone_player():
                sync_bundles_to_unity(req["all"], req["all"], on_progress=self._emit_progress)

            bundle_files = self._resolve_runtime_bundle_files(req["all"], on_progress=self._emit_progress) if use_standalone_player() else []
            cutin_opts = self._resolve_cutin_run_opts(mv_id, enable_cutin)
            cfg = write_mv_config(
                mv_id=mv_id,
                title=str(payload.get("title") or f"MV {mv_id}"),
                slots=self._resolve_slots_for_unity(slots),
                filler_sec=float(payload.get("fillerSec", 0.0) or 0.0),
                vocal_assetbundle_name=vocal_ab or None,
                mute_audio=bool(payload.get("muteAudio", False)),
                mode="render",
                export_opts={
                    "width": int(payload.get("width", 1920)),
                    "height": int(payload.get("height", 1080)),
                    "fps": int(payload.get("fps", 60)),
                    "crf": int(payload.get("crf", 18)),
                    "startSec": float(payload.get("startSec", 0.0) or 0.0),
                    "maxDurationSec": float(payload.get("maxDurationSec", 0.0) or 0.0),
                    "trimSilentIntro": bool(payload.get("trimSilentIntro", True)),
                    "enableSpringBones": bool(payload.get("enableSpringBones", True)),
                    "enableDof": bool(payload.get("enableDof", True)),
                    **cutin_opts,
                },
                bundle_files=bundle_files,
            )
            video_enc = str(payload.get("videoEncoder") or load_app_settings().get("videoEncoder") or "libx264")
            res = self.runner.render_mp4(cfg["outputMp4Path"], on_progress=self._emit_progress, video_encoder=video_enc)
            res["renders"] = list_renders()
            return res
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}
        finally:
            with self._lock:
                self._busy = False

    def stop_unity(self) -> dict[str, Any]:
        self._cancel_event.set()
        stopped = self.runner.stop()
        for p in list(self._story_procs) + list(self._vl_procs):
            try:
                if p is not None and p.poll() is None:
                    p.terminate()
                    stopped = True
            except Exception:
                pass
        self._story_procs.clear()
        self._vl_procs.clear()
        if self.costume_viewer.is_running():
            self.costume_viewer.stop()
            stopped = True
        if self.mysekai_viewer.is_running():
            self.mysekai_viewer.stop()
            stopped = True
        self._emit_progress({"stage": "idle", "percent": 0, "message": "Stopped active job." if stopped else "Cancelled."})
        return {"ok": True, "stopped": stopped}

    def set_render_paused(self, paused: bool) -> dict[str, Any]:
        is_paused = self.runner.set_render_paused(bool(paused))
        if self._busy:
            self._emit_progress({
                "stage": "render",
                "percent": self._last_progress.get("percent", 0),
                "message": "Render paused (click Resume to continue)." if is_paused else "Resuming render...",
            })
        return {"ok": True, "paused": is_paused}

    # --- Gacha Renderer API ---

    def _collect_gacha_bundles(self) -> tuple[list[str], list[str]]:
        """Return (all_required_bundles, unity_runtime_bundles) for Gacha mode."""
        self.catalog.load()
        unity_all: list[str] = []
        seen: set[str] = set()
        for b in [*GACHA_UNITY_BUNDLES, *BASE_SHADER_BUNDLES]:
            if b not in seen and (b in self.catalog.bundle_sizes or (BUNDLES_DIR / b).is_file()):
                seen.add(b)
                unity_all.append(b)
        all_bundles = list(unity_all)
        for b in GACHA_AUDIO_BUNDLES:
            if b not in seen and (b in self.catalog.bundle_sizes or (BUNDLES_DIR / b).is_file()):
                seen.add(b)
                all_bundles.append(b)
        return all_bundles, unity_all

    @staticmethod
    def _resolve_gacha_audio_variant(gacha_mode: str, gacha_pull: list[int]) -> str:
        m = (gacha_mode or "auto").strip().lower()
        if m in ("4star", "3to4"):
            return "rainbow"
        if m in ("2star", "3star"):
            return "normal"
        return "rainbow" if max(gacha_pull or [2]) >= 4 else "normal"

    def check_gacha_assets(self) -> dict[str, Any]:
        all_bundles, unity_bundles = self._collect_gacha_bundles()
        missing = [b for b in all_bundles if not (BUNDLES_DIR / b).is_file()]
        total_bytes = sum(int(self.catalog.bundle_sizes.get(b, 0)) for b in all_bundles)
        missing_bytes = sum(int(self.catalog.bundle_sizes.get(b, 0)) for b in missing)
        standalone = use_standalone_player()
        unsynced = [] if standalone else get_unsynced_bundles(unity_bundles)
        disk = compute_disk_stats()
        return {
            "ok": True,
            "totalCount": len(all_bundles),
            "missingCount": len(missing),
            "unsyncedCount": len(unsynced),
            "totalBytes": total_bytes,
            "missingBytes": missing_bytes,
            "missing": missing,
            "readyToPlay": len(missing) == 0 and len(unsynced) == 0,
            "standalone": standalone,
            "downloadedBundleCount": disk["downloadedBundleCount"],
            "downloadedBytes": disk["downloadedBytes"],
        }

    def _prepare_gacha_assets_unlocked(self) -> tuple[list[str], str, str]:
        """Download missing Gacha bundles, retarget Win64 bundles, and ensure both WAV tracks."""
        all_bundles, unity_bundles = self._collect_gacha_bundles()
        missing = [b for b in all_bundles if not (BUNDLES_DIR / b).is_file()]
        if missing:
            dl = download_bundles(all_bundles, on_progress=self._emit_progress, workers=8, cancel_event=self._cancel_event)
            if dl.get("cancelled"):
                raise RuntimeError("Download cancelled by user.")
        if use_standalone_player():
            bundle_files = self._resolve_runtime_bundle_files(unity_bundles, on_progress=self._emit_progress)
        else:
            sync_bundles_to_unity(unity_bundles, unity_bundles, on_progress=self._emit_progress)
            bundle_files = []
        self._emit_progress({"stage": "audio", "percent": 92, "message": "Preparing gacha BGM & SE audio..."})
        wav_normal = str(ensure_gacha_audio_wav("normal").resolve())
        wav_rainbow = str(ensure_gacha_audio_wav("rainbow").resolve())
        return bundle_files, wav_normal, wav_rainbow

    def download_gacha_assets(self) -> dict[str, Any]:
        with self._lock:
            if self._busy:
                return {"ok": False, "error": "Another operation is already running."}
            self._busy = True
            self._cancel_event.clear()
        try:
            self._prepare_gacha_assets_unlocked()
            self._emit_progress({"stage": "done", "percent": 100, "message": "Gacha assets and audio ready."})
            return {"ok": True}
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}
        finally:
            with self._lock:
                self._busy = False

    def launch_gacha_live(self, payload: dict[str, Any]) -> dict[str, Any]:
        with self._lock:
            if self._busy:
                return {"ok": False, "error": "Another operation is already running."}
            self._busy = True
            self._cancel_event.clear()
        try:
            gacha_mode = str(payload.get("gachaMode") or "4star")
            gacha_pull = [int(x) for x in (payload.get("gachaPull") or [4, 2, 2, 2, 2, 3, 2, 2, 2, 2])]
            bundle_files, wav_normal, wav_rainbow = self._prepare_gacha_assets_unlocked()
            variant = self._resolve_gacha_audio_variant(gacha_mode, gacha_pull)
            audio_wav = wav_rainbow if variant == "rainbow" else wav_normal
            cfg = write_gacha_config(
                gacha_mode=gacha_mode,
                gacha_pull=gacha_pull,
                audio_wav_path=audio_wav,
                mute_audio=bool(payload.get("muteAudio", False)),
                mode="live",
                export_opts={
                    "enableSpringBones": bool(payload.get("enableSpringBones", False)),
                    "enableDof": bool(payload.get("enableDof", False)),
                },
                bundle_files=bundle_files,
            )
            res = self.runner.launch_live(on_progress=self._emit_progress, label="Gacha")
            return {"ok": True, "runner": res, "config": cfg}
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}
        finally:
            with self._lock:
                self._busy = False

    def export_gacha_mp4(self, payload: dict[str, Any]) -> dict[str, Any]:
        with self._lock:
            if self._busy:
                return {"ok": False, "error": "Another operation is already running."}
            self._busy = True
            self._cancel_event.clear()
        try:
            gacha_mode = str(payload.get("gachaMode") or "4star")
            gacha_pull = [int(x) for x in (payload.get("gachaPull") or [4, 2, 2, 2, 2, 3, 2, 2, 2, 2])]
            bundle_files, wav_normal, wav_rainbow = self._prepare_gacha_assets_unlocked()
            variant = self._resolve_gacha_audio_variant(gacha_mode, gacha_pull)
            audio_wav = wav_rainbow if variant == "rainbow" else wav_normal
            cfg = write_gacha_config(
                gacha_mode=gacha_mode,
                gacha_pull=gacha_pull,
                audio_wav_path=audio_wav,
                mute_audio=bool(payload.get("muteAudio", False)),
                mode="render",
                export_opts={
                    "width": int(payload.get("width", 1920)),
                    "height": int(payload.get("height", 1080)),
                    "fps": int(payload.get("fps", 60)),
                    "crf": int(payload.get("crf", 18)),
                    "enableSpringBones": bool(payload.get("enableSpringBones", False)),
                    "enableDof": bool(payload.get("enableDof", False)),
                },
                bundle_files=bundle_files,
            )
            video_enc = str(payload.get("videoEncoder") or load_app_settings().get("videoEncoder") or "libx264")
            res = self.runner.render_mp4(cfg["outputMp4Path"], on_progress=self._emit_progress, label="Gacha", video_encoder=video_enc)
            res["renders"] = list_renders()
            return res
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}
        finally:
            with self._lock:
                self._busy = False

    # --- Story Reader API ---

    def get_story_hub_meta(self) -> dict[str, Any]:
        try:
            self.catalog.load()
            self.story_catalog.ensure_loaded()
            meta = self.story_catalog.get_hub_meta()
            bg_names = sorted({a.get("fallbackBackground", "") for a in meta.get("areas") or [] if a.get("fallbackBackground")})
            thumbnail_store.ensure_area_bg_thumbs(bg_names)
            return {"ok": True, **meta}
        except Exception as exc:
            return {"ok": False, "error": str(exc)}

    def list_story_hub(self, tab: str = "main_event", filters: dict[str, Any] | None = None) -> dict[str, Any]:
        try:
            self.catalog.load()
            self.story_catalog.ensure_loaded()
            f = filters or {}
            t = (tab or "main_event").lower()
            if t == "card":
                res = self.story_catalog.list_card_stories(
                    char_id=int(f.get("characterId") or 0),
                    rarity=str(f.get("rarity") or "all"),
                    query=str(f.get("query") or ""),
                    limit=int(f.get("limit") or 120),
                    offset=int(f.get("offset") or 0),
                )
                return {"ok": True, "tab": t, **res}
            if t == "area":
                res = self.story_catalog.list_area_locations(
                    char_id=int(f.get("characterId") or 0),
                    area_type=str(f.get("areaType") or "all"),
                    query=str(f.get("query") or ""),
                )
                bg_names = sorted({loc.get("fallbackBackground", "") for loc in res.get("locations") or [] if loc.get("fallbackBackground")})
                thumbnail_store.ensure_area_bg_thumbs(bg_names)
                return {"ok": True, "tab": t, **res}
            res = self.story_catalog.list_main_and_event(
                unit=str(f.get("unit") or "all"),
                query=str(f.get("query") or ""),
                limit=int(f.get("limit") or 300),
            )
            return {"ok": True, "tab": "main_event", **res}
        except Exception as exc:
            return {"ok": False, "error": str(exc)}

    def list_area_location_convos(
        self,
        area_id: int,
        char_id: int = 0,
        query: str = "",
        limit: int = 400,
        offset: int = 0,
    ) -> dict[str, Any]:
        try:
            self.catalog.load()
            self.story_catalog.ensure_loaded()
            res = self.story_catalog.list_area_convos(
                char_id=int(char_id or 0),
                area_id=int(area_id or 0),
                query=str(query or ""),
                limit=int(limit or 400),
                offset=int(offset or 0),
            )
            return {"ok": True, **res}
        except Exception as exc:
            return {"ok": False, "error": str(exc)}

    def ensure_story_thumbs(self, kind: str, assets: list[str]) -> dict[str, Any]:
        try:
            k = (kind or "").lower()
            if k == "event_banner":
                written = thumbnail_store.ensure_event_banners(assets or [])
            elif k == "card_art":
                written = thumbnail_store.ensure_card_arts(assets or [])
            elif k == "area_bg":
                written = thumbnail_store.ensure_area_bg_thumbs(assets or [])
            else:
                written = 0
            return {"ok": True, "kind": k, "written": written}
        except Exception as exc:
            return {"ok": False, "error": str(exc)}

    def check_story_episode(self, uid: str) -> dict[str, Any]:
        try:
            self.catalog.load()
            plan = self.story_catalog.resolve_episode_plan(uid)
            disk = compute_disk_stats()
            return {
                "ok": True,
                "uid": uid,
                "scenarioId": plan["scenarioId"],
                "talksCount": plan["talksCount"],
                "snippetsCount": plan["snippetsCount"],
                "appearCharacters": plan["appearCharacters"],
                "missingCount": len(plan["missingBundles"]),
                "missingBytes": plan["missingBytes"],
                "totalBytes": plan["totalBytes"],
                "cachedBundles": plan["cachedBundles"],
                "readyToPlay": len(plan["missingBundles"]) == 0,
                "downloadedBytes": disk.get("downloadedBytes", 0),
            }
        except Exception as exc:
            return {"ok": False, "error": str(exc)}

    def launch_story_live(self, payload: dict[str, Any]) -> dict[str, Any]:
        with self._lock:
            if self._busy:
                return {"ok": False, "error": "Another operation is already running."}
            self._busy = True
            self._cancel_event.clear()
        try:
            self.catalog.load()
            req = dict(payload or {})
            req["mode"] = "live"
            res = run_story_session(
                req,
                self.story_catalog,
                on_progress=self._emit_progress,
                cancel_event=self._cancel_event,
                proc_holder=self._story_procs,
            )
            return res
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}
        finally:
            with self._lock:
                self._busy = False

    def export_story_mp4(self, payload: dict[str, Any]) -> dict[str, Any]:
        with self._lock:
            if self._busy:
                return {"ok": False, "error": "Another operation is already running."}
            self._busy = True
            self._cancel_event.clear()
        try:
            self.catalog.load()
            req = dict(payload or {})
            req["mode"] = "render"
            if not req.get("videoEncoder"):
                req["videoEncoder"] = load_app_settings().get("videoEncoder") or "libx264"
            res = run_story_session(
                req,
                self.story_catalog,
                on_progress=self._emit_progress,
                cancel_event=self._cancel_event,
                proc_holder=self._story_procs,
            )
            res["renders"] = list_renders()
            return res
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}
        finally:
            with self._lock:
                self._busy = False

    def costume_viewer_load(self, payload: dict[str, Any]) -> dict[str, Any]:
        try:
            self.catalog.load()
            if self.mysekai_viewer.is_running():
                self.mysekai_viewer.set_viewport_bounds(0, 0, 120, 120, False)
            return self.costume_viewer.load_outfit(dict(payload or {}), on_progress=self._emit_progress)
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}

    def costume_viewer_camera(self, cmd: dict[str, Any]) -> dict[str, Any]:
        return self.costume_viewer.send_camera_cmd(dict(cmd or {}))

    def costume_viewer_sync_bounds(self, rect: dict[str, Any] | None, visible: bool, docked: bool | None = None) -> dict[str, Any]:
        return self.costume_viewer.sync_viewport(rect, bool(visible), docked)

    def costume_viewer_snapshot(self, transparent: bool = False) -> dict[str, Any]:
        res = self.costume_viewer.take_snapshot(bool(transparent))
        if res.get("ok"):
            self._emit_progress({"stage": "costume", "percent": 100, "message": f"Saved PNG: {res.get('filename', '')}"})
        return res

    def costume_viewer_stop(self) -> dict[str, Any]:
        self.costume_viewer.stop()
        return {"ok": True}

    # ── MySEKAI Chibi & Interactive Furniture Studio APIs ───────────────────

    def get_mysekai_catalog(self) -> dict[str, Any]:
        try:
            self.catalog.load()
            return self.mysekai_catalog.get_catalog_summary()
        except Exception as exc:
            return {"ok": False, "error": str(exc)}

    def get_mysekai_interactions(self, unit_id: int, show_all_furniture: bool = False) -> dict[str, Any]:
        try:
            self.catalog.load()
            return self.mysekai_catalog.get_chibi_interactions(int(unit_id), bool(show_all_furniture))
        except Exception as exc:
            return {"ok": False, "error": str(exc)}

    def ensure_mysekai_fixture_thumbs(self, items: list[dict[str, str]]) -> dict[str, Any]:
        try:
            n = thumbnail_store.ensure_mysekai_fixture_thumbs(items or [])
            fix_dir = THUMBS_DIR / "mysekai_fixture"
            ready_keys = [
                str(it.get("key") or "")
                for it in (items or [])
                if it.get("key") and (fix_dir / f"{it['key']}.webp").is_file()
            ]
            return {"ok": True, "extracted": n, "readyKeys": ready_keys}
        except Exception as exc:
            return {"ok": False, "extracted": 0, "readyKeys": [], "error": str(exc)}

    def mysekai_load_chibi(self, payload: dict[str, Any]) -> dict[str, Any]:
        try:
            self.catalog.load()
            if self.costume_viewer.is_running():
                self.costume_viewer.sync_viewport(None, False, None)
            return self.mysekai_viewer.load_chibi(dict(payload or {}), on_progress=self._emit_progress)
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}

    def mysekai_play_motion(self, payload: dict[str, Any]) -> dict[str, Any]:
        return self.mysekai_viewer.play_motion(dict(payload or {}))

    def mysekai_play_fixture(self, payload: dict[str, Any]) -> dict[str, Any]:
        try:
            self.catalog.load()
            return self.mysekai_viewer.play_fixture(dict(payload or {}), on_progress=self._emit_progress)
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}

    def mysekai_camera(self, cmd: dict[str, Any]) -> dict[str, Any]:
        c = dict(cmd or {})
        return self.mysekai_viewer.set_camera(
            preset=c.get("preset"),
            auto_rotate=c.get("autoRotate"),
        )

    def mysekai_backdrop(self, backdrop: str) -> dict[str, Any]:
        return self.mysekai_viewer.set_backdrop(str(backdrop or "light"))

    def mysekai_sync_bounds(self, rect: dict[str, Any] | None, visible: bool) -> dict[str, Any]:
        if rect and isinstance(rect, dict):
            return self.mysekai_viewer.set_viewport_bounds(
                int(rect.get("x", 0)),
                int(rect.get("y", 0)),
                int(rect.get("width", 640)),
                int(rect.get("height", 720)),
                bool(visible),
            )
        return self.mysekai_viewer.set_viewport_bounds(0, 0, 640, 720, bool(visible))

    def mysekai_stop(self) -> dict[str, Any]:
        return self.mysekai_viewer.stop()

    def list_renders(self) -> dict[str, Any]:
        return {"ok": True, "renders": list_renders()}

    def open_render_file(self, filename: str) -> dict[str, Any]:
        return open_render_file(filename)

    def delete_render_file(self, filename: str) -> dict[str, Any]:
        return delete_render_file(filename)

    def open_output_folder(self) -> dict[str, Any]:
        return open_output_folder()

    def get_cache_stats(self) -> dict[str, Any]:
        return {"ok": True, "disk": compute_disk_stats()}

    def get_bulk_download_summary(self) -> dict[str, Any]:
        try:
            self.catalog.load()
            res = compute_bulk_download_summary(self.catalog.abcache)
            res["disk"] = compute_disk_stats()
            return res
        except Exception as exc:
            return {"ok": False, "error": str(exc)}

    def download_studio_assets(self, studio_key: str) -> dict[str, Any]:
        with self._lock:
            if self._busy:
                return {"ok": False, "error": "Another operation is already running."}
            self._busy = True
            self._cancel_event.clear()
        try:
            self.catalog.load()
            res = _download_studio_assets(
                self.catalog.abcache,
                studio_key,
                on_progress=self._emit_progress,
                cancel_event=self._cancel_event,
            )
            self.catalog.load(force_reload=True)
            res["disk"] = compute_disk_stats()
            res["mvs"] = self.catalog.mv_list
            return res
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}
        finally:
            with self._lock:
                self._busy = False

    def shutdown_all_viewers(self) -> bool:
        stopped = False
        try:
            if self.costume_viewer.is_running():
                self.costume_viewer.stop()
                stopped = True
        except Exception:
            pass
        try:
            if self.mysekai_viewer.is_running():
                self.mysekai_viewer.stop()
                stopped = True
        except Exception:
            pass
        try:
            if self.runner.stop():
                stopped = True
        except Exception:
            pass
        for p in list(self._story_procs) + list(self._vl_procs):
            try:
                if p is not None and p.poll() is None:
                    p.terminate()
                    stopped = True
            except Exception:
                pass
        self._story_procs.clear()
        self._vl_procs.clear()
        return stopped

    def clear_cache(self) -> dict[str, Any]:
        with self._lock:
            if self._busy:
                return {"ok": False, "error": "Stop the running render or download before clearing cache."}
            self._busy = True
        try:
            self._emit_progress({"stage": "cache", "percent": 25, "message": "Closing active 3D viewports to release cached files..."})
            self.shutdown_all_viewers()
            thumbnail_store.reset_costume_cache()
            self._emit_progress({"stage": "cache", "percent": 50, "message": "Clearing downloaded cache..."})
            res = clear_local_cache()
            self.catalog.load(force_reload=True)
            self.vl_catalog.reset()
            self.mysekai_catalog.reset()
            freed_mb = res["freedBytes"] / (1024 * 1024)
            self._emit_progress({
                "stage": "done",
                "percent": 100,
                "message": f"Cache cleared (freed {freed_mb:.1f} MB). Renders & presets kept.",
            })
            res["mvs"] = self.catalog.mv_list
            return res
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}
        finally:
            with self._lock:
                self._busy = False

    def save_preset(self, name: str, mv_id: str, vocal_ab: str, slots: list[dict[str, Any]]) -> dict[str, Any]:
        return save_preset(name, mv_id, vocal_ab, slots)

    # ── Virtual Live & Connect Live Viewer APIs ─────────────────────────────

    def get_virtual_lives(self) -> dict[str, Any]:
        try:
            self.catalog.load()
            return self.vl_catalog.list_lives()
        except Exception as exc:
            return {"ok": False, "error": str(exc)}

    def get_virtual_live_detail(self, vl_id: int) -> dict[str, Any]:
        try:
            self.catalog.load()
            return self.vl_catalog.get_live_detail(int(vl_id))
        except Exception as exc:
            return {"ok": False, "error": str(exc)}

    def ensure_vl_banners(self, items: list[dict[str, str]]) -> dict[str, Any]:
        try:
            n = thumbnail_store.ensure_vl_banners(items or [])
            vl_dir = THUMBS_DIR / "vl_banner"
            ready_keys = [
                str(it.get("key") or "")
                for it in (items or [])
                if it.get("key") and (vl_dir / f"{it['key']}.webp").is_file()
            ]
            return {"ok": True, "extracted": n, "readyKeys": ready_keys}
        except Exception as exc:
            return {"ok": False, "extracted": 0, "readyKeys": [], "error": str(exc)}

    def watch_virtual_live(self, payload: dict[str, Any]) -> dict[str, Any]:
        with self._lock:
            if self._busy:
                return {"ok": False, "error": "Another operation is already running."}
            self._busy = True
            self._cancel_event.clear()
        try:
            self.catalog.load()
            for p in list(self._vl_procs):
                try:
                    if p is not None and p.poll() is None:
                        p.terminate()
                except Exception:
                    pass
            self._vl_procs.clear()
            res = launch_virtual_live(
                self.vl_catalog,
                payload or {},
                on_progress=self._emit_progress,
                proc_sink=self._vl_procs,
                cancel_event=self._cancel_event,
            )
            if res.get("cancelled"):
                self._emit_progress({"stage": "idle", "percent": 0, "message": "Virtual Live download cancelled."})
            elif res.get("ok"):
                self._emit_progress({"stage": "idle", "percent": 100, "message": f"Watching: {res.get('liveName', 'Virtual Live')}"})
            else:
                self._emit_progress({"stage": "error", "percent": 0, "message": str(res.get("error") or "Launch failed")})
            return res
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}
        finally:
            with self._lock:
                self._busy = False

    def delete_preset(self, name: str) -> dict[str, Any]:
        return delete_preset(name)

    def check_catalog_update(self) -> dict[str, Any]:
        return check_catalog_update()

    def check_app_update(self) -> dict[str, Any]:
        return check_app_update()

    def open_external_url(self, url: str) -> dict[str, Any]:
        clean = str(url or "").strip()
        if clean.startswith(("https://", "http://")):
            webbrowser.open(clean)
            return {"ok": True}
        return {"ok": False, "error": "Invalid URL"}

    def _shutdown_for_update(self) -> None:
        try:
            self.shutdown_all_viewers()
        except Exception:
            pass
        try:
            if self._window is not None:
                self._window.destroy()
        except Exception:
            pass
        os._exit(0)

    def install_app_update(self, update_info: dict[str, Any]) -> dict[str, Any]:
        with self._lock:
            if self._busy:
                return {"ok": False, "error": "Stop any active download or render before updating."}
            self._busy = True
            self._cancel_event.clear()
        try:
            res = download_and_stage_update(
                update_info or {},
                on_progress=self._emit_progress,
                cancel_event=self._cancel_event,
            )
            if res.get("ok") and res.get("restarting"):
                threading.Timer(0.6, self._shutdown_for_update).start()
            return res
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}
        finally:
            with self._lock:
                self._busy = False
