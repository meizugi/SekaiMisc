"""Startup environment & dependency preflight checks for SekaiRender (Windows).

Verifies before PyWebView opens:
  1. Microsoft Edge WebView2 Runtime + .NET Framework 4.6.2+ (prevents broken IE11/MSHTML fallback)
  2. Real OpenGL GPU driver & version via Win32 WGL probe (catches missing GPU drivers / GDI Generic)
  3. Visual C++ x64 runtime DLLs (vcruntime140.dll / msvcp140.dll)
  4. Core UI files, standalone Unity player, FFmpeg, vgmstream-cli, and writable data/output paths
"""

from __future__ import annotations

import ctypes
import os
import platform
import re
import shutil
import subprocess
import sys
import webbrowser
from pathlib import Path
from typing import Any

if os.name == "nt":
    from ctypes import wintypes
else:
    wintypes = None  # type: ignore[assignment]

from .config import (
    ABCACHE_PATH,
    DATA_DIR,
    IS_FROZEN,
    OUTPUT_DIR,
    UI_DIR,
    VGMSTREAM_CLI_EXE,
    find_ffmpeg_exe,
    find_standalone_player,
    find_vgmstream_cli,
)

WEBVIEW2_DOWNLOAD_URL = "https://go.microsoft.com/fwlink/p/?LinkId=2124703"
VCREDIST_DOWNLOAD_URL = "https://aka.ms/vs/17/release/vc_redist.x64.exe"

_WEBVIEW2_CLIENT_KEYS = (
    ("{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}", "Edge WebView2 Runtime"),
    ("{2CD8A007-E189-409D-A2C8-9AF4EF3C72AA}", "Edge WebView2 Beta"),
    ("{0D50BFEC-CD6A-4F9A-964C-C7416E3ACB10}", "Edge WebView2 Dev"),
    ("{65C35B14-6C1D-4122-AC46-7148CC9D6497}", "Edge WebView2 Canary"),
)


def _version_gte(current: str, minimum: str) -> bool:
    try:
        cur = tuple(int(p) for p in current.strip().split("."))
        req = tuple(int(p) for p in minimum.strip().split("."))
        n = max(len(cur), len(req))
        cur += (0,) * (n - len(cur))
        req += (0,) * (n - len(req))
        return cur >= req
    except ValueError:
        return False


def check_webview2_runtime() -> dict[str, Any]:
    """Mirror pywebview's winforms._is_chromium() check to detect IE11/MSHTML fallback."""
    if os.name != "nt":
        return {"ok": True, "version": "non-windows", "netOk": True, "detail": "Non-Windows platform"}

    import winreg

    net_release = 0
    try:
        with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full") as k:
            net_release = int(winreg.QueryValueEx(k, "Release")[0])
    except OSError:
        net_release = 0
    net_ok = net_release >= 394802  # .NET Framework 4.6.2

    arch = platform.machine().lower()
    detected_ver = ""
    detected_name = ""
    for guid, label in _WEBVIEW2_CLIENT_KEYS:
        for hive_name, hive in (("HKCU", winreg.HKEY_CURRENT_USER), ("HKLM", winreg.HKEY_LOCAL_MACHINE)):
            sub = (
                rf"SOFTWARE\Microsoft\EdgeUpdate\Clients\{guid}"
                if (arch == "x86" or hive_name == "HKCU")
                else rf"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{guid}"
            )
            try:
                with winreg.OpenKey(hive, sub) as k:
                    pv = str(winreg.QueryValueEx(k, "pv")[0] or "").strip()
                    if pv and pv != "0.0.0.0" and _version_gte(pv, "86.0.622.0"):
                        detected_ver = pv
                        detected_name = label
                        break
            except OSError:
                continue
        if detected_ver:
            break

    ok = bool(net_ok and detected_ver)
    if not net_ok:
        detail = f".NET Framework 4.6.2+ required (detected release={net_release})."
    elif not detected_ver:
        detail = "Microsoft Edge WebView2 Runtime is not installed (app would fall back to broken IE11)."
    else:
        detail = f"{detected_name} v{detected_ver}"

    return {
        "ok": ok,
        "netOk": net_ok,
        "netRelease": net_release,
        "version": detected_ver,
        "detail": detail,
        "downloadUrl": WEBVIEW2_DOWNLOAD_URL,
    }


