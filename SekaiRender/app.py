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


def main() -> int:
    parser = argparse.ArgumentParser(description="SekaiRender Desktop App")
    parser.add_argument(
        "--preview-port",
        type=int,
        default=0,
        help="Serve UI + JSON-RPC bridge on localhost port instead of launching pywebview",
    )
    args = parser.parse_args()

    api = DesktopApi()
    ui_dir = UI_DIR
    if args.preview_port > 0:
        return run_http_preview(api, ui_dir, args.preview_port)

    import webview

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
    webview.start(debug=False)
    api.runner.stop()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
