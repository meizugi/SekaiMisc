"""Gacha Renderer and Story Reader DesktopApi bridge mixin."""

from __future__ import annotations

from typing import Any

from .config import BUNDLES_DIR, load_app_settings, use_standalone_player
from .downloader import download_bundles
from .gacha_audio import GACHA_AUDIO_BUNDLES, ensure_gacha_audio_wav
from .mv_catalog import BASE_SHADER_BUNDLES
from .presets import compute_disk_stats, list_renders
from .project_sync import get_unsynced_bundles, sync_bundles_to_unity
from .runner import write_gacha_config
from .story_launcher import run_story_session
from .thumbnails import thumbnail_store

GACHA_UNITY_BUNDLES = [
    "live_pv/sp/gacha/main",
    "live_pv/sp/gacha/effect",
    "live_pv/sp/gacha/model/character",
    "live_pv/sp/gacha/model/stage",
    "live_pv/sp/gacha/signal",
    "live_pv/sp/gacha/timeline",
]


class BridgeGachaStoryMixin:
    """Mixin implementing Gacha 3D and Live2D Story Reader bridge endpoints."""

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
            return run_story_session(
                req,
                self.story_catalog,
                on_progress=self._emit_progress,
                cancel_event=self._cancel_event,
                proc_holder=self._story_procs,
            )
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