def _parse_gl_version(ver_str: str) -> tuple[int, int]:
    m = re.match(r"^\s*(\d+)\.(\d+)", ver_str or "")
    if not m:
        return (0, 0)
    return (int(m.group(1)), int(m.group(2)))


def check_opengl_driver() -> dict[str, Any]:
    """Probe the desktop OpenGL driver (WGL on Windows, glxinfo on Linux)."""
    if os.name != "nt":
        glxinfo = shutil.which("glxinfo")
        if glxinfo:
            try:
                res = subprocess.run([glxinfo, "-B"], capture_output=True, text=True, timeout=5)
                if res.returncode == 0:
                    vendor = renderer = version = ""
                    for line in res.stdout.splitlines():
                        ls = line.strip()
                        if ls.startswith("OpenGL vendor string:"):
                            vendor = ls.split(":", 1)[1].strip()
                        elif ls.startswith("OpenGL renderer string:"):
                            renderer = ls.split(":", 1)[1].strip()
                        elif ls.startswith("OpenGL core profile version string:") or (
                            not version and ls.startswith("OpenGL version string:")
                        ):
                            version = ls.split(":", 1)[1].strip()
                    maj, mn = _parse_gl_version(version)
                    is_sw = any(k in renderer.lower() for k in ("llvmpipe", "softpipe", "swrast"))
                    ok = (maj > 4 or (maj == 4 and mn >= 3)) and not is_sw
                    detail = f"{renderer or 'OpenGL'} ({version or 'unknown'})"
                    if is_sw:
                        detail += " — software renderer detected; install Mesa/NVIDIA GPU drivers for smooth 3D playback."
                    return {"ok": ok, "vendor": vendor, "renderer": renderer, "version": version, "major": maj, "minor": mn, "isSoftware": is_sw, "detail": detail}
            except Exception:
                pass
        return {"ok": True, "vendor": "", "renderer": "", "version": "", "major": 0, "minor": 0, "isSoftware": False, "detail": "OpenGL probe skipped (glxinfo not installed)"}

    class PIXELFORMATDESCRIPTOR(ctypes.Structure):
        _fields_ = [
            ("nSize", wintypes.WORD),
            ("nVersion", wintypes.WORD),
            ("dwFlags", wintypes.DWORD),
            ("iPixelType", ctypes.c_ubyte),
            ("cColorBits", ctypes.c_ubyte),
            ("cRedBits", ctypes.c_ubyte),
            ("cRedShift", ctypes.c_ubyte),
            ("cGreenBits", ctypes.c_ubyte),
            ("cGreenShift", ctypes.c_ubyte),
            ("cBlueBits", ctypes.c_ubyte),
            ("cBlueShift", ctypes.c_ubyte),
            ("cAlphaBits", ctypes.c_ubyte),
            ("cAlphaShift", ctypes.c_ubyte),
            ("cAccumBits", ctypes.c_ubyte),
            ("cAccumRedBits", ctypes.c_ubyte),
            ("cAccumGreenBits", ctypes.c_ubyte),
            ("cAccumBlueBits", ctypes.c_ubyte),
            ("cAccumAlphaBits", ctypes.c_ubyte),
            ("cDepthBits", ctypes.c_ubyte),
            ("cStencilBits", ctypes.c_ubyte),
            ("cAuxBuffers", ctypes.c_ubyte),
            ("iLayerType", ctypes.c_ubyte),
            ("bReserved", ctypes.c_ubyte),
            ("dwLayerMask", wintypes.DWORD),
            ("dwVisibleMask", wintypes.DWORD),
            ("dwDamageMask", wintypes.DWORD),
        ]

    user32 = ctypes.windll.user32
    gdi32 = ctypes.windll.gdi32
    try:
        opengl32 = ctypes.windll.opengl32
    except OSError as exc:
        return {"ok": False, "vendor": "", "renderer": "", "version": "", "major": 0, "minor": 0, "isSoftware": True, "detail": f"opengl32.dll unavailable: {exc}"}

    user32.CreateWindowExW.restype = wintypes.HWND
    user32.CreateWindowExW.argtypes = [
        wintypes.DWORD, wintypes.LPCWSTR, wintypes.LPCWSTR, wintypes.DWORD,
        ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int,
        wintypes.HWND, wintypes.HMENU, wintypes.HINSTANCE, wintypes.LPVOID,
    ]
    user32.GetDC.restype = wintypes.HDC
    user32.GetDC.argtypes = [wintypes.HWND]
    user32.ReleaseDC.argtypes = [wintypes.HWND, wintypes.HDC]
    user32.DestroyWindow.argtypes = [wintypes.HWND]

    gdi32.ChoosePixelFormat.argtypes = [wintypes.HDC, ctypes.POINTER(PIXELFORMATDESCRIPTOR)]
    gdi32.ChoosePixelFormat.restype = ctypes.c_int
    gdi32.SetPixelFormat.argtypes = [wintypes.HDC, ctypes.c_int, ctypes.POINTER(PIXELFORMATDESCRIPTOR)]
    gdi32.SetPixelFormat.restype = wintypes.BOOL

    opengl32.wglCreateContext.argtypes = [wintypes.HDC]
    opengl32.wglCreateContext.restype = wintypes.HANDLE
    opengl32.wglMakeCurrent.argtypes = [wintypes.HDC, wintypes.HANDLE]
    opengl32.wglMakeCurrent.restype = wintypes.BOOL
    opengl32.wglDeleteContext.argtypes = [wintypes.HANDLE]
    opengl32.wglDeleteContext.restype = wintypes.BOOL
    opengl32.glGetString.argtypes = [ctypes.c_uint]
    opengl32.glGetString.restype = ctypes.c_char_p

    GL_VENDOR = 0x1F00
    GL_RENDERER = 0x1F01
    GL_VERSION = 0x1F02
    PFD_DRAW_TO_WINDOW = 0x00000004
    PFD_SUPPORT_OPENGL = 0x00000020
    PFD_DOUBLEBUFFER = 0x00000001

    hwnd = None
    hdc = None
    hglrc = None
    try:
        # Use built-in "STATIC" window class so we don't need to register/unregister a WndClass
        hwnd = user32.CreateWindowExW(0, "STATIC", "SekaiGLProbe", 0, 0, 0, 1, 1, None, None, None, None)
        if not hwnd:
            return {"ok": False, "vendor": "", "renderer": "", "version": "", "major": 0, "minor": 0, "isSoftware": True, "detail": "Failed to create dummy probe window."}
        hdc = user32.GetDC(hwnd)
        if not hdc:
            return {"ok": False, "vendor": "", "renderer": "", "version": "", "major": 0, "minor": 0, "isSoftware": True, "detail": "Failed to acquire device context."}

        pfd = PIXELFORMATDESCRIPTOR()
        pfd.nSize = ctypes.sizeof(PIXELFORMATDESCRIPTOR)
        pfd.nVersion = 1
        pfd.dwFlags = PFD_DRAW_TO_WINDOW | PFD_SUPPORT_OPENGL | PFD_DOUBLEBUFFER
        pfd.iPixelType = 0  # PFD_TYPE_RGBA
        pfd.cColorBits = 32
        pfd.cDepthBits = 24
        pfd.cStencilBits = 8

        pf = gdi32.ChoosePixelFormat(hdc, ctypes.byref(pfd))
        if not pf or not gdi32.SetPixelFormat(hdc, pf, ctypes.byref(pfd)):
            return {"ok": False, "vendor": "", "renderer": "", "version": "", "major": 0, "minor": 0, "isSoftware": True, "detail": "OpenGL pixel format selection failed."}

        hglrc = opengl32.wglCreateContext(hdc)
        if not hglrc or not opengl32.wglMakeCurrent(hdc, hglrc):
            return {"ok": False, "vendor": "", "renderer": "", "version": "", "major": 0, "minor": 0, "isSoftware": True, "detail": "Failed to initialize OpenGL context (GPU driver may be missing)."}

        def _gl_str(enum_id: int) -> str:
            raw = opengl32.glGetString(enum_id)
            return raw.decode("utf-8", errors="replace").strip() if raw else ""

        vendor = _gl_str(GL_VENDOR)
        renderer = _gl_str(GL_RENDERER)
        version = _gl_str(GL_VERSION)
        major, minor = _parse_gl_version(version)
        low_rend = renderer.lower()
        is_software = ("gdi generic" in low_rend) or ("basic render driver" in low_rend) or ("llvmpipe" in low_rend)

        if is_software:
            ok = False
            detail = f"Software OpenGL fallback detected ({renderer}, OpenGL {version}). Install NVIDIA/AMD/Intel GPU drivers for 3D rendering."
        elif (major, minor) < (3, 3):
            ok = False
            detail = f"OpenGL {version} ({renderer}) is below OpenGL 3.3+; update your GPU driver for 3D rendering."
        else:
            ok = True
            advisory = " (OpenGL 4.5+ recommended)" if (major, minor) < (4, 5) else ""
            detail = f"OpenGL {major}.{minor} · {renderer}{advisory}"

        return {
            "ok": ok,
            "vendor": vendor,
            "renderer": renderer,
            "version": version,
            "major": major,
            "minor": minor,
            "isSoftware": is_software,
            "detail": detail,
        }
    except Exception as exc:
        return {"ok": False, "vendor": "", "renderer": "", "version": "", "major": 0, "minor": 0, "isSoftware": False, "detail": f"OpenGL probe error: {exc}"}
    finally:
        if hglrc:
            try:
                opengl32.wglMakeCurrent(None, None)
                opengl32.wglDeleteContext(hglrc)
            except Exception:
                pass
        if hdc and hwnd:
            try:
                user32.ReleaseDC(hwnd, hdc)
            except Exception:
                pass
        if hwnd:
            try:
                user32.DestroyWindow(hwnd)
            except Exception:
                pass


