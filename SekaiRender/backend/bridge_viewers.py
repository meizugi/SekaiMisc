"""Costume Viewer, MySEKAI Chibi Studio, and Virtual Live DesktopApi bridge mixin."""

from __future__ import annotations

from typing import Any

from .config import THUMBS_DIR
from .thumbnails import thumbnail_store
from .vl_launcher import launch_virtual_live


class BridgeViewersMixin:
    """Mixin implementing 3D Costume Viewer, MySEKAI Chibi Studio, and Virtual Live endpoints."""

    # ── 3D Costume Viewer APIs ──────────────────────────────────────────────

    def costume_viewer_load(self, payload: dict[str, Any]) -> dict[str, Any]:
        with self._lock:
            if self._busy:
                return {"ok": False, "error": "Another operation is already running."}
            self._viewer_loads_in_flight += 1
        try:
            self.catalog.load()
            if self.mysekai_viewer.is_running():
                self.mysekai_viewer.set_viewport_bounds(0, 0, 120, 120, False)
            return self.costume_viewer.load_outfit(dict(payload or {}), on_progress=self._emit_progress)
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}
        finally:
            with self._lock:
                self._viewer_loads_in_flight = max(0, self._viewer_loads_in_flight - 1)

    def costume_viewer_camera(self, cmd: dict[str, Any]) -> dict[str, Any]:
        return self.costume_viewer.send_camera_cmd(dict(cmd or {}))

    def costume_viewer_sync_bounds(self, rect: dict[str, Any] | None, visible: bool, docked: bool | None = None) -> dict[str, Any]:
        return self.costume_viewer.sync_viewport(rect, bool(visible), docked)

    def costume_viewer_snapshot(self, transparent: bool = False) -> dict[str, Any]:
        res = self.costume_viewer.take_snapshot(bool(transparent))
        if res.get("ok"):
            self._emit_progress({"stage": "costume", "percent": 100, "message": f"Saved PNG: {res.get('filename', '')}"})
        return res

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
        with self._lock:
            if self._busy:
                return {"ok": False, "error": "Another operation is already running."}
            self._viewer_loads_in_flight += 1
        try:
            self.catalog.load()
            if self.costume_viewer.is_running():
                self.costume_viewer.sync_viewport(None, False, None)
            return self.mysekai_viewer.load_chibi(dict(payload or {}), on_progress=self._emit_progress)
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}
        finally:
            with self._lock:
                self._viewer_loads_in_flight = max(0, self._viewer_loads_in_flight - 1)

    def mysekai_play_motion(self, payload: dict[str, Any]) -> dict[str, Any]:
        return self.mysekai_viewer.play_motion(dict(payload or {}))

    def mysekai_play_fixture(self, payload: dict[str, Any]) -> dict[str, Any]:
        with self._lock:
            if self._busy:
                return {"ok": False, "error": "Another operation is already running."}
            self._viewer_loads_in_flight += 1
        try:
            self.catalog.load()
            return self.mysekai_viewer.play_fixture(dict(payload or {}), on_progress=self._emit_progress)
        except Exception as exc:
            self._emit_progress({"stage": "error", "percent": 0, "message": str(exc)})
            return {"ok": False, "error": str(exc)}
        finally:
            with self._lock:
                self._viewer_loads_in_flight = max(0, self._viewer_loads_in_flight - 1)

    def mysekai_camera(self, cmd: dict[str, Any]) -> dict[str, Any]:
        c = dict(cmd or {})
        return self.mysekai_viewer.set_camera(
            preset=c.get("preset"),
            auto_rotate=c.get("autoRotate"),
        )

    def mysekai_backdrop(self, backdrop: str) -> dict[str, Any]:
        return self.mysekai_viewer.set_backdrop(str(backdrop or "light"))

    def mysekai_sync_bounds(
        self,
        rect: dict[str, Any] | None,
        visible: bool,
        docked: bool | None = None,
    ) -> dict[str, Any]:
        if rect and isinstance(rect, dict):
            return self.mysekai_viewer.set_viewport_bounds(
                int(rect.get("x", 0)),
                int(rect.get("y", 0)),
                int(rect.get("width", 640)),
                int(rect.get("height", 720)),
                visible=bool(visible),
                docked=docked,
            )
        return self.mysekai_viewer.set_viewport_bounds(0, 0, 640, 720, visible=bool(visible), docked=docked)

    def mysekai_snapshot(self, transparent: bool = False) -> dict[str, Any]:
        return self.mysekai_viewer.take_snapshot(transparent=bool(transparent))

    def mysekai_replay(self) -> dict[str, Any]:
        return self.mysekai_viewer.replay()

    # ── Virtual Live Viewer APIs ────────────────────────────────────────────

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
            if self._busy or self._viewer_loads_in_flight > 0:
                return {"ok": False, "error": "Another operation is already running."}
            self._busy = True
            self._cancel_event.clear()
        try:
            self.catalog.load()
            self._stop_procs(self._vl_procs)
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
