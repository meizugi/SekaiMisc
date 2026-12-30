"""JS-callable DesktopApi bridge exposed to pywebview and the local preview server."""

from __future__ import annotations

import json
import os
import threading
import webbrowser
from typing import Any

from .bridge_gacha_story import BridgeGachaStoryMixin
from .bridge_viewers import BridgeViewersMixin
from .bundle_retarget import WIN64_BUNDLES_DIR, ensure_win64_bundles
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
    ensure_dirs,
    load_app_settings,
    load_cdn_config,
    save_app_settings,
    use_standalone_player,
)
from .costume_viewer import CostumeViewerController
from .downloader import download_bundles, read_bundle_hashes, refresh_abcache
from .master_db import (
    MasterCatalog,
    check_catalog_update,
    ensure_master_db,
    ensure_mysekai_master_db,
    ensure_story_master_db,
    ensure_vl_master_db,
)
from .mv_catalog import resolve_music_id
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
from .runner import UnityRunner, write_mv_config
from .story_catalog import StoryCatalog
from .thumbnails import thumbnail_store
from .updater import check_app_update, download_and_stage_update
from .vl_catalog import VirtualLiveCatalog


class DesktopApi(BridgeGachaStoryMixin, BridgeViewersMixin):
    """Thread-safe API bridge for the SekaiRender frontend (all 6 studios)."""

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
        self._viewer_loads_in_flight: int = 0
        self._lock = threading.Lock()
        self._cancel_event = threading.Event()
        self._last_progress: dict[str, Any] = {"stage": "idle", "percent": 0, "message": "Ready"}

    def attach_window(self, window: Any) -> None:
        self._window = window
        self.costume_viewer.attach_window(window)
        self.mysekai_viewer.attach_window(window)

    @staticmethod
    def _stop_procs(procs: list[Any]) -> bool:
        stopped = False
        for p in list(procs):
            try:
                if p is not None and p.poll() is None:
                    p.terminate()
                    try:
                        p.wait(timeout=5)
                    except Exception:
                        p.kill()
                        p.wait(timeout=2)
                    stopped = True
            except Exception:
                pass
        procs.clear()
        return stopped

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
            "unityReady": use_standalone_player(),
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
        try:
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
        except Exception as exc:
            return {"ok": False, "error": str(exc)}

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
        try:
            self.catalog.load()
            vocal_bundle = f"music/long/{vocal_ab}" if vocal_ab else None
            req = self.catalog.collect_mv_bundles(mv_id, slots, vocal_bundle, enable_cutin=bool(enable_cutin))
            standalone = use_standalone_player()
            disk = compute_disk_stats()
            return {
                "ok": True,
                "totalCount": req["totalCount"],
                "missingCount": req["missingCount"],
                "unsyncedCount": 0,
                "totalBytes": req["totalBytes"],
                "missingBytes": req["missingBytes"],
                "missing": req["missing"][:40],
                "readyToPlay": req["missingCount"] == 0,
                "standalone": standalone,
                "downloadedBundleCount": disk["downloadedBundleCount"],
                "downloadedBytes": disk["downloadedBytes"],
            }
        except Exception as exc:
            return {"ok": False, "error": str(exc)}

    def download_and_sync(self, mv_id: str, slots: list[dict[str, Any]], vocal_ab: str = "", enable_cutin: bool = False) -> dict[str, Any]:
        with self._lock:
            if self._busy or self._viewer_loads_in_flight > 0:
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
            self._resolve_runtime_bundle_files(req["all"], on_progress=self._emit_progress)
            sync_res = {"ok": True, "syncedCount": 0, "retargetedStandalone": True}
            self._emit_progress({"stage": "done", "percent": 100, "message": "Assets downloaded and ready."})
            return {"ok": True, "download": dl_res, "sync": sync_res}
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}
        finally:
            with self._lock:
                self._busy = False

    def refresh_cdn_index(self) -> dict[str, Any]:
        with self._lock:
            if self._busy or self._viewer_loads_in_flight > 0:
                return {"ok": False, "error": "Another operation is already running."}
            self._busy = True
            self._cancel_event.clear()
        try:
            self._emit_progress({"stage": "master", "percent": 10, "message": "Updating JP master DB..."})
            ensure_master_db(force=True, cancel_event=self._cancel_event)
            if self._cancel_event.is_set():
                self._emit_progress({"stage": "idle", "percent": 0, "message": "Cancelled."})
                return {"ok": False, "cancelled": True, "error": "Cancelled."}
            try:
                ensure_story_master_db(force=True, cancel_event=self._cancel_event)
            except Exception:
                pass
            if self._cancel_event.is_set():
                self._emit_progress({"stage": "idle", "percent": 0, "message": "Cancelled."})
                return {"ok": False, "cancelled": True, "error": "Cancelled."}
            try:
                ensure_vl_master_db(force=True, cancel_event=self._cancel_event)
            except Exception:
                pass
            if self._cancel_event.is_set():
                self._emit_progress({"stage": "idle", "percent": 0, "message": "Cancelled."})
                return {"ok": False, "cancelled": True, "error": "Cancelled."}
            try:
                ensure_mysekai_master_db(force=True, cancel_event=self._cancel_event)
            except Exception:
                pass
            if self._cancel_event.is_set():
                self._emit_progress({"stage": "idle", "percent": 0, "message": "Cancelled."})
                return {"ok": False, "cancelled": True, "error": "Cancelled."}
            # Snapshot hashes of shared growing bundles before updating abcache.db so changed ones are evicted cleanly
            shared_bundles = (
                "thumbnail/costume",
                "character/character_select_small",
                "character/scenario_data",
                "mysekai/character_motion",
                "mysekai/character_alone_action",
                "mysekai/character_settings",
            )
            old_shared_hashes = read_bundle_hashes(shared_bundles)
            refresh_abcache(on_progress=self._emit_progress)
            new_shared_hashes = read_bundle_hashes(shared_bundles)
            thumbnail_store.reset_costume_cache()
            for rel in shared_bundles:
                old_h = old_shared_hashes.get(rel)
                new_h = new_shared_hashes.get(rel)
                if new_h and old_h != new_h:
                    for root_dir in (BUNDLES_DIR, WIN64_BUNDLES_DIR):
                        stale_p = root_dir / rel
                        if stale_p.is_file():
                            try:
                                stale_p.unlink()
                            except OSError:
                                pass
            self.catalog.load(force_reload=True)
            self.story_catalog._loaded = False
            self.vl_catalog.reset()
            self.mysekai_catalog.reset()
            self._emit_progress(
                {"stage": "done", "percent": 100, "message": f"Index updated ({self.catalog.abcache.total_count} bundles)."}
            )
            return {"ok": True, "bundleCount": self.catalog.abcache.total_count, "mvCount": len(self.catalog.mv_list)}
        except Exception as exc:
            if self._cancel_event.is_set():
                self._emit_progress({"stage": "idle", "percent": 0, "message": "Cancelled."})
                return {"ok": False, "cancelled": True, "error": "Cancelled."}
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
        with self._lock:
            if self._busy or self._viewer_loads_in_flight > 0:
                return {"ok": False, "error": "Another operation is already running."}
            self._busy = True
            self._cancel_event.clear()
        try:
            self.catalog.load()
            mv_id = str(payload["mvId"])
            slots = self._enrich_slots(list(payload["slots"]))
            vocal_ab = str(payload.get("vocalAssetName") or "")
            enable_cutin = bool(payload.get("enableCutIn", False))
            vocal_bundle = f"music/long/{vocal_ab}" if vocal_ab else None
            req = self.catalog.collect_mv_bundles(mv_id, slots, vocal_bundle, enable_cutin=enable_cutin)
            if req["missingCount"] > 0:
                dl = download_bundles(req["all"], on_progress=self._emit_progress, workers=8, cancel_event=self._cancel_event)
                if dl.get("cancelled"):
                    self._emit_progress({"stage": "idle", "percent": 0, "message": "Download cancelled."})
                    return {"ok": False, "cancelled": True, "error": "Download cancelled by user."}
                if not dl.get("ok"):
                    return dl
            bundle_files = self._resolve_runtime_bundle_files(req["all"], on_progress=self._emit_progress)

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
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}
        finally:
            with self._lock:
                self._busy = False

    def export_mp4(self, payload: dict[str, Any]) -> dict[str, Any]:
        with self._lock:
            if self._busy or self._viewer_loads_in_flight > 0:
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
            bundle_files = self._resolve_runtime_bundle_files(req["all"], on_progress=self._emit_progress)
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
            video_enc = str(payload.get("videoEncoder") or load_app_settings().get("videoEncoder") or "nv12_auto")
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
        if self._stop_procs(self._story_procs):
            stopped = True
        if self._stop_procs(self._vl_procs):
            stopped = True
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
            if self._busy or self._viewer_loads_in_flight > 0:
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
        if self._stop_procs(self._story_procs):
            stopped = True
        if self._stop_procs(self._vl_procs):
            stopped = True
        return stopped

    def clear_cache(self) -> dict[str, Any]:
        with self._lock:
            if self._busy or self._viewer_loads_in_flight > 0:
                return {
                    "ok": False,
                    "error": "Another operation is already running." if self._viewer_loads_in_flight > 0 else "Stop the running render or download before clearing cache.",
                }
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
            if self._busy or self._viewer_loads_in_flight > 0:
                return {
                    "ok": False,
                    "error": "Another operation is already running." if self._viewer_loads_in_flight > 0 else "Stop any active download or render before updating.",
                }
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
