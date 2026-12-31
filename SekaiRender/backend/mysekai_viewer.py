"""Interactive MySEKAI Chibi & Interactive Furniture session manager, Win32 viewport docker, and IPC bridge."""

from __future__ import annotations

import json
import os
import subprocess
import threading
import time
from pathlib import Path
from typing import Any, Callable

import UnityPy

from .bundle_retarget import WIN64_BUNDLES_DIR, ensure_win64_bundles
from .config import AUDIO_DIR, BUNDLES_DIR, DATA_DIR, OUTPUT_DIR, THUMBS_DIR, UNITY_FALLBACK_VERSION, ensure_dirs, find_standalone_player
from .story_audio import decode_story_audio_bundle_with_meta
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
from .downloader import download_bundles
from .mysekai_catalog import MysekaiCatalog

ProgressCallback = Callable[[dict[str, Any]], None]
MYSEKAI_CONFIG_PATH = DATA_DIR / "mysekai_config.json"
MYSEKAI_GROUND_DIR = THUMBS_DIR / "mysekai_ground"

_GROUND_TEXTURE_SOURCES: dict[str, tuple[str, str, int]] = {
    "grass": ("mysekai/site/field/home", "tex_site_base_homesite_grass01", 512),
    "room": ("mysekai/site/field/my_room_asset/skin/ext0001", "tex_ext0001_floor_floor1_uvset1_1", 512),
}


def _ensure_ground_texture(kind: str, cancel_event: threading.Event | None = None) -> str:
    """Lazily extract the official in-game MySEKAI grass or wood house floor texture to a cached PNG."""
    spec = _GROUND_TEXTURE_SOURCES.get(kind)
    if not spec:
        return ""
    MYSEKAI_GROUND_DIR.mkdir(parents=True, exist_ok=True)
    out_p = MYSEKAI_GROUND_DIR / f"{kind}.png"
    if out_p.is_file() and out_p.stat().st_size > 1024:
        return str(out_p.resolve())

    bundle_rel, tex_name, max_side = spec
    bp = BUNDLES_DIR / bundle_rel
    if not bp.is_file():
        try:
            dl = download_bundles([bundle_rel], workers=4, cancel_event=cancel_event)
            if not dl.get("ok") or not bp.is_file():
                return ""
        except Exception:
            return ""
    try:
        from PIL import Image

        UnityPy.config.FALLBACK_UNITY_VERSION = UNITY_FALLBACK_VERSION
        env = UnityPy.load(bp.read_bytes())
        target_lo = tex_name.lower()
        for obj in env.objects:
            if obj.type.name != "Texture2D":
                continue
            try:
                pname = str(obj.peek_name() or "").lower()
            except Exception:
                pname = ""
            if pname and pname != target_lo:
                continue
            tex = obj.read()
            if str(tex.m_Name or "").lower() != target_lo:
                continue
            img = tex.image
            if img is None:
                continue
            img = img.convert("RGB")
            if max_side > 0 and (img.width > max_side or img.height > max_side):
                img = img.resize((max_side, max_side), Image.Resampling.LANCZOS)
            tmp = out_p.with_suffix(".tmp")
            img.save(tmp, format="PNG", optimize=True)
            tmp.replace(out_p)
            return str(out_p.resolve())
    except Exception:
        pass
    return ""


