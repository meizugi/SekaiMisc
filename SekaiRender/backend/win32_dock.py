"""Shared Win32 HWND docking helpers and loopback port picker for embedded Unity viewports."""

from __future__ import annotations

import ctypes
import os
import socket
import threading
from typing import Any, Callable

if os.name == "nt":
    import ctypes.wintypes as wt
else:
    wt = None  # type: ignore[assignment]

# Win32 window styling constants for pixel-exact docked borderless viewports
GWL_STYLE = -16
GWL_EXSTYLE = -20
GWLP_HWNDPARENT = -8
WS_CAPTION = 0x00C00000
WS_THICKFRAME = 0x00040000
WS_MINIMIZEBOX = 0x00020000
WS_MAXIMIZEBOX = 0x00010000
WS_SYSMENU = 0x00080000
WS_POPUP = 0x80000000
WS_OVERLAPPEDWINDOW = 0x00CF0000
WS_EX_APPWINDOW = 0x00040000
WS_EX_TOOLWINDOW = 0x00000080
SWP_NOACTIVATE = 0x0010
SWP_FRAMECHANGED = 0x0020
SWP_SHOWWINDOW = 0x0040
SWP_HIDEWINDOW = 0x0080
SWP_NOZORDER = 0x0004
SWP_NOMOVE = 0x0002
SWP_NOSIZE = 0x0001
HWND_TOP = 0
SW_HIDE = 0
SW_SHOW = 5
SW_RESTORE = 9

if os.name == "nt":
    _LRESULT = ctypes.c_ssize_t
    USER32 = ctypes.WinDLL("user32", use_last_error=True)
    USER32.GetWindowLongPtrW.argtypes = [wt.HWND, ctypes.c_int]
    USER32.GetWindowLongPtrW.restype = _LRESULT
    USER32.SetWindowLongPtrW.argtypes = [wt.HWND, ctypes.c_int, _LRESULT]
    USER32.SetWindowLongPtrW.restype = _LRESULT
    USER32.SetWindowPos.argtypes = [wt.HWND, wt.HWND, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, wt.UINT]
    USER32.SetWindowPos.restype = wt.BOOL
    USER32.ShowWindow.argtypes = [wt.HWND, ctypes.c_int]
    USER32.ShowWindow.restype = wt.BOOL
    USER32.SetForegroundWindow.argtypes = [wt.HWND]
    USER32.SetForegroundWindow.restype = wt.BOOL
    USER32.IsIconic.argtypes = [wt.HWND]
    USER32.IsIconic.restype = wt.BOOL
    USER32.IsWindow.argtypes = [wt.HWND]
    USER32.IsWindow.restype = wt.BOOL
    USER32.ClientToScreen.argtypes = [wt.HWND, ctypes.POINTER(wt.POINT)]
    USER32.ClientToScreen.restype = wt.BOOL
    USER32.GetWindowRect.argtypes = [wt.HWND, ctypes.POINTER(wt.RECT)]
    USER32.GetWindowRect.restype = wt.BOOL
    USER32.SetWindowTextW.argtypes = [wt.HWND, wt.LPCWSTR]
    USER32.SetWindowTextW.restype = wt.BOOL
    USER32.FindWindowW.argtypes = [wt.LPCWSTR, wt.LPCWSTR]
    USER32.FindWindowW.restype = wt.HWND
    USER32.GetWindowThreadProcessId.argtypes = [wt.HWND, ctypes.POINTER(wt.DWORD)]
    USER32.GetWindowThreadProcessId.restype = wt.DWORD
    USER32.GetClassNameW.argtypes = [wt.HWND, wt.LPWSTR, ctypes.c_int]
    USER32.GetClassNameW.restype = ctypes.c_int
else:
    USER32 = None


def pick_free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.bind(("127.0.0.1", 0))
        return int(s.getsockname()[1])


def find_window_by_pid(pid: int) -> int:
    if os.name != "nt" or USER32 is None or pid <= 0:
        return 0
    found: list[int] = []

    @ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
    def _cb(hwnd: int, _lparam: int) -> bool:
        proc_id = wt.DWORD(0)
        USER32.GetWindowThreadProcessId(hwnd, ctypes.byref(proc_id))
        if proc_id.value == pid and USER32.IsWindow(hwnd):
            cls_buf = ctypes.create_unicode_buffer(128)
            USER32.GetClassNameW(hwnd, cls_buf, 128)
            if cls_buf.value == "UnityWndClass":
                found.append(int(hwnd))
                return False
        return True

    USER32.EnumWindows(_cb, 0)
    return found[0] if found else 0


def get_pywebview_hwnd(window: Any) -> int:
    if os.name != "nt" or USER32 is None or window is None:
        return 0
    try:
        native = getattr(window, "native", None)
        if native is not None and hasattr(native, "Handle"):
            return int(native.Handle.ToInt64())
    except Exception:
        pass
    try:
        return int(USER32.FindWindowW(None, "SekaiRender") or 0)
    except Exception:
        return 0


def get_client_origin(hwnd: int) -> tuple[int, int]:
    if os.name != "nt" or USER32 is None or not hwnd:
        return (0, 0)
    pt = wt.POINT(0, 0)
    USER32.ClientToScreen(hwnd, ctypes.byref(pt))
    return (int(pt.x), int(pt.y))


def start_dock_sync_thread(
    *,
    name: str,
    lock: Any,
    stop_event: threading.Event,
    is_running: Callable[[], bool],
    get_window_ref: Callable[[], Any],
    is_docked: Callable[[], bool],
    get_last_origin: Callable[[], tuple[int, int] | None],
    on_reposition: Callable[[], None],
    on_parent_closed: Callable[[], None],
) -> threading.Thread:
    """Keep a docked borderless Unity HWND locked to its PyWebView host window during moves/minimizes."""
    stop_event.clear()

    def _loop() -> None:
        last_iconic = False
        while not stop_event.wait(0.06):
            with lock:
                if not is_running():
                    break
                if USER32 is None:
                    continue
                wref = get_window_ref()
                parent_hwnd = get_pywebview_hwnd(wref)
                if wref is not None and (not parent_hwnd or not USER32.IsWindow(parent_hwnd)):
                    on_parent_closed()
                    break
                if not is_docked() or not parent_hwnd:
                    continue
                iconic = bool(USER32.IsIconic(parent_hwnd))
                origin = get_client_origin(parent_hwnd)
                if iconic != last_iconic or origin != get_last_origin():
                    last_iconic = iconic
                    on_reposition()

    t = threading.Thread(target=_loop, name=name, daemon=True)
    t.start()
    return t
