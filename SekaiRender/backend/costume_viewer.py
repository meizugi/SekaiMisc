"""Interactive 3D Costume Viewer session manager, Win32 viewport docker, and loopback IPC bridge."""

from __future__ import annotations

import json
import os
import re
import subprocess
import threading
import time
from typing import Any, Callable

from .bundle_retarget import WIN64_BUNDLES_DIR, ensure_win64_bundles
from .config import (
    BUNDLES_DIR,
    DATA_DIR,
    OUTPUT_DIR,
    ensure_dirs,
    find_standalone_player,
)
from .downloader import download_bundles
from .mv_catalog import BASE_SHADER_BUNDLES
from .win32_dock import (
    SW_HIDE as _SW_HIDE,
    USER32 as _USER32,
    apply_win32_dock_placement,
    find_window_by_pid as _find_window_by_pid,
    generate_ipc_token as _generate_ipc_token,
    get_client_origin,
    get_pywebview_hwnd as _get_pywebview_hwnd,
    loopback_http_json,
    pick_free_port as _pick_free_port,
    start_dock_sync_thread,
)

ProgressCallback = Callable[[dict[str, Any]], None]
COSTUME_CONFIG_PATH = DATA_DIR / "costume_config.json"


def _safe_filename(text: str) -> str:
    clean = re.sub(r'[<>:"/\\|?*\x00-\x1f]+', "_", (text or "").strip())
    return re.sub(r"\s+", "_", clean).strip(" ._")[:64] or "costume"


