"""Interactive 3D Costume Viewer session manager, Win32 viewport docker, and loopback IPC bridge."""

from __future__ import annotations

import ctypes
import ctypes.wintypes as wt
import json
import os
import re
import socket
import subprocess
import threading
import time
import urllib.request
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

ProgressCallback = Callable[[dict[str, Any]], None]
COSTUME_CONFIG_PATH = DATA_DIR / "costume_config.json"

# Win32 window styling constants for pixel-exact docked borderless viewport
_GWL_STYLE = -16
_GWL_EXSTYLE = -20
_GWLP_HWNDPARENT = -8
_WS_CAPTION = 0x00C00000
_WS_THICKFRAME = 0x00040000
_WS_MINIMIZEBOX = 0x00020000
_WS_MAXIMIZEBOX = 0x00010000
_WS_SYSMENU = 0x00080000
_WS_POPUP = 0x80000000
_WS_OVERLAPPEDWINDOW = 0x00CF0000
_WS_EX_APPWINDOW = 0x00040000
_WS_EX_TOOLWINDOW = 0x00000080
_SWP_NOACTIVATE = 0x0010
_SWP_FRAMECHANGED = 0x0020
_SWP_SHOWWINDOW = 0x0040
_SWP_HIDEWINDOW = 0x0080
_SWP_NOZORDER = 0x0004
_SWP_NOMOVE = 0x0002
_SWP_NOSIZE = 0x0001
_HWND_TOP = 0
_SW_HIDE = 0
_SW_SHOW = 5
_SW_RESTORE = 9

if os.name == "nt":
    _LRESULT = ctypes.c_ssize_t
    _USER32 = ctypes.WinDLL("user32", use_last_error=True)
    _USER32.GetWindowLongPtrW.argtypes = [wt.HWND, ctypes.c_int]
    _USER32.GetWindowLongPtrW.restype = _LRESULT
    _USER32.SetWindowLongPtrW.argtypes = [wt.HWND, ctypes.c_int, _LRESULT]
    _USER32.SetWindowLongPtrW.restype = _LRESULT
    _USER32.SetWindowPos.argtypes = [wt.HWND, wt.HWND, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, wt.UINT]
    _USER32.SetWindowPos.restype = wt.BOOL
    _USER32.ShowWindow.argtypes = [wt.HWND, ctypes.c_int]
    _USER32.ShowWindow.restype = wt.BOOL
    _USER32.SetForegroundWindow.argtypes = [wt.HWND]
    _USER32.SetForegroundWindow.restype = wt.BOOL
    _USER32.IsIconic.argtypes = [wt.HWND]
    _USER32.IsIconic.restype = wt.BOOL
    _USER32.IsWindow.argtypes = [wt.HWND]
    _USER32.IsWindow.restype = wt.BOOL
    _USER32.ClientToScreen.argtypes = [wt.HWND, ctypes.POINTER(wt.POINT)]
    _USER32.ClientToScreen.restype = wt.BOOL
    _USER32.GetWindowRect.argtypes = [wt.HWND, ctypes.POINTER(wt.RECT)]
    _USER32.GetWindowRect.restype = wt.BOOL
    _USER32.SetWindowTextW.argtypes = [wt.HWND, wt.LPCWSTR]
    _USER32.SetWindowTextW.restype = wt.BOOL
    _USER32.FindWindowW.argtypes = [wt.LPCWSTR, wt.LPCWSTR]
    _USER32.FindWindowW.restype = wt.HWND
    _USER32.GetWindowThreadProcessId.argtypes = [wt.HWND, ctypes.POINTER(wt.DWORD)]
    _USER32.GetWindowThreadProcessId.restype = wt.DWORD
    _USER32.GetClassNameW.argtypes = [wt.HWND, wt.LPWSTR, ctypes.c_int]
    _USER32.GetClassNameW.restype = ctypes.c_int
else:
    _USER32 = None


def _pick_free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.bind(("127.0.0.1", 0))
        return int(s.getsockname()[1])


def _find_window_by_pid(pid: int) -> int:
    if os.name != "nt" or _USER32 is None or pid <= 0:
        return 0
    found: list[int] = []

    @ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
    def _cb(hwnd: int, _lparam: int) -> bool:
        proc_id = wt.DWORD(0)
        _USER32.GetWindowThreadProcessId(hwnd, ctypes.byref(proc_id))
        if proc_id.value == pid and _USER32.IsWindow(hwnd):
            cls_buf = ctypes.create_unicode_buffer(128)
            _USER32.GetClassNameW(hwnd, cls_buf, 128)
            if cls_buf.value == "UnityWndClass":
                found.append(int(hwnd))
                return False
        return True

    _USER32.EnumWindows(_cb, 0)
    return found[0] if found else 0