def check_vcredist() -> dict[str, Any]:
    """Check presence of Microsoft Visual C++ 2015-2022 x64 runtime DLLs."""
    if os.name != "nt":
        return {"ok": True, "missing": [], "detail": "Non-Windows"}
    missing: list[str] = []
    for dll in ("vcruntime140.dll", "msvcp140.dll"):
        try:
            ctypes.WinDLL(dll)
        except OSError:
            missing.append(dll)
    if missing:
        return {
            "ok": False,
            "missing": missing,
            "detail": f"Missing Visual C++ x64 runtime DLL(s): {', '.join(missing)}.",
            "downloadUrl": VCREDIST_DOWNLOAD_URL,
        }
    return {"ok": True, "missing": [], "detail": "Visual C++ x64 runtime present"}


def _is_writable_dir(path: Path) -> bool:
    try:
        path.mkdir(parents=True, exist_ok=True)
        probe = path / f".preflight_probe_{os.getpid()}"
        probe.write_bytes(b"ok")
        probe.unlink(missing_ok=True)
        return True
    except OSError:
        return False


def check_bundled_files() -> dict[str, Any]:
    """Check UI assets, Unity standalone player, FFmpeg, vgmstream-cli, and writable runtime folders."""
    blockers: list[str] = []
    warnings: list[str] = []

    index_html = UI_DIR / "index.html"
    tokens_css = UI_DIR / "css" / "tokens.css"
    if not index_html.is_file() or not tokens_css.is_file():
        blockers.append(f"UI files missing under {UI_DIR} (reinstall SekaiRender).")

    player_exe = find_standalone_player()
    player_label = "player/SekaiMvPlayer.exe" if os.name == "nt" else "player/SekaiMvPlayer.x86_64"
    if player_exe is None and IS_FROZEN:
        warnings.append(f"Standalone Unity player ({player_label}) is missing.")

    ffmpeg_exe = find_ffmpeg_exe()
    ffmpeg_ok = Path(ffmpeg_exe).is_file() or (shutil.which(ffmpeg_exe) is not None)
    if not ffmpeg_ok:
        warnings.append("FFmpeg was not found (install ffmpeg or place it in tools/ffmpeg/) — MP4 export will fail.")

    vgm_cli = find_vgmstream_cli()
    if vgm_cli is None:
        warnings.append("vgmstream-cli was not found — song audio decoding will be unavailable.")

    if not _is_writable_dir(DATA_DIR):
        warnings.append(f"Data directory is not writable: {DATA_DIR}")
    if not _is_writable_dir(OUTPUT_DIR):
        warnings.append(f"Output directory is not writable: {OUTPUT_DIR}")

    return {
        "ok": not blockers and not warnings,
        "blockers": blockers,
        "warnings": warnings,
        "playerFound": player_exe is not None,
        "ffmpegFound": ffmpeg_ok,
        "vgmstreamFound": vgm_cli is not None,
        "abcacheFound": ABCACHE_PATH.is_file(),
    }


