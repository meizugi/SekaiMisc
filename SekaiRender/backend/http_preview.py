"""Lightweight localhost HTTP + JSON-RPC bridge for browser preview/testing."""

from __future__ import annotations

import json
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any
from urllib.parse import urlparse

from .config import THUMBS_DIR

_MAX_RPC_BODY_BYTES = 2 * 1024 * 1024
_ALLOWED_HOSTS = {"127.0.0.1", "localhost"}


def _is_local_host_header(host: str | None) -> bool:
    if not host:
        return True
    hostname = host.strip().lower().split(":", 1)[0]
    return hostname in _ALLOWED_HOSTS


def _is_local_origin_header(origin: str | None) -> bool:
    if not origin:
        return True
    try:
        parsed = urlparse(origin.strip())
    except ValueError:
        return False
    return parsed.scheme in ("http", "https") and (parsed.hostname or "").lower() in _ALLOWED_HOSTS


def run_http_preview(api: Any, ui_dir: Path, port: int) -> int:
    root = str(ui_dir.resolve())
    thumbs_root = THUMBS_DIR.resolve()

    class BridgeHandler(SimpleHTTPRequestHandler):
        def __init__(self, *args: Any, **kwargs: Any) -> None:
            super().__init__(*args, directory=root, **kwargs)

        def log_message(self, format: str, *args: Any) -> None:
            pass

        def do_GET(self) -> None:
            if self.path.startswith("/thumbs/"):
                rel = self.path[len("/thumbs/") :].split("?", 1)[0].lstrip("/")
                target = (thumbs_root / rel).resolve()
                if target.is_relative_to(thumbs_root) and target.is_file():
                    data = target.read_bytes()
                    ctype = "image/webp" if target.suffix.lower() == ".webp" else "image/png"
                    self.send_response(200)
                    self.send_header("Content-Type", ctype)
                    self.send_header("Content-Length", str(len(data)))
                    self.send_header("Cache-Control", "max-age=3600")
                    self.end_headers()
                    self.wfile.write(data)
                    return
                self.send_error(404)
                return
            super().do_GET()

        def do_POST(self) -> None:
            if not _is_local_host_header(self.headers.get("Host")) or not _is_local_origin_header(self.headers.get("Origin")):
                self.send_error(403, "Forbidden origin")
                return
            if not self.path.startswith("/api/"):
                self.send_error(404)
                return
            method_name = self.path[len("/api/") :]
            fn = getattr(api, method_name, None)
            if not callable(fn) or method_name.startswith("_"):
                self.send_error(404)
                return
            try:
                length = int(self.headers.get("Content-Length", "0") or 0)
            except ValueError:
                self.send_error(400, "Invalid Content-Length")
                return
            if length < 0 or length > _MAX_RPC_BODY_BYTES:
                self.send_error(413, "Payload too large")
                return
            try:
                body = json.loads(self.rfile.read(length).decode("utf-8")) if length > 0 else {}
            except (UnicodeDecodeError, json.JSONDecodeError):
                self.send_error(400, "Invalid JSON payload")
                return
            try:
                args_list = body.get("args", []) if isinstance(body, dict) else []
                res = fn(*args_list)
                raw = json.dumps(res, ensure_ascii=False).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json; charset=utf-8")
                self.send_header("Content-Length", str(len(raw)))
                self.end_headers()
                self.wfile.write(raw)
            except Exception as exc:
                raw = json.dumps({"ok": False, "error": str(exc)}).encode("utf-8")
                self.send_response(500)
                self.send_header("Content-Type", "application/json; charset=utf-8")
                self.send_header("Content-Length", str(len(raw)))
                self.end_headers()
                self.wfile.write(raw)

    srv = ThreadingHTTPServer(("127.0.0.1", port), BridgeHandler)
    print(f"Sekai 3DMV Studio preview server at http://127.0.0.1:{port}/", flush=True)
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        srv.server_close()
        if hasattr(api, "shutdown_all_viewers"):
            api.shutdown_all_viewers()
        else:
            if hasattr(api, "costume_viewer"):
                api.costume_viewer.stop()
            api.runner.stop()
    return 0