def _get_pywebview_hwnd(window: Any) -> int:
    if os.name != "nt" or _USER32 is None or window is None:
        return 0
    try:
        native = getattr(window, "native", None)
        if native is not None and hasattr(native, "Handle"):
            return int(native.Handle.ToInt64())
    except Exception:
        pass
    try:
        return int(_USER32.FindWindowW(None, "SekaiRender") or 0)
    except Exception:
        return 0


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
        self._unity_hwnd: int = 0
        self._window_ref: Any = None
        self._docked: bool = True
        self._applied_docked: bool | None = None
        self._visible: bool = False
        self._last_rect: dict[str, float] | None = None
        self._last_parent_origin: tuple[int, int] | None = None
        self._sync_stop = threading.Event()
        self._sync_thread: threading.Thread | None = None
        self._core_ready = False
        self._last_char_label = "miku"

    def attach_window(self, window: Any) -> None:
        self._window_ref = window

    def is_running(self) -> bool:
        return self._proc is not None and self._proc.poll() is None and self._ipc_port > 0

    def _http_call(self, endpoint: str, payload: dict[str, Any] | None = None, timeout: float = 15.0) -> dict[str, Any]:
        if self._ipc_port <= 0:
            return {"ok": False, "error": "Costume viewer IPC not started"}
        url = f"http://127.0.0.1:{self._ipc_port}{endpoint}"
        data = json.dumps(payload, ensure_ascii=False).encode("utf-8") if payload is not None else None
        req = urllib.request.Request(
            url,
            data=data,
            headers={"Content-Type": "application/json; charset=utf-8"} if data is not None else {},
            method="POST" if data is not None else "GET",
        )
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return json.loads(resp.read().decode("utf-8"))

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
                dl = download_bundles(missing, workers=12)
                if not dl.get("ok"):
                    return dl

            if on_progress:
                on_progress({"stage": "costume", "percent": 65, "message": "Preparing 3D costume textures..."})
            retarget_list = all_rels if not self._core_ready else char_rels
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
        want_dock = bool(self._docked and parent_hwnd != 0)
        mode_changed = (self._applied_docked is None) or (self._applied_docked != want_dock)

        if not want_dock:
            # Undocked standalone resizable window with real title bar & taskbar button
            if mode_changed:
                cur_rc = wt.RECT()
                has_rc = bool(_USER32.GetWindowRect(self._unity_hwnd, ctypes.byref(cur_rc)))
                pop_x = max(40, int(cur_rc.left) + 48) if has_rc else 120
                pop_y = max(40, int(cur_rc.top) + 32) if has_rc else 80
                pop_w = max(760, int(cur_rc.right - cur_rc.left)) if has_rc else 820
                pop_h = max(780, int(cur_rc.bottom - cur_rc.top)) if has_rc else 840

                _USER32.ShowWindow(self._unity_hwnd, _SW_HIDE)
                style = _USER32.GetWindowLongPtrW(self._unity_hwnd, _GWL_STYLE)
                new_style = (style & ~_WS_POPUP) | _WS_OVERLAPPEDWINDOW
                _USER32.SetWindowLongPtrW(self._unity_hwnd, _GWL_STYLE, new_style)
                ex = _USER32.GetWindowLongPtrW(self._unity_hwnd, _GWL_EXSTYLE)
                _USER32.SetWindowLongPtrW(self._unity_hwnd, _GWL_EXSTYLE, (ex & ~_WS_EX_TOOLWINDOW) | _WS_EX_APPWINDOW)
                _USER32.SetWindowLongPtrW(self._unity_hwnd, _GWLP_HWNDPARENT, 0)
                _USER32.SetWindowTextW(self._unity_hwnd, "SekaiRender — 3D Costume Viewer")
                self._applied_docked = False
                if self._visible:
                    _USER32.SetWindowPos(
                        self._unity_hwnd,
                        _HWND_TOP,
                        pop_x,
                        pop_y,
                        pop_w,
                        pop_h,
                        _SWP_FRAMECHANGED | _SWP_SHOWWINDOW,
                    )
                    _USER32.ShowWindow(self._unity_hwnd, _SW_RESTORE)
                    _USER32.SetForegroundWindow(self._unity_hwnd)
                else:
                    _USER32.SetWindowPos(
                        self._unity_hwnd,
                        0,
                        pop_x,
                        pop_y,
                        pop_w,
                        pop_h,
                        _SWP_NOACTIVATE | _SWP_NOZORDER | _SWP_FRAMECHANGED | _SWP_HIDEWINDOW,
                    )
            else:
                # Preserve user's dragged position/size while popped out; only toggle visibility
                _USER32.ShowWindow(self._unity_hwnd, _SW_SHOW if self._visible else _SW_HIDE)
            return

        # Docked borderless owned window locked to exact physical pixels of #costumeViewportHost
        is_iconic = bool(_USER32.IsIconic(parent_hwnd))
        if not self._visible or is_iconic or not self._last_rect or self._last_rect["width"] < 60 or self._last_rect["height"] < 60:
            _USER32.ShowWindow(self._unity_hwnd, _SW_HIDE)
            return

        pt = wt.POINT(0, 0)
        _USER32.ClientToScreen(parent_hwnd, ctypes.byref(pt))
        self._last_parent_origin = (int(pt.x), int(pt.y))

        dpr = max(0.5, self._last_rect["dpr"])
        x = int(pt.x) + int(round(self._last_rect["left"] * dpr))
        y = int(pt.y) + int(round(self._last_rect["top"] * dpr))
        w = max(120, int(round(self._last_rect["width"] * dpr)))
        h = max(120, int(round(self._last_rect["height"] * dpr)))

        style = _USER32.GetWindowLongPtrW(self._unity_hwnd, _GWL_STYLE)
        borderless = (style & ~(_WS_CAPTION | _WS_THICKFRAME | _WS_MINIMIZEBOX | _WS_MAXIMIZEBOX | _WS_SYSMENU)) | _WS_POPUP
        if mode_changed or borderless != style:
            if mode_changed:
                _USER32.ShowWindow(self._unity_hwnd, _SW_HIDE)
            _USER32.SetWindowLongPtrW(self._unity_hwnd, _GWL_STYLE, borderless)
            ex = _USER32.GetWindowLongPtrW(self._unity_hwnd, _GWL_EXSTYLE)
            _USER32.SetWindowLongPtrW(self._unity_hwnd, _GWL_EXSTYLE, (ex & ~_WS_EX_APPWINDOW) | _WS_EX_TOOLWINDOW)
        if _USER32.GetWindowLongPtrW(self._unity_hwnd, _GWLP_HWNDPARENT) != parent_hwnd:
            _USER32.SetWindowLongPtrW(self._unity_hwnd, _GWLP_HWNDPARENT, parent_hwnd)

        self._applied_docked = True
        _USER32.SetWindowPos(
            self._unity_hwnd,
            _HWND_TOP,
            x,
            y,
            w,
            h,
            _SWP_NOACTIVATE | _SWP_FRAMECHANGED | _SWP_SHOWWINDOW,
        )

    def _start_sync_watcher_unlocked(self) -> None:
        if self._sync_thread is not None and self._sync_thread.is_alive():
            return
        self._sync_stop.clear()

        def _loop() -> None:
            last_iconic = False
            while not self._sync_stop.wait(0.06):
                with self._lock:
                    if not self.is_running():
                        break
                    if _USER32 is None:
                        continue
                    parent_hwnd = _get_pywebview_hwnd(self._window_ref)
                    if self._window_ref is not None and (not parent_hwnd or not _USER32.IsWindow(parent_hwnd)):
                        # Host window was destroyed — terminate child Unity player immediately so it never stays stuck
                        self._terminate_unlocked()
                        break
                    if not self._docked or not parent_hwnd:
                        continue
                    iconic = bool(_USER32.IsIconic(parent_hwnd))
                    pt = wt.POINT(0, 0)
                    _USER32.ClientToScreen(parent_hwnd, ctypes.byref(pt))
                    origin = (int(pt.x), int(pt.y))
                    if iconic != last_iconic or origin != self._last_parent_origin:
                        last_iconic = iconic
                        self._apply_window_placement_unlocked()

        self._sync_thread = threading.Thread(target=_loop, name="costume-dock-sync", daemon=True)
        self._sync_thread.start()

    def _terminate_unlocked(self) -> None:
        self._sync_stop.set()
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
        self._unity_hwnd = 0
        self._applied_docked = None

    def stop(self) -> None:
        with self._lock:
            self._terminate_unlocked()
