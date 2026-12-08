"""Built-in anonymous sssekai AssetBundle downloader and abcache updater."""

from __future__ import annotations

import os
import re
import subprocess
import sys
import threading
import time
from pathlib import Path
from typing import Callable

from sssekai.abcache import AbCache, AbCacheConfig

from .audio_decoder import decode_vocal_bundle_to_wav
from .config import (
    ABCACHE_PATH,
    BUNDLES_DIR,
    DATA_DIR,
    DEFAULT_PYTHON_EXE,
    IS_FROZEN,
    ensure_dirs,
    load_cdn_config,
)

ProgressCallback = Callable[[dict], None]
_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


def _python_exe() -> str:
    if DEFAULT_PYTHON_EXE.is_file():
        return str(DEFAULT_PYTHON_EXE)
    return sys.executable


def _sssekai_cmd(*args: str) -> list[str]:
    if IS_FROZEN:
        return [sys.executable, "--run-sssekai", *args]
    return [_python_exe(), "-m", "sssekai", *args]


def _resolve_anonymous_asset_host(cfg: dict[str, str]) -> str:
    """Resolve JP assetbundleHostHash anonymously via /api/signature + /game-version (no account needed)."""
    try:
        tmp = AbCache(
            AbCacheConfig(
                app_region=cfg["app_region"],
                app_version=cfg["app_version"],
                app_platform=cfg["app_platform"],
                app_hash=cfg["app_hash"],
            )
        )
        tmp.update_signatures()
        tmp._update_gameversion_data()
        gv = tmp.database.sekai_gameversion_data
        if gv and gv.assetbundleHostHash:
            return str(gv.assetbundleHostHash)
    except Exception:
        pass
    return cfg["asset_host"]


def _extract_readable_error(tail_lines: list[str]) -> str:
    """Return the most informative non-traceback line from sssekai output."""
    for ln in reversed(tail_lines):
        s = ln.strip()
        if not s:
            continue
        if s.startswith(("File \"", "Traceback (most recent", "^", "~")):
            continue
        return s[:220]
    return " | ".join(tail_lines[-3:])[:220] if tail_lines else "unknown network error"


def _log_download_error(batch: list[str], rc: int, remaining: list[str], tail_lines: list[str]) -> None:
    try:
        log_path = DATA_DIR / "download_error.log"
        log_path.parent.mkdir(parents=True, exist_ok=True)
        stamp = time.strftime("%Y-%m-%d %H:%M:%S")
        block = [
            f"=== {stamp} rc={rc} batch={len(batch)} remaining={len(remaining)} ===",
            "Remaining: " + ", ".join(remaining[:15]),
            *tail_lines,
            "",
        ]
        with open(log_path, "a", encoding="utf-8", errors="replace") as f:
            f.write("\n".join(block) + "\n")
    except OSError:
        pass


def refresh_abcache_signatures() -> bool:
    """Refresh only the anonymous CloudFront signed cookie inside data/abcache.db (no user auth)."""
    if not ABCACHE_PATH.is_file():
        return False
    for attempt in range(2):
        try:
            with open(ABCACHE_PATH, "rb") as f:
                cache = AbCache.from_file(f)
            cache.update_signatures()
            tmp_path = ABCACHE_PATH.with_suffix(".db.tmp")
            with open(tmp_path, "wb") as f:
                cache.save(f)
            tmp_path.replace(ABCACHE_PATH)
            return True
        except Exception:
            if attempt == 0:
                time.sleep(1.0)
    return False