class CostumeViewerController:
    """Manages a live, reusable SekaiMvPlayer.exe instance in appMode='costume' with Win32 docking."""

    def __init__(self, catalog: Any) -> None:
        self._catalog = catalog
        self._lock = threading.Lock()
        self._proc: subprocess.Popen | None = None
        self._ipc_port: int = 0
        self._ipc_token: str = ""
        self._unity_hwnd: int = 0
        self._window_ref: Any = None
        self._docked: bool = True
        self._applied_docked: bool | None = None
        self._visible: bool = False
        self._last_rect: dict[str, float] | None = None
        self._last_parent_origin: tuple[int, int] | None = None
        self._sync_stop = threading.Event()
        self._sync_thread: threading.Thread | None = None
        self._dl_cancel = threading.Event()
        self._core_ready = False
        self._last_char_label = "miku"

    def attach_window(self, window: Any) -> None:
        self._window_ref = window

    def is_running(self) -> bool:
        return self._proc is not None and self._proc.poll() is None and self._ipc_port > 0

    def _http_call(self, endpoint: str, payload: dict[str, Any] | None = None, timeout: float = 15.0) -> dict[str, Any]:
        if self._ipc_port <= 0:
            return {"ok": False, "error": "Costume viewer IPC not started"}
        return loopback_http_json(self._ipc_port, endpoint, payload, token=self._ipc_token, timeout=timeout)

    def _collect_bundles(self, req: dict[str, Any]) -> tuple[list[str], list[str], str]:
        sizes = self._catalog.abcache.sizes
        deps = self._catalog.abcache.deps

        core: list[str] = [b for b in BASE_SHADER_BUNDLES if b in sizes]
        # Also include all local shader/* bundles
        shader_dir = BUNDLES_DIR / "shader"
        if shader_dir.is_dir():
            for f in sorted(shader_dir.iterdir()):
                rel = f"shader/{f.name}"
                if f.is_file() and rel not in core:
                    core.append(rel)

        cid = int(req.get("characterId") or 21)
        body_name = str(req.get("bodyName") or f"{cid:02d}/0001")
        body_type = str(req.get("bodyType") or "ladies_m")
        raw_face_name = str(req.get("faceName") or f"{cid:02d}/0001")
        raw_head_name = str(req.get("headName") or "")
        body_col = str(req.get("bodyColorBundle") or "")
        raw_head_col = str(req.get("headColorBundle") or "")
        is_male = bool(req.get("isMale"))

        # Resolve paired (Hairstyle, Accessory) into effective runtime (faceName, headOptionalName, headColorBundle)
        # so both hah:* combined accessories and dual head_only+hah accessories render faithfully!
        face_name, head_name, head_col = self._catalog.costumes.resolve_effective_head_face(
            cid, raw_face_name, raw_head_name, raw_head_col
        )

        head_bundle = ""
        if head_name:
            v2_h = f"live_pv/model/characterv2/head_optional/{head_name}"
            v1_h = f"live_pv/model/character/head_optional/{head_name}"
            head_bundle = v2_h if v2_h in sizes else (v1_h if v1_h in sizes else v2_h)

        char_set: set[str] = set()
        for cand in (
            f"live_pv/model/characterv2/body/{body_name}/{body_type}",
            f"live_pv/model/characterv2/face/{face_name}",
            body_col,
            head_bundle,
            head_col,
        ):
            if cand and cand in sizes:
                char_set.add(cand)

        motion_rel = ""
        for mcand in (
            f"character/motion/costume_setting/{cid:02d}_00",
            "character/motion/costume_setting/mens" if is_male else "character/motion/costume_setting/ladies",
        ):
            if mcand in sizes:
                motion_rel = mcand
                char_set.add(mcand)
                break

        # Expand transitive dependencies
        queue = list(char_set)
        while queue:
            cur = queue.pop()
            for dep in deps.get(cur) or ():
                if dep in sizes and dep not in char_set and dep not in core:
                    char_set.add(dep)
                    queue.append(dep)

        return core, sorted(char_set), motion_rel

    def _build_unity_payload(self, req: dict[str, Any], core_rels: list[str], char_rels: list[str], motion_rel: str) -> dict[str, Any]:
        cid = int(req.get("characterId") or 21)
        ch = self._catalog.characters.get(cid, {})
        raw_face = str(req.get("faceName") or ch.get("defaultFace") or f"{cid:02d}/0001")
        raw_head = str(req.get("headName") or "")
        raw_head_col = str(req.get("headColorBundle") or "")
        eff_face, eff_head, eff_head_col = self._catalog.costumes.resolve_effective_head_face(
            cid, raw_face, raw_head, raw_head_col
        )

        core_win64 = [str((WIN64_BUNDLES_DIR / r).resolve()) for r in core_rels if (WIN64_BUNDLES_DIR / r).is_file()]
        char_win64 = [str((WIN64_BUNDLES_DIR / r).resolve()) for r in char_rels if (WIN64_BUNDLES_DIR / r).is_file()]
        motion_win64 = str((WIN64_BUNDLES_DIR / motion_rel).resolve()) if motion_rel and (WIN64_BUNDLES_DIR / motion_rel).is_file() else ""

        self._last_char_label = _safe_filename(f"{ch.get('shortName', f'char{cid}')}_{req.get('bodyName', '')}")

        return {
            "appMode": "costume",
            "mode": str(req.get("mode") or "live"),
            "ipcPort": int(self._ipc_port),
            "ipcToken": self._ipc_token,
            "characterId": cid,
            "heightCm": float(ch.get("height", 158.0)),
            "isMale": ch.get("figure") in ("mens", "boys"),
            "skinColor": str(ch.get("skinColor") or "#fff5e8"),
            "skinShadow1": str(ch.get("skinShadow1") or "#f4b6cd"),
            "skinShadow2": str(ch.get("skinShadow2") or "#e982a5"),
            "bodyName": str(req.get("bodyName") or ch.get("defaultBody") or f"{cid:02d}/0001"),
            "bodyType": str(ch.get("bodyType") or "ladies_m"),
            "bodyColorBundle": str(req.get("bodyColorBundle") or ""),
            "faceName": eff_face,
            "headName": eff_head,
            "headColorBundle": eff_head_col,
            "isHeelOffset": True,
            "useHairShadow": True,
            "enableSpringBones": bool(req.get("enableSpringBones", True)),
            "playReaction": bool(req.get("playReaction", True)),
            "backdrop": str(req.get("backdrop") or "light"),
            "cameraPreset": str(req.get("cameraPreset") or "full"),
            "autoRotate": bool(req.get("autoRotate", False)),
            "motionBundlePath": motion_win64,
            "coreBundleFiles": core_win64,
            "bundleFiles": char_win64,
            "snapshotPath": str(req.get("snapshotPath") or ""),
            "width": int(req.get("width") or 1280),
            "height": int(req.get("height") or 720),
            "transparent": bool(req.get("transparent", False)),
        }

    def load_outfit(self, req: dict[str, Any], on_progress: ProgressCallback | None = None) -> dict[str, Any]:
        """Download/retarget missing costume bundles and live-swap inside the running Unity CostumeViewer."""
        ensure_dirs()
        with self._lock:
            self._dl_cancel.clear()
            cid = int(req.get("characterId") or 21)
            ch = self._catalog.characters.get(cid, {})
            req = {
                **req,
                "characterId": cid,
                "bodyType": ch.get("bodyType", "ladies_m"),
                "isMale": ch.get("figure") in ("mens", "boys"),
            }
            core_rels, char_rels, motion_rel = self._collect_bundles(req)
            all_rels = sorted(set(core_rels) | set(char_rels))
            missing = [b for b in all_rels if not (BUNDLES_DIR / b).is_file()]
            if missing:
                if on_progress:
                    on_progress({"stage": "costume", "percent": 20, "message": f"Downloading {len(missing)} costume bundle(s)..."})
                dl = download_bundles(missing, workers=12, cancel_event=self._dl_cancel)
                if dl.get("cancelled"):
                    return {"ok": False, "cancelled": True, "error": "Download cancelled by user."}
                if not dl.get("ok"):
                    return dl
            if self._dl_cancel.is_set():
                return {"ok": False, "cancelled": True, "error": "Download cancelled by user."}

            if on_progress:
                on_progress({"stage": "costume", "percent": 65, "message": "Preparing 3D costume textures..."})
            need_core = (not self._core_ready) or any(not (WIN64_BUNDLES_DIR / r).is_file() for r in core_rels)
            retarget_list = all_rels if need_core else char_rels
            ensure_win64_bundles(retarget_list, workers=8)
            self._core_ready = True

            if self.is_running():
                payload = self._build_unity_payload(req, core_rels, char_rels, motion_rel)
                try:
                    res = self._http_call("/load", payload, timeout=20.0)
                    if on_progress:
                        on_progress({"stage": "costume", "percent": 100, "message": "3D Costume ready."})
                    return {"ok": bool(res.get("ok", True)), "swapped": True, "error": res.get("error", "")}
                except Exception:
                    # Process died unexpectedly; fall through to clean relaunch
                    self._terminate_unlocked()

            # Launch fresh SekaiMvPlayer.exe in costume mode
            player_exe = find_standalone_player()
            if not player_exe:
                return {"ok": False, "error": "Standalone SekaiMvPlayer.exe not found."}

            self._ipc_port = _pick_free_port()
            self._ipc_token = _generate_ipc_token()
            payload = self._build_unity_payload(req, core_rels, char_rels, motion_rel)
            COSTUME_CONFIG_PATH.write_text(json.dumps(payload, indent=2, ensure_ascii=False), encoding="utf-8")

            log_path = DATA_DIR / "costume_viewer.log"
            env = os.environ.copy()
            env["SEKAI_MV_CONFIG"] = str(COSTUME_CONFIG_PATH.resolve())

            can_dock = os.name == "nt" and self._docked and _get_pywebview_hwnd(self._window_ref) != 0
            cmd = [
                str(player_exe),
                "-force-glcore",
                "-screen-fullscreen", "0",
                "-screen-width", "640",
                "-screen-height", "760",
                "-logFile", str(log_path),
            ]
            if can_dock:
                cmd.append("-popupwindow")

            if on_progress:
                on_progress({"stage": "costume", "percent": 82, "message": "Starting 3D Costume Viewport..."})

            popen_kwargs: dict[str, Any] = {"env": env}
            if os.name == "nt" and can_dock:
                si = subprocess.STARTUPINFO()
                si.dwFlags |= subprocess.STARTF_USESHOWWINDOW
                si.wShowWindow = _SW_HIDE
                popen_kwargs["startupinfo"] = si

            self._proc = subprocess.Popen(cmd, **popen_kwargs)
            self._unity_hwnd = 0
            self._applied_docked = None

            # Wait up to 15s for IPC /health to respond; keep Unity splash hidden until ready so it never flashes at (0,0)
            deadline = time.monotonic() + 15.0
            ready = False
            while time.monotonic() < deadline:
                if self._proc.poll() is not None:
                    return {"ok": False, "error": f"Costume viewer exited early (rc={self._proc.returncode}). Check data/costume_viewer.log."}
                if os.name == "nt" and can_dock and _USER32 is not None:
                    if not self._unity_hwnd:
                        hwnd = _find_window_by_pid(self._proc.pid)
                        if hwnd:
                            self._unity_hwnd = hwnd
                            _USER32.ShowWindow(hwnd, _SW_HIDE)
                    elif _USER32.IsWindow(self._unity_hwnd):
                        _USER32.ShowWindow(self._unity_hwnd, _SW_HIDE)
                try:
                    h = self._http_call("/health", None, timeout=0.6)
                    if h.get("ok"):
                        ready = True
                        break
                except Exception:
                    pass
                time.sleep(0.05)

            if not ready:
                self._terminate_unlocked()
                return {"ok": False, "error": "Timed out waiting for 3D Costume Viewport to initialize."}

            if os.name == "nt":
                for _ in range(25):
                    if self._unity_hwnd and _USER32 is not None and _USER32.IsWindow(self._unity_hwnd):
                        break
                    hwnd = _find_window_by_pid(self._proc.pid)
                    if hwnd:
                        self._unity_hwnd = hwnd
                        break
                    time.sleep(0.05)
                self._apply_window_placement_unlocked()
                self._start_sync_watcher_unlocked()

            if on_progress:
                on_progress({"stage": "costume", "percent": 100, "message": "3D Costume Viewport ready — drag to orbit, scroll to zoom."})
            return {"ok": True, "launched": True, "docked": can_dock, "ipcPort": self._ipc_port}

    def send_camera_cmd(self, cmd: dict[str, Any]) -> dict[str, Any]:
        if not self.is_running():
            return {"ok": False, "error": "Costume viewer is not running."}
        try:
            return self._http_call("/camera", cmd or {}, timeout=5.0)
        except Exception as exc:
            return {"ok": False, "error": str(exc)}

    def take_snapshot(self, transparent: bool = False) -> dict[str, Any]:
        if not self.is_running():
            return {"ok": False, "error": "Costume viewer is not running."}
        ensure_dirs()
        tag = "_transparent" if transparent else ""
        out_path = OUTPUT_DIR / f"costume_{self._last_char_label}_{int(time.time())}{tag}.png"
        try:
            res = self._http_call(
                "/screenshot",
                {"outputPath": str(out_path.resolve()), "width": 1920, "height": 1080, "transparent": bool(transparent)},
                timeout=12.0,
            )
            if res.get("ok") and out_path.is_file():
                return {"ok": True, "outputPath": str(out_path.resolve()), "filename": out_path.name}
            return {"ok": False, "error": res.get("error", "snapshot failed")}
        except Exception as exc:
            return {"ok": False, "error": str(exc)}

    def sync_viewport(self, rect: dict[str, Any] | None, visible: bool, docked: bool | None = None) -> dict[str, Any]:
        with self._lock:
            if rect is not None:
                self._last_rect = {
                    "left": float(rect.get("left", 0)),
                    "top": float(rect.get("top", 0)),
                    "width": float(rect.get("width", 0)),
                    "height": float(rect.get("height", 0)),
                    "dpr": float(rect.get("dpr", 1.0) or 1.0),
                }
            self._visible = bool(visible)
            if docked is not None:
                self._docked = bool(docked)
            self._apply_window_placement_unlocked()
            return {"ok": True, "docked": self._docked, "visible": self._visible, "running": self.is_running()}

    def _apply_window_placement_unlocked(self) -> None:
        if os.name != "nt" or _USER32 is None or not self.is_running():
            return
        if not self._unity_hwnd or not _USER32.IsWindow(self._unity_hwnd):
            self._unity_hwnd = _find_window_by_pid(self._proc.pid if self._proc else 0)
        if not self._unity_hwnd:
            return

        parent_hwnd = _get_pywebview_hwnd(self._window_ref)
        screen_rect: tuple[int, int, int, int] | None = None
        if parent_hwnd and self._last_rect and self._last_rect["width"] >= 60 and self._last_rect["height"] >= 60:
            ox, oy = get_client_origin(parent_hwnd)
            dpr = max(0.5, self._last_rect["dpr"])
            screen_rect = (
                ox + int(round(self._last_rect["left"] * dpr)),
                oy + int(round(self._last_rect["top"] * dpr)),
                max(120, int(round(self._last_rect["width"] * dpr))),
                max(120, int(round(self._last_rect["height"] * dpr))),
            )

        self._applied_docked, origin = apply_win32_dock_placement(
            hwnd=self._unity_hwnd,
            parent_hwnd=parent_hwnd,
            docked=self._docked,
            applied_docked=self._applied_docked,
            visible=self._visible,
            screen_rect=screen_rect,
            popout_title="SekaiRender — 3D Costume Viewer",
            focus_on_popout=True,
        )
        if origin is not None:
            self._last_parent_origin = origin

    def _start_sync_watcher_unlocked(self) -> None:
        if self._sync_thread is not None and self._sync_thread.is_alive() and not self._sync_stop.is_set():
            return
        ev = threading.Event()
        self._sync_stop = ev
        self._sync_thread = start_dock_sync_thread(
            name="costume-dock-sync",
            lock=self._lock,
            stop_event=ev,
            is_running=self.is_running,
            get_window_ref=lambda: self._window_ref,
            is_docked=lambda: self._docked,
            get_last_origin=lambda: self._last_parent_origin,
            on_reposition=self._apply_window_placement_unlocked,
            on_parent_closed=self._terminate_unlocked,
        )

    def _terminate_unlocked(self) -> None:
        self._sync_stop.set()
        self._sync_thread = None
        if self._proc is not None and self._proc.poll() is None:
            try:
                self._http_call("/quit", {}, timeout=1.0)
            except Exception:
                pass
            try:
                self._proc.wait(timeout=1.5)
            except Exception:
                try:
                    self._proc.terminate()
                except OSError:
                    pass
        self._proc = None
        self._ipc_port = 0
        self._ipc_token = ""
        self._unity_hwnd = 0
        self._applied_docked = None
        self._core_ready = False

    def stop(self) -> None:
        self._dl_cancel.set()
        with self._lock:
            self._terminate_unlocked()