class MysekaiViewerController:
    """Manages a live, reusable SekaiMvPlayer.exe instance in appMode='mysekai' with Win32 docking."""

    def __init__(self, mysekai_catalog: MysekaiCatalog) -> None:
        self._catalog = mysekai_catalog
        self._lock = threading.RLock()
        self._proc: subprocess.Popen[Any] | None = None
        self._ipc_port: int = 0
        self._ipc_token: str = ""
        self._unity_hwnd: int = 0
        self._window_ref: Any = None
        self._visible: bool = False
        self._docked: bool = True
        self._applied_docked: bool | None = None
        self._last_rect: tuple[int, int, int, int] = (0, 0, 640, 720)
        self._last_parent_origin: tuple[int, int] | None = None
        self._sync_stop = threading.Event()
        self._sync_thread: threading.Thread | None = None
        self._dl_cancel = threading.Event()
        self._shared_ready: bool = False
        self._active_unit_id: int = 0
        self._last_char_label: str = "chibi"

    def attach_window(self, window: Any) -> None:
        self._window_ref = window

    def is_running(self) -> bool:
        return self._proc is not None and self._proc.poll() is None

    def _http_call(self, path: str, payload: dict[str, Any] | None = None, timeout: float = 15.0) -> dict[str, Any]:
        return loopback_http_json(self._ipc_port, path, payload, token=self._ipc_token, timeout=timeout)

    def _expand_deps(self, roots: list[str]) -> list[str]:
        sizes = self._catalog._ab.sizes
        deps = self._catalog._ab.deps
        visited: set[str] = set()
        stack = [r for r in roots if r and r in sizes]
        while stack:
            cur = stack.pop()
            if cur in visited:
                continue
            visited.add(cur)
            for d in deps.get(cur) or []:
                # Skip mobile-compiled mysekai/shader (we rebind cleanly to desktop URP shaders in Unity)
                if d == "mysekai/shader":
                    continue
                if d in sizes and d not in visited:
                    stack.append(d)
        return sorted(visited)

    @staticmethod
    def _win64(rel: str) -> str:
        p = WIN64_BUNDLES_DIR / rel
        return str(p.resolve()) if rel and p.is_file() else ""

    def _ensure_bundles_ready(self, roots: list[str], on_progress: ProgressCallback | None = None, label: str = "MySEKAI") -> tuple[bool, list[str], str]:
        expanded = self._expand_deps(roots)
        missing = [b for b in expanded if not (BUNDLES_DIR / b).is_file()]
        if missing:
            if on_progress:
                on_progress({"stage": "mysekai", "percent": 25, "message": f"Downloading {len(missing)} {label} bundle(s)..."})
            dl = download_bundles(missing, workers=12, cancel_event=self._dl_cancel)
            if dl.get("cancelled"):
                return False, [], "Download cancelled by user."
            if not dl.get("ok"):
                return False, [], str(dl.get("error") or "Download failed")
        if self._dl_cancel.is_set():
            return False, [], "Download cancelled by user."
        if on_progress:
            on_progress({"stage": "mysekai", "percent": 65, "message": f"Preparing {label} 3D assets..."})
        ensure_win64_bundles(expanded, workers=8)
        return True, expanded, ""

    def load_chibi(self, req: dict[str, Any], on_progress: ProgressCallback | None = None) -> dict[str, Any]:
        """Download/retarget a MySEKAI chibi model + shared motion/settings bundles and show in live viewport."""
        ensure_dirs()
        self._catalog.ensure_loaded()
        with self._lock:
            self._dl_cancel.clear()
            unit_id = int(req.get("unitId") or 1)
            ch = self._catalog._chibis_by_unit.get(unit_id)
            if not ch:
                return {"ok": False, "error": f"Unknown MySEKAI character unit: {unit_id}"}

            roots = [ch["modelBundle"]]
            need_shared = (
                (not self._shared_ready)
                or (not (WIN64_BUNDLES_DIR / "mysekai/character_motion").is_file())
                or (not (WIN64_BUNDLES_DIR / "mysekai/character_settings").is_file())
            )
            if need_shared:
                roots.extend(["mysekai/character_motion", "mysekai/character_settings"])
            ok, expanded, err = self._ensure_bundles_ready(roots, on_progress=on_progress, label=ch["shortName"])
            if not ok:
                if self._dl_cancel.is_set():
                    return {"ok": False, "cancelled": True, "error": err or "Download cancelled by user."}
                return {"ok": False, "error": err}
            self._shared_ready = True
            self._active_unit_id = unit_id
            safe_slug = "".join(c if c.isalnum() else "_" for c in str(ch.get("shortName") or f"u{unit_id}")).strip("_").lower()
            self._last_char_label = safe_slug or f"u{unit_id}"

            # Ensure motion catalog rescans character_motion now that it's downloaded
            if (BUNDLES_DIR / "mysekai/character_motion").is_file():
                self._catalog._scan_character_motion_clips(BUNDLES_DIR / "mysekai/character_motion")

            char_deps = [self._win64(b) for b in expanded if b.startswith("mysekai/character/") and self._win64(b)]
            motion_win64 = self._win64("mysekai/character_motion")
            settings_win64 = self._win64("mysekai/character_settings")

            backdrop_key = str(req.get("backdrop") or "light").strip().lower()
            grass_tex = _ensure_ground_texture("grass", self._dl_cancel) if backdrop_key == "grass" else (
                str((MYSEKAI_GROUND_DIR / "grass.png").resolve()) if (MYSEKAI_GROUND_DIR / "grass.png").is_file() else ""
            )
            room_tex = _ensure_ground_texture("room", self._dl_cancel) if backdrop_key == "room" else (
                str((MYSEKAI_GROUND_DIR / "room.png").resolve()) if (MYSEKAI_GROUND_DIR / "room.png").is_file() else ""
            )

            load_payload = {
                "appMode": "mysekai",
                "ipcPort": int(self._ipc_port),
                "unitId": unit_id,
                "characterId": int(ch["characterId"]),
                "isMale": int(ch["characterId"]) in {11, 12, 13, 16, 23, 26},
                "name": ch["name"],
                "modelBundle": self._win64(ch["modelBundle"]),
                "depBundles": char_deps,
                "motionBundle": motion_win64,
                "settingsBundle": settings_win64,
                "idleMotion": ch["idleMotion"],
                "backdrop": backdrop_key,
                "grassTexPath": grass_tex,
                "roomTexPath": room_tex,
                "cameraPreset": str(req.get("cameraPreset") or "front"),
                "autoRotate": bool(req.get("autoRotate", False)),
            }

            if self.is_running():
                try:
                    res = self._http_call("/load", load_payload, timeout=20.0)
                    if on_progress:
                        on_progress({"stage": "mysekai", "percent": 100, "message": f"{ch['name']} ready."})
                    return {"ok": bool(res.get("ok", True)), "swapped": True, "error": res.get("error", "")}
                except Exception:
                    self._terminate_unlocked()

            player_exe = find_standalone_player()
            if not player_exe:
                return {"ok": False, "error": "Standalone SekaiMvPlayer.exe not found."}

            self._ipc_port = _pick_free_port()
            self._ipc_token = _generate_ipc_token()
            load_payload["ipcPort"] = int(self._ipc_port)
            load_payload["ipcToken"] = self._ipc_token
            MYSEKAI_CONFIG_PATH.write_text(json.dumps(load_payload, indent=2, ensure_ascii=False), encoding="utf-8")

            log_path = DATA_DIR / "mysekai_viewer.log"
            env = os.environ.copy()
            env["SEKAI_MV_CONFIG"] = str(MYSEKAI_CONFIG_PATH.resolve())

            can_dock = os.name == "nt" and self._docked and _get_pywebview_hwnd(self._window_ref) != 0
            cmd = [
                str(player_exe),
                "-force-glcore",
                "-screen-fullscreen", "0",
                "-screen-width", "640",
                "-screen-height", "720",
                "-logFile", str(log_path),
            ]
            if can_dock:
                cmd.append("-popupwindow")

            if on_progress:
                on_progress({"stage": "mysekai", "percent": 82, "message": "Starting MySEKAI 3D Viewport..."})

            popen_kwargs: dict[str, Any] = {"env": env}
            if os.name == "nt" and can_dock:
                si = subprocess.STARTUPINFO()
                si.dwFlags |= subprocess.STARTF_USESHOWWINDOW
                si.wShowWindow = _SW_HIDE
                popen_kwargs["startupinfo"] = si

            self._proc = subprocess.Popen(cmd, **popen_kwargs)
            self._unity_hwnd = 0

            deadline = time.monotonic() + 18.0
            ready = False
            while time.monotonic() < deadline:
                if self._proc.poll() is not None:
                    return {"ok": False, "error": f"MySEKAI viewer exited early (rc={self._proc.returncode}). Check data/mysekai_viewer.log."}
                if os.name == "nt" and can_dock and _USER32 is not None:
                    if not self._unity_hwnd:
                        h = _find_window_by_pid(self._proc.pid)
                        if h:
                            self._unity_hwnd = h
                            _USER32.ShowWindow(h, _SW_HIDE)
                    elif _USER32.IsWindow(self._unity_hwnd):
                        _USER32.ShowWindow(self._unity_hwnd, _SW_HIDE)
                try:
                    h_res = self._http_call("/health", None, timeout=1.0)
                    if h_res.get("ok"):
                        ready = True
                        break
                except Exception:
                    pass
                time.sleep(0.15)

            if not ready:
                self._terminate_unlocked()
                return {"ok": False, "error": "Timed out waiting for MySEKAI 3D Viewport."}

            if os.name == "nt":
                for _ in range(25):
                    if self._unity_hwnd and _USER32 is not None and _USER32.IsWindow(self._unity_hwnd):
                        break
                    h = _find_window_by_pid(self._proc.pid)
                    if h:
                        self._unity_hwnd = h
                        break
                    time.sleep(0.05)
                self._apply_dock_geometry_unlocked()
                self._start_sync_watcher_unlocked()

            if on_progress:
                on_progress({"stage": "mysekai", "percent": 100, "message": f"{ch['name']} ready."})
            return {"ok": True, "pid": self._proc.pid, "port": self._ipc_port}

    def play_motion(self, req: dict[str, Any]) -> dict[str, Any]:
        """Play a chibi motion (Idle / Walk / Run / Solo / Emote) and automatically despawn any active furniture."""
        with self._lock:
            self._dl_cancel.clear()
            if not self.is_running():
                return {"ok": False, "error": "MySEKAI viewport is not running."}
            try:
                return self._http_call("/motion", {
                    "clipBase": str(req.get("clipBase") or ""),
                    "eyePreset": str(req.get("eyePreset") or "normal"),
                    "mouthPreset": str(req.get("mouthPreset") or "normal01"),
                    "loop": bool(req.get("loop", True)),
                }, timeout=10.0)
            except Exception as exc:
                return {"ok": False, "error": str(exc)}

    def play_fixture(self, req: dict[str, Any], on_progress: ProgressCallback | None = None) -> dict[str, Any]:
        """Download/retarget a fixture + its timeline (+ optional companion chibis), spawn, and play synced."""
        ensure_dirs()
        self._catalog.ensure_loaded()
        with self._lock:
            self._dl_cancel.clear()
            if not self.is_running():
                return {"ok": False, "error": "MySEKAI viewport is not running."}
            fix_bundle = str(req.get("fixtureBundle") or "")
            tl_bundle = str(req.get("timelineBundle") or "")
            tl_name = str(req.get("timelineName") or "")
            fix_name = str(req.get("fixtureName") or "Furniture")
            if not fix_bundle or not tl_bundle:
                return {"ok": False, "error": "Missing fixtureBundle or timelineBundle."}

            raw_companions = req.get("companionUnitIds") or []
            companion_entries: list[dict[str, Any]] = []
            roots: list[str] = [fix_bundle, tl_bundle]
            for raw_uid in raw_companions[:3]:
                try:
                    c_uid = int(raw_uid)
                except (TypeError, ValueError):
                    continue
                if c_uid <= 0:
                    continue
                c_ch = self._catalog._chibis_by_unit.get(c_uid)
                if not c_ch:
                    continue
                roots.append(c_ch["modelBundle"])
                companion_entries.append({
                    "unitId": c_uid,
                    "characterId": int(c_ch["characterId"]),
                    "isMale": int(c_ch["characterId"]) in {11, 12, 13, 16, 23, 26},
                    "name": c_ch["name"],
                    "modelBundleRel": c_ch["modelBundle"],
                })

            ok, expanded, err = self._ensure_bundles_ready(roots, on_progress=on_progress, label=fix_name)
            if not ok:
                if self._dl_cancel.is_set():
                    return {"ok": False, "cancelled": True, "error": err or "Download cancelled by user."}
                return {"ok": False, "error": err}

            companions_payload: list[dict[str, Any]] = []
            for ce in companion_entries:
                mb = self._win64(ce["modelBundleRel"])
                if not mb:
                    continue
                companions_payload.append({
                    "unitId": ce["unitId"],
                    "characterId": ce["characterId"],
                    "isMale": ce["isMale"],
                    "name": ce["name"],
                    "modelBundle": mb,
                })

            dep_paths = [self._win64(b) for b in expanded if self._win64(b)]
            emoticon_paths, se_audio_map = self._prepare_fixture_extras(tl_bundle)
            try:
                res = self._http_call("/fixture", {
                    "fixtureName": fix_name,
                    "fixtureBundle": self._win64(fix_bundle),
                    "timelineBundle": self._win64(tl_bundle),
                    "timelineName": tl_name,
                    "depBundles": dep_paths,
                    "emoticonBundles": emoticon_paths,
                    "seAudioMap": se_audio_map,
                    "companions": companions_payload,
                    "desiredSlots": 1 + len(companions_payload),
                    "surface": str(req.get("surface") or "ground"),
                    "loop": bool(req.get("loop", False)),
                }, timeout=25.0)
                if on_progress:
                    cast_suffix = f" ({1 + len(companions_payload)}P)" if companions_payload else ""
                    on_progress({"stage": "mysekai", "percent": 100, "message": f"Playing: {fix_name}{cast_suffix}"})
                return res
            except Exception as exc:
                return {"ok": False, "error": str(exc)}

    def _prepare_fixture_extras(self, tl_bundle: str) -> tuple[list[dict[str, str]], list[dict[str, str]]]:
        """Scan a fixture timeline bundle for referenced Emoticon prefabs & SE audio bundles and prepare them."""
        tl_path = BUNDLES_DIR / tl_bundle
        if not tl_path.is_file():
            return [], []

        sizes = self._catalog._ab.sizes
        emoticon_names: set[str] = set()
        se_bundles: set[str] = set()
        try:
            UnityPy.config.FALLBACK_UNITY_VERSION = UNITY_FALLBACK_VERSION
            env = UnityPy.load(str(tl_path))
            for obj in env.objects:
                if obj.type.name != "MonoBehaviour":
                    continue
                try:
                    t = obj.read_typetree()
                except Exception:
                    continue
                em_list = t.get("EmoticonNames") or t.get("EmoticonNameList")
                if isinstance(em_list, list) and em_list:
                    idx = int(t.get("SelectIndex", -1))
                    if 0 <= idx < len(em_list) and em_list[idx]:
                        emoticon_names.add(str(em_list[idx]).strip())
                se_ab = t.get("_assetBundleName")
                if isinstance(se_ab, str) and se_ab.strip():
                    rel = se_ab.strip().replace("\\", "/").lower()
                    if rel in sizes:
                        se_bundles.add(rel)
                    elif f"mysekai/sound/se/fixture/{rel}" in sizes:
                        se_bundles.add(f"mysekai/sound/se/fixture/{rel}")
        except Exception:
            return [], []

        em_rels = [f"mysekai/effect/emoticon/{n}" for n in sorted(emoticon_names) if f"mysekai/effect/emoticon/{n}" in sizes]
        extra_roots = em_rels + sorted(se_bundles)
        if extra_roots:
            try:
                ok, _exp, _err = self._ensure_bundles_ready(extra_roots, on_progress=None, label="FX/SE")
                if not ok:
                    pass
            except Exception:
                pass

        emoticon_entries: list[dict[str, str]] = []
        for n in sorted(emoticon_names):
            rel = f"mysekai/effect/emoticon/{n}"
            w = self._win64(rel)
            if w:
                emoticon_entries.append({"name": n, "path": w})

        se_entries: list[dict[str, str]] = []
        seen_cues: set[str] = set()
        for rel in sorted(se_bundles):
            try:
                out_dir = AUDIO_DIR / "mysekai_se" / Path(rel).name
                cues, _loops = decode_story_audio_bundle_with_meta(rel, out_dir)
                for cname, wav_p in cues.items():
                    key = cname.strip()
                    if key and key.lower() not in seen_cues:
                        seen_cues.add(key.lower())
                        se_entries.append({"key": key, "path": wav_p})
            except Exception:
                continue

        return emoticon_entries, se_entries

    def set_camera(self, preset: str | None = None, auto_rotate: bool | None = None) -> dict[str, Any]:
        with self._lock:
            self._dl_cancel.clear()
            if not self.is_running():
                return {"ok": False, "error": "MySEKAI viewport is not running."}
            body: dict[str, Any] = {
                "preset": str(preset) if preset is not None else "",
                "autoRotate": (1 if auto_rotate else 0) if auto_rotate is not None else -1,
            }
            try:
                return self._http_call("/camera", body, timeout=5.0)
            except Exception as exc:
                return {"ok": False, "error": str(exc)}

    def set_backdrop(self, backdrop: str) -> dict[str, Any]:
        with self._lock:
            self._dl_cancel.clear()
            if not self.is_running():
                return {"ok": False, "error": "MySEKAI viewport is not running."}
            key = str(backdrop or "light").strip().lower()
            tex_path = _ensure_ground_texture(key, self._dl_cancel) if key in _GROUND_TEXTURE_SOURCES else ""
            try:
                return self._http_call(
                    "/backdrop",
                    {"backdrop": key, "texturePath": tex_path},
                    timeout=10.0,
                )
            except Exception as exc:
                return {"ok": False, "error": str(exc)}

    def replay(self) -> dict[str, Any]:
        """Replay the currently active furniture interaction or chibi motion from t=0."""
        with self._lock:
            self._dl_cancel.clear()
            if not self.is_running():
                return {"ok": False, "error": "MySEKAI viewport is not running."}
            try:
                return self._http_call("/replay", {}, timeout=10.0)
            except Exception as exc:
                return {"ok": False, "error": str(exc)}

    def take_snapshot(self, transparent: bool = False) -> dict[str, Any]:
        """Save a 1920x1080 PNG snapshot of the live MySEKAI 3D viewport to output/."""
        with self._lock:
            self._dl_cancel.clear()
            if not self.is_running():
                return {"ok": False, "error": "MySEKAI viewport is not running."}
            ensure_dirs()
            tag = "_transparent" if transparent else ""
            out_path = OUTPUT_DIR / f"mysekai_{self._last_char_label}_{int(time.time())}{tag}.png"
            try:
                res = self._http_call(
                    "/screenshot",
                    {"outputPath": str(out_path.resolve()), "width": 1920, "height": 1080, "transparent": bool(transparent)},
                    timeout=15.0,
                )
                if res.get("ok") and out_path.is_file():
                    return {"ok": True, "outputPath": str(out_path.resolve()), "filename": out_path.name}
                return {"ok": False, "error": res.get("error", "snapshot failed")}
            except Exception as exc:
                return {"ok": False, "error": str(exc)}

    def set_viewport_bounds(
        self,
        x: int,
        y: int,
        width: int,
        height: int,
        visible: bool = True,
        docked: bool | None = None,
    ) -> dict[str, Any]:
        with self._lock:
            self._last_rect = (int(x), int(y), max(120, int(width)), max(120, int(height)))
            self._visible = bool(visible)
            if docked is not None:
                self._docked = bool(docked)
            if self.is_running() and os.name == "nt":
                self._apply_dock_geometry_unlocked()
            return {"ok": True, "docked": self._docked, "visible": self._visible, "running": self.is_running()}

    def _apply_dock_geometry_unlocked(self) -> None:
        if os.name != "nt" or _USER32 is None or not self.is_running():
            return
        if not self._unity_hwnd or not _USER32.IsWindow(self._unity_hwnd):
            self._unity_hwnd = _find_window_by_pid(self._proc.pid if self._proc else 0)
        hwnd = self._unity_hwnd
        if not hwnd:
            return
        parent_hwnd = _get_pywebview_hwnd(self._window_ref)
        screen_rect: tuple[int, int, int, int] | None = None
        if parent_hwnd:
            ox, oy = get_client_origin(parent_hwnd)
            cx, cy, cw, ch = self._last_rect
            screen_rect = (ox + cx, oy + cy, cw, ch)

        self._applied_docked, origin = apply_win32_dock_placement(
            hwnd=hwnd,
            parent_hwnd=parent_hwnd,
            docked=self._docked,
            applied_docked=self._applied_docked,
            visible=self._visible,
            screen_rect=screen_rect,
            popout_title="SekaiRender — MySEKAI Chibi Viewer",
            focus_on_popout=False,
        )
        if origin is not None:
            self._last_parent_origin = origin

    def _start_sync_watcher_unlocked(self) -> None:
        if self._sync_thread is not None and self._sync_thread.is_alive() and not self._sync_stop.is_set():
            return
        ev = threading.Event()
        self._sync_stop = ev
        self._sync_thread = start_dock_sync_thread(
            name="mysekai-dock-sync",
            lock=self._lock,
            stop_event=ev,
            is_running=self.is_running,
            get_window_ref=lambda: self._window_ref,
            is_docked=lambda: self._docked,
            get_last_origin=lambda: self._last_parent_origin,
            on_reposition=self._apply_dock_geometry_unlocked,
            on_parent_closed=self._terminate_unlocked,
        )

    def _terminate_unlocked(self) -> None:
        self._sync_stop.set()
        self._sync_thread = None
        if self._proc is not None:
            try:
                if self._proc.poll() is None and self._ipc_port:
                    try:
                        self._http_call("/quit", {}, timeout=1.0)
                    except Exception:
                        pass
                    try:
                        self._proc.wait(timeout=1.5)
                    except Exception:
                        self._proc.terminate()
            except Exception:
                pass
            self._proc = None
        self._unity_hwnd = 0
        self._ipc_port = 0
        self._ipc_token = ""
        self._applied_docked = None
        self._shared_ready = False

    def stop(self) -> dict[str, Any]:
        self._dl_cancel.set()
        with self._lock:
            self._terminate_unlocked()
            return {"ok": True}