def refresh_abcache(on_progress: ProgressCallback | None = None) -> dict:
    """Rebuild data/abcache.db anonymously from JP CDN using public version metadata."""
    ensure_dirs()
    cfg = load_cdn_config()
    if on_progress:
        on_progress({"stage": "abcache", "percent": 15, "message": f"Resolving JP {cfg['app_version']} CDN host..."})

    asset_host = _resolve_anonymous_asset_host(cfg)

    if on_progress:
        on_progress({"stage": "abcache", "percent": 35, "message": f"Refreshing JP {cfg['asset_version']} bundle index..."})

    cmd = _sssekai_cmd(
        "abcache",
        "--db",
        str(ABCACHE_PATH),
        "--app-region",
        cfg["app_region"],
        "--app-platform",
        cfg["app_platform"],
        "--app-version",
        cfg["app_version"],
        "--app-appHash",
        cfg["app_hash"],
        "--app-asset-host",
        asset_host,
        "--app-asset-version",
        cfg["asset_version"],
        "--app-asset-hash",
        cfg["asset_hash"],
    )
    res = subprocess.run(cmd, capture_output=True, text=True, creationflags=_NO_WINDOW)
    if res.returncode != 0:
        raise RuntimeError(f"sssekai abcache refresh failed (rc={res.returncode}): {(res.stderr or res.stdout)[-500:]}")
    if on_progress:
        on_progress({"stage": "abcache", "percent": 100, "message": "Bundle index refreshed."})
    return {"ok": True, "path": str(ABCACHE_PATH), "assetHost": asset_host}


def _run_with_stall_watchdog(
    proc: subprocess.Popen,
    last_activity: list[float],
    count_present: Callable[[], int],
    stall_timeout_sec: float,
    cancel_event: threading.Event | None,
    poll_interval_sec: float = 1.5,
) -> tuple[threading.Event, list[bool]]:
    """Background watchdog that terminates `proc` on cancel or prolonged CDN inactivity."""
    stop_flag = threading.Event()
    stalled = [False]

    def _watch() -> None:
        last_count = count_present()
        while not stop_flag.wait(poll_interval_sec):
            if proc.poll() is not None:
                return
            if cancel_event and cancel_event.is_set():
                try:
                    proc.terminate()
                except OSError:
                    pass
                return
            cur_count = count_present()
            if cur_count != last_count:
                last_count = cur_count
                last_activity[0] = time.monotonic()
            elif time.monotonic() - last_activity[0] >= stall_timeout_sec:
                stalled[0] = True
                try:
                    proc.terminate()
                    proc.wait(timeout=3.0)
                except Exception:
                    try:
                        proc.kill()
                    except OSError:
                        pass
                return

    t = threading.Thread(target=_watch, name="sssekai-stall-watchdog", daemon=True)
    t.start()
    return stop_flag, stalled


