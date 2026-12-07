"""Sekai 3DMV Studio — Standalone Windows Desktop App entry point."""

from __future__ import annotations

import argparse
import sys
from pathlib import Path

APP_ROOT = Path(__file__).resolve().parent
if str(APP_ROOT) not in sys.path:
    sys.path.insert(0, str(APP_ROOT))

from backend.bridge import DesktopApi
from backend.config import load_app_settings
from backend.http_preview import run_http_preview


def main() -> int:
    parser = argparse.ArgumentParser(description="Sekai 3DMV Studio Desktop App")
    parser.add_argument(
        "--preview-port",
        type=int,
        default=0,
        help="Serve UI + JSON-RPC bridge on localhost port instead of launching pywebview",
    )
    args = parser.parse_args()

    api = DesktopApi()
    ui_dir = APP_ROOT / "ui"
    if args.preview_port > 0:
        return run_http_preview(api, ui_dir, args.preview_port)

    import webview

    settings = load_app_settings()
    bg = "#0b101b" if settings.get("theme") == "dark" else "#eef3f8"
    window = webview.create_window(
        title="Sekai 3DMV Studio",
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