def run_preflight() -> dict[str, Any]:
    """Run all startup health checks and aggregate blocking errors and non-blocking warnings."""
    wv2 = check_webview2_runtime()
    gl = check_opengl_driver()
    vc = check_vcredist()
    files = check_bundled_files()

    blockers: list[str] = list(files["blockers"])
    warnings: list[str] = list(files["warnings"])
    action_url = ""
    action_label = ""

    if not wv2["ok"]:
        blockers.insert(0, wv2["detail"])
        action_url = wv2["downloadUrl"]
        action_label = "Microsoft Edge WebView2 Runtime"

    if not gl["ok"]:
        warnings.append(gl["detail"])

    if not vc["ok"]:
        warnings.append(vc["detail"])
        if not action_url:
            action_url = vc["downloadUrl"]
            action_label = "Microsoft Visual C++ Redistributable (x64)"

    return {
        "ok": len(blockers) == 0 and len(warnings) == 0,
        "canLaunch": len(blockers) == 0,
        "blockers": blockers,
        "warnings": warnings,
        "actionUrl": action_url,
        "actionLabel": action_label,
        "webview2": wv2,
        "opengl": gl,
        "vcredist": vc,
        "files": files,
    }


def show_preflight_dialogs_and_should_continue(report: dict[str, Any]) -> bool:
    """Display native Windows MessageBox dialogs only if blockers or warnings are detected.

    Returns True if app startup should proceed, False if the app should exit cleanly.
    """
    blockers: list[str] = report.get("blockers") or []
    warnings: list[str] = report.get("warnings") or []
    if not blockers and not warnings:
        return True

    if os.name != "nt":
        for msg in blockers + warnings:
            print(f"[preflight] {msg}", file=sys.stderr)
        return len(blockers) == 0

    MB_OK = 0x00000000
    MB_OKCANCEL = 0x00000001
    MB_YESNO = 0x00000004
    MB_ICONERROR = 0x00000010
    MB_ICONWARNING = 0x00000030
    IDOK = 1
    IDYES = 6

    msgbox = ctypes.windll.user32.MessageBoxW
    action_url = report.get("actionUrl") or ""
    action_label = report.get("actionLabel") or ""

    if blockers:
        lines = ["SekaiRender cannot start because a required component is missing:\n"]
        lines.extend(f"• {b}" for b in blockers)
        if warnings:
            lines.append("\nAdditional warnings:")
            lines.extend(f"• {w}" for w in warnings)
        if action_url:
            lines.append(f"\nClick Yes to open the official {action_label} download page now, then restart SekaiRender.")
            choice = msgbox(None, "\n".join(lines), "SekaiRender — Missing Requirement", MB_YESNO | MB_ICONERROR)
            if choice == IDYES:
                webbrowser.open(action_url)
        else:
            msgbox(None, "\n".join(lines), "SekaiRender — Startup Error", MB_OK | MB_ICONERROR)
        return False

    # Non-blocking warnings: let user choose whether to continue anyway
    lines = ["SekaiRender detected potential environment issues:\n"]
    lines.extend(f"• {w}" for w in warnings)
    lines.append("\nClick OK to launch SekaiRender anyway, or Cancel to exit.")
    choice = msgbox(None, "\n".join(lines), "SekaiRender — Environment Warning", MB_OKCANCEL | MB_ICONWARNING)
    return choice == IDOK