def download_bundles(
    bundle_names: list[str],
    on_progress: ProgressCallback | None = None,
    workers: int = 8,
    cancel_event: threading.Event | None = None,
    stall_timeout_sec: float = 60.0,
) -> dict:
    """Download missing bundles into data/bundles using sssekai abcache (auto-refreshes expired CDN cookies)."""
    ensure_dirs()
    missing = sorted({b for b in bundle_names if b and not (BUNDLES_DIR / b).is_file()})
    if not missing:
        if on_progress:
            on_progress({"stage": "download", "percent": 100, "message": "All selected bundles already cached locally."})
        return {"ok": True, "downloaded": 0, "skipped": len(bundle_names)}

    if not ABCACHE_PATH.is_file():
        refresh_abcache(on_progress)

    batch_size = 80
    total_missing = len(missing)
    done_so_far = 0
    cookie_refreshed = False

    for i in range(0, total_missing, batch_size):
        if cancel_event and cancel_event.is_set():
            return {"ok": False, "cancelled": True, "downloaded": done_so_far}

        batch = missing[i : i + batch_size]
        active_batch = list(batch)
        attempts = 0
        max_attempts = 4
        while True:
            attempts += 1
            pattern = "^(" + "|".join(re.escape(b) for b in active_batch) + ")$"
            cmd = _sssekai_cmd(
                "abcache",
                "--db",
                str(ABCACHE_PATH),
                "--no-update",
                "--download-dir",
                str(BUNDLES_DIR),
                "--download-filter",
                pattern,
                "--download-workers",
                str(workers),
                "--download-no-overwrite",
            )
            if on_progress:
                pct = int(done_so_far * 100 / max(1, total_missing))
                retry_tag = f" [retry {attempts}/{max_attempts}]" if attempts > 1 else ""
                on_progress(
                    {
                        "stage": "download",
                        "percent": pct,
                        "message": f"Downloading batch {i // batch_size + 1}/{(total_missing + batch_size - 1) // batch_size} ({len(active_batch)} bundles){retry_tag}...",
                    }
                )

            proc = subprocess.Popen(
                cmd,
                stdout=subprocess.PIPE,
                stderr=subprocess.STDOUT,
                text=True,
                encoding="utf-8",
                errors="replace",
                creationflags=_NO_WINDOW,
            )
            tail_lines: list[str] = []
            saw_403 = False
            last_activity = [time.monotonic()]
            stop_watch, stalled = _run_with_stall_watchdog(
                proc,
                last_activity,
                count_present=lambda: sum(1 for b in active_batch if (BUNDLES_DIR / b).is_file()),
                stall_timeout_sec=stall_timeout_sec,
                cancel_event=cancel_event,
            )
            assert proc.stdout is not None
            try:
                for line in proc.stdout:
                    last_activity[0] = time.monotonic()
                    if cancel_event and cancel_event.is_set():
                        proc.terminate()
                        return {"ok": False, "cancelled": True, "downloaded": done_so_far}
                    s = line.strip()
                    if s:
                        if "403" in s or "Forbidden" in s:
                            saw_403 = True
                        tail_lines.append(s)
                        if len(tail_lines) > 35:
                            tail_lines.pop(0)
                        m = re.search(r"(\d{1,3})%\|", s)
                        if m and on_progress:
                            batch_pct = int(m.group(1))
                            overall = int((done_so_far + len(batch) * batch_pct / 100.0) * 100 / max(1, total_missing))
                            on_progress(
                                {
                                    "stage": "download",
                                    "percent": min(99, overall),
                                    "message": f"Downloading assets ({overall}%)...",
                                }
                            )
            finally:
                stop_watch.set()

            rc = proc.wait()
            if cancel_event and cancel_event.is_set():
                return {"ok": False, "cancelled": True, "downloaded": done_so_far}
            still_missing = [b for b in batch if not (BUNDLES_DIR / b).is_file()]
            if rc == 0 and not still_missing:
                break

            active_batch = still_missing or active_batch
            if attempts < max_attempts:
                reason = "CDN stall detected" if stalled[0] else "CDN hiccup"
                if on_progress:
                    on_progress(
                        {
                            "stage": "download",
                            "percent": max(5, int(done_so_far * 100 / max(1, total_missing))),
                            "message": f"{reason} ({len(still_missing)} left) - retrying ({attempts + 1}/{max_attempts})...",
                        }
                    )
                time.sleep(1.5 * attempts)
                if not cookie_refreshed or saw_403:
                    cookie_refreshed = True
                    if not refresh_abcache_signatures() and attempts >= 2:
                        try:
                            refresh_abcache(on_progress)
                        except Exception:
                            pass
                continue

            if stalled[0]:
                tail_lines.append(f"Inactivity stall watchdog triggered after {stall_timeout_sec:.0f}s with no progress.")
            _log_download_error(batch, rc, still_missing, tail_lines)
            summary = _extract_readable_error(tail_lines)
            raise RuntimeError(
                f"Download failed (rc={rc}, remaining={len(still_missing)}): {summary} (see data/download_error.log)"
            )

        done_so_far += len(batch)

    # Decode any newly downloaded music/long/* vocal bundles automatically via vgmstream-cli
    decoded_audio: list[str] = []
    for b in bundle_names:
        if b.startswith("music/long/"):
            vocal_name = b.split("/")[-1]
            if (BUNDLES_DIR / b).is_file():
                try:
                    if on_progress:
                        on_progress({"stage": "audio", "percent": 98, "message": f"Decoding song audio {vocal_name}..."})
                    _wav_p, dur = decode_vocal_bundle_to_wav(vocal_name)
                    decoded_audio.append(f"{vocal_name} ({dur:.1f}s)")
                except Exception as exc:
                    if on_progress:
                        on_progress({"stage": "audio", "percent": 99, "message": f"Audio decode warning: {exc}"})

    if on_progress:
        on_progress({"stage": "download", "percent": 100, "message": f"Downloaded {total_missing} bundle(s)."})
    return {"ok": True, "downloaded": total_missing, "decodedAudio": decoded_audio}
