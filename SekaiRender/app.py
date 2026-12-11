"""SekaiRender — Standalone Windows Desktop App entry point (3DMV & Gacha Renderer)."""

from __future__ import annotations

import argparse
import os
import sys
from pathlib import Path

APP_ROOT = Path(sys.executable).resolve().parent if getattr(sys, "frozen", False) else Path(__file__).resolve().parent
if not getattr(sys, "frozen", False) and str(APP_ROOT) not in sys.path:
    sys.path.insert(0, str(APP_ROOT))

# Guard windowed PyInstaller builds where stdout/stderr can be None
if getattr(sys, "frozen", False):
    if sys.stdout is None:
        sys.stdout = open(os.devnull, "w", encoding="utf-8")
    if sys.stderr is None:
        sys.stderr = open(os.devnull, "w", encoding="utf-8")

# Internal frozen CLI dispatch so backend/downloader.py can invoke sssekai without a system Python
if len(sys.argv) >= 2 and sys.argv[1] == "--run-sssekai":
    from sssekai.__main__ import __main__ as sssekai_main

    sys.argv = ["sssekai", *sys.argv[2:]]
    raise SystemExit(sssekai_main() or 0)

from backend.bridge import DesktopApi
from backend.config import UI_DIR, load_app_settings
from backend.http_preview import run_http_preview
from backend.preflight import run_preflight, show_preflight_dialogs_and_should_continue


def main() -> int:
    parser = argparse.ArgumentParser(description="SekaiRender Desktop App")
    parser.add_argument(
        "--preview-port",
        type=int,
        default=0,
        help="Serve UI + JSON-RPC bridge on localhost port instead of launching pywebview",
    )
    parser.add_argument(
        "--skip-preflight",
        action="store_true",
        help="Skip startup WebView2/OpenGL/runtime preflight dialogs",
    )
    args = parser.parse_args()

    preflight_report = run_preflight()
    if args.preview_port <= 0 and not args.skip_preflight:
        if not show_preflight_dialogs_and_should_continue(preflight_report):
            return 1

    api = DesktopApi(preflight_report=preflight_report)
    ui_dir = UI_DIR
    if args.preview_port > 0:
        return run_http_preview(api, ui_dir, args.preview_port)

    if sys.platform.startswith("linux"):
        # Prevent WebKitGTK blank-window compositing bugs on some NVIDIA / Wayland setups
        os.environ.setdefault("WEBKIT_DISABLE_DMABUF_RENDERER", "1")

    try:
        import webview
    except Exception as exc:
        if sys.platform.startswith("linux"):
            print(
                f"[SekaiRender] Native WebView unavailable ({exc}).\n"
                "Install WebKitGTK (e.g. Mint/Ubuntu: sudo apt install python3-gi gir1.2-webkit2-4.1) "
                "or run with --preview-port 8765 to open in your browser.",
                file=sys.stderr,
            )
            return 1
        raise

    settings = load_app_settings()
    bg = "#0b101b" if settings.get("theme") == "dark" else "#eef3f8"
    window = webview.create_window(
        title="SekaiRender",
        url=(ui_dir / "index.html").as_uri(),
        js_api=api,
        width=1480,
        height=900,
        min_size=(1120, 720),
        background_color=bg,
    )
    api.attach_window(window)

    def _on_window_closing() -> None:
        try:
            api.shutdown_all_viewers()
        except Exception:
            pass

    try:
        window.events.closing += _on_window_closing
        window.events.closed += _on_window_closing
    except Exception:
        pass

    webview.start(debug=False)
    _on_window_closing()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
