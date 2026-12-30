"""Built-in anonymous sssekai AssetBundle downloader and abcache updater."""

from __future__ import annotations

import concurrent.futures
import os
import subprocess
import sys
import threading
import time
from dataclasses import fields as _dc_fields
from pathlib import Path
from typing import Callable

import msgpack
from requests.adapters import HTTPAdapter
from sssekai.abcache import (
    CACHE_FORMAT_VERSION,
    CACHE_MAGIC,
    AbCache,
    AbCacheConfig,
    AbCacheEntry,
    SSSekaiDatabase,
    fromdict as _ab_fromdict,
)
from sssekai.abcache.fs import AbCacheFilesystem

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

UNAVAILABLE_BUNDLES_PATH = DATA_DIR / "cdn_unavailable.json"
# Verified orphaned S3 keys present in JP AssetBundleInfo that return 403 AccessDenied even with fresh cookies
KNOWN_ORPHANED_BUNDLES: frozenset[str] = frozenset({
    "mysekai/fixture/mdl_ext0001_door_door1",
})


def load_unavailable_bundles(asset_version: str | None = None) -> set[str]:
    """Return bundle names confirmed missing/403 on Sega's CDN for the active asset version."""
    out: set[str] = set(KNOWN_ORPHANED_BUNDLES)
    if not UNAVAILABLE_BUNDLES_PATH.is_file():
        return out
    try:
        import json as _json
        raw = _json.loads(UNAVAILABLE_BUNDLES_PATH.read_text(encoding="utf-8"))
        ver = asset_version or load_cdn_config().get("asset_version") or ""
        if isinstance(raw, dict) and raw.get("assetVersion") == ver:
            items = raw.get("bundles")
            if isinstance(items, list):
                out.update(str(x) for x in items if x)
    except Exception:
        pass
    return out


def record_unavailable_bundles(bundle_names: list[str], asset_version: str | None = None) -> None:
    """Persist confirmed-dead CDN keys scoped to the current asset_version so future updates recheck them."""
    if not bundle_names:
        return
    try:
        import json as _json
        ver = asset_version or load_cdn_config().get("asset_version") or ""
        existing = load_unavailable_bundles(ver)
        existing.update(b for b in bundle_names if b)
        UNAVAILABLE_BUNDLES_PATH.parent.mkdir(parents=True, exist_ok=True)
        tmp = UNAVAILABLE_BUNDLES_PATH.with_suffix(".json.tmp")
        tmp.write_text(
            _json.dumps({"assetVersion": ver, "bundles": sorted(existing)}, indent=2),
            encoding="utf-8",
        )
        tmp.replace(UNAVAILABLE_BUNDLES_PATH)
    except Exception:
        pass

ProgressCallback = Callable[[dict], None]
_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0

_ABCACHE_LOCK = threading.Lock()
_SIG_REFRESH_LOCK = threading.Lock()
_CACHED_ABCACHE_SIG: tuple[int, int] = (0, 0)
_CACHED_ABCACHE: AbCache | None = None
_CACHED_FS: AbCacheFilesystem | None = None


def _invalidate_cached_abcache() -> None:
    global _CACHED_ABCACHE_SIG, _CACHED_ABCACHE, _CACHED_FS
    with _ABCACHE_LOCK:
        if _CACHED_ABCACHE is not None:
            try:
                _CACHED_ABCACHE.close()
            except Exception:
                pass
        _CACHED_ABCACHE_SIG = (0, 0)
        _CACHED_ABCACHE = None
        _CACHED_FS = None


_AB_ENTRY_FIELDS: frozenset[str] = frozenset(f.name for f in _dc_fields(AbCacheEntry))


def _load_abcache_fast(path: Path) -> AbCache:
    """Load sssekai abcache.db ~30-50x faster by bypassing dataclass reflection on the ~100k bundle entries."""
    data = path.read_bytes()
    if not data.startswith(CACHE_MAGIC) or len(data) <= len(CACHE_MAGIC) or data[len(CACHE_MAGIC)] != CACHE_FORMAT_VERSION:
        with open(path, "rb") as f:
            return AbCache.from_file(f)

    try:
        raw = msgpack.unpackb(data[len(CACHE_MAGIC) + 1 :], raw=False, strict_map_key=False)
        if not isinstance(raw, dict):
            raise ValueError("Not a dict")
        idx_raw = raw.get("sekai_abcache_index")
        raw_bundles = idx_raw.pop("bundles", None) if isinstance(idx_raw, dict) else None
        database = _ab_fromdict(SSSekaiDatabase, raw, warn_missing_fields=False)
        if not isinstance(database, SSSekaiDatabase) or database.config is None:
            raise ValueError("Missing config")
        if database.config.version is not None:
            database.config.version = tuple(database.config.version)
        if database.sekai_abcache_index is not None and isinstance(raw_bundles, dict):
            valid = _AB_ENTRY_FIELDS
            bundles_out: dict[str, AbCacheEntry] = {}
            for k, v in raw_bundles.items():
                if isinstance(v, dict):
                    try:
                        bundles_out[k] = AbCacheEntry(**v)
                    except TypeError:
                        bundles_out[k] = AbCacheEntry(**{fk: fv for fk, fv in v.items() if fk in valid})
            database.sekai_abcache_index.bundles = bundles_out
        ab = AbCache()
        ab.database = database
        ab.headers.update(database.cached_headers or {})
        return ab
    except Exception:
        with open(path, "rb") as f:
            return AbCache.from_file(f)


def _get_cached_abcache_fs(force_reload: bool = False) -> tuple[AbCache, AbCacheFilesystem]:
    """Return a cached in-process AbCache + AbCacheFilesystem with a persistent keep-alive pool."""
    global _CACHED_ABCACHE_SIG, _CACHED_ABCACHE, _CACHED_FS
    st = ABCACHE_PATH.stat()
    sig = (st.st_size, st.st_mtime_ns)
    with _ABCACHE_LOCK:
        if not force_reload and _CACHED_ABCACHE is not None and _CACHED_FS is not None and _CACHED_ABCACHE_SIG == sig:
            return _CACHED_ABCACHE, _CACHED_FS
        if _CACHED_ABCACHE is not None:
            try:
                _CACHED_ABCACHE.close()
            except Exception:
                pass
        ab = _load_abcache_fast(ABCACHE_PATH)
        adapter = HTTPAdapter(pool_connections=32, pool_maxsize=32, max_retries=1)
        ab.mount("https://", adapter)
        ab.mount("http://", adapter)
        fs = AbCacheFilesystem(cache_obj=ab)
        _CACHED_ABCACHE = ab
        _CACHED_FS = fs
        _CACHED_ABCACHE_SIG = sig
        return ab, fs


def warm_abcache_downloader_async() -> None:
    """Pre-load abcache.db on a background thread so the first thumbnail or story download has 0ms startup lag."""
    if not ABCACHE_PATH.is_file():
        return

    def _run() -> None:
        try:
            _get_cached_abcache_fs(force_reload=False)
        except Exception:
            pass

    threading.Thread(target=_run, name="abcache-warm", daemon=True).start()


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
    with _SIG_REFRESH_LOCK:
        for attempt in range(2):
            tmp_path = ABCACHE_PATH.with_name(f"{ABCACHE_PATH.name}.tmp.{os.getpid()}.{threading.get_ident()}")
            try:
                with open(ABCACHE_PATH, "rb") as f:
                    cache = AbCache.from_file(f)
                cache.update_signatures()
                with open(tmp_path, "wb") as f:
                    cache.save(f)
                tmp_path.replace(ABCACHE_PATH)
                _invalidate_cached_abcache()
                return True
            except Exception:
                if attempt == 0:
                    time.sleep(1.0)
            finally:
                try:
                    tmp_path.unlink(missing_ok=True)
                except OSError:
                    pass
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
    _invalidate_cached_abcache()
    if on_progress:
        on_progress({"stage": "abcache", "percent": 100, "message": "Bundle index refreshed."})
    return {"ok": True, "path": str(ABCACHE_PATH), "assetHost": asset_host}


def read_bundle_hashes(bundle_names: tuple[str, ...] | list[str]) -> dict[str, str]:
    """Return {bundleName: hash} from the local abcache.db for the requested bundle names."""
    if not bundle_names or not ABCACHE_PATH.is_file():
        return {}
    try:
        ab, _fs = _get_cached_abcache_fs(force_reload=False)
        idx = getattr(getattr(ab, "database", None), "sekai_abcache_index", None)
        bundles = getattr(idx, "bundles", None) or {}
        out: dict[str, str] = {}
        for name in bundle_names:
            entry = bundles.get(name)
            h = getattr(entry, "hash", None) if entry is not None else None
            if h:
                out[name] = str(h)
        return out
    except Exception:
        return {}


def download_bundles(
    bundle_names: list[str],
    on_progress: ProgressCallback | None = None,
    workers: int = 12,
    cancel_event: threading.Event | None = None,
    stall_timeout_sec: float = 60.0,
    skip_dead_cdn: bool = False,
    force: bool = False,
) -> dict:
    """Download missing (or forced) bundles into data/bundles using an in-process keep-alive AbCache pool
    (zero subprocess spawns, O(1) bundle lookup, and automatic expired CDN cookie refresh)."""
    ensure_dirs()
    missing = sorted(
        {b for b in bundle_names if b and (force or not (BUNDLES_DIR / b).is_file())}
    )
    if not missing:
        if on_progress:
            on_progress({"stage": "download", "percent": 100, "message": "All selected bundles already cached locally."})
        return {"ok": True, "downloaded": 0, "skipped": len(bundle_names)}

    if not ABCACHE_PATH.is_file():
        refresh_abcache(on_progress)

    total_missing = len(missing)
    done_count = 0
    done_lock = threading.Lock()
    cookie_refreshed = False
    active_batch = list(missing)
    max_attempts = 4
    last_errors: list[str] = []

    for attempt in range(1, max_attempts + 1):
        if cancel_event and cancel_event.is_set():
            return {"ok": False, "cancelled": True, "downloaded": done_count}

        try:
            _ab, fs = _get_cached_abcache_fs(force_reload=(attempt > 1))
        except Exception as exc:
            last_errors.append(f"abcache load error: {exc}")
            if attempt < max_attempts:
                refresh_abcache(on_progress)
                continue
            raise RuntimeError(f"Failed to load abcache.db: {exc}") from exc

        if on_progress:
            pct = int(done_count * 100 / max(1, total_missing))
            retry_tag = f" [retry {attempt}/{max_attempts}]" if attempt > 1 else ""
            on_progress(
                {
                    "stage": "download",
                    "percent": pct,
                    "message": f"Downloading {len(active_batch)} bundle(s){retry_tag}...",
                }
            )

        saw_403 = False
        failed: list[str] = []
        attempt_errors: list[str] = []
        max_workers = max(1, min(int(workers or 12), len(active_batch), 16))

        def _download_one(bname: str) -> tuple[str, bool, str]:
            if cancel_event and cancel_event.is_set():
                return bname, False, "cancelled"
            dst = BUNDLES_DIR / bname
            if not force and dst.is_file():
                return bname, True, ""
            dst.parent.mkdir(parents=True, exist_ok=True)
            tmp = dst.with_name(f"{dst.name}.tmp.{threading.get_ident()}")
            moved = False
            try:
                with fs.open(bname) as src, open(tmp, "wb") as out_f:
                    while True:
                        if cancel_event and cancel_event.is_set():
                            return bname, False, "cancelled"
                        chunk = src.read(65536)
                        if not chunk:
                            break
                        out_f.write(chunk)
                tmp.replace(dst)
                moved = True
                return bname, True, ""
            except Exception as exc:
                return bname, False, str(exc)
            finally:
                if not moved:
                    try:
                        tmp.unlink(missing_ok=True)
                    except OSError:
                        pass

        with concurrent.futures.ThreadPoolExecutor(max_workers=max_workers) as pool:
            futs = [pool.submit(_download_one, b) for b in active_batch]
            for fut in concurrent.futures.as_completed(futs):
                if cancel_event and cancel_event.is_set():
                    for f in futs:
                        f.cancel()
                    return {"ok": False, "cancelled": True, "downloaded": done_count}
                bname, ok, err = fut.result()
                if ok:
                    with done_lock:
                        done_count += 1
                        cur_done = done_count
                    if on_progress:
                        pct = min(99, int(cur_done * 100 / max(1, total_missing)))
                        on_progress(
                            {
                                "stage": "download",
                                "percent": pct,
                                "message": f"Downloading assets ({cur_done}/{total_missing})...",
                            }
                        )
                else:
                    if err != "cancelled":
                        failed.append(bname)
                        if "403" in err or "Forbidden" in err:
                            saw_403 = True
                        if len(attempt_errors) < 12:
                            attempt_errors.append(f"{bname}: {err}")

        still_missing = list(failed) if force else [b for b in active_batch if not (BUNDLES_DIR / b).is_file()]
        if not still_missing:
            break

        last_errors = attempt_errors
        active_batch = still_missing
        if attempt < max_attempts:
            if on_progress:
                pct = max(5, int(done_count * 100 / max(1, total_missing)))
                on_progress(
                    {
                        "stage": "download",
                        "percent": pct,
                        "message": f"CDN hiccup ({len(still_missing)} left) - retrying ({attempt + 1}/{max_attempts})...",
                    }
                )
            time.sleep(0.8 * attempt)
            if not cookie_refreshed or saw_403:
                cookie_refreshed = True
                if not refresh_abcache_signatures() and attempt >= 2:
                    try:
                        refresh_abcache(on_progress)
                    except Exception:
                        pass
            continue

        _log_download_error(missing, 1, still_missing, last_errors)
        all_http_dead = bool(last_errors) and all(
            ("403" in e or "Forbidden" in e or "404" in e or "Not Found" in e)
            for e in last_errors
        )
        if skip_dead_cdn and cookie_refreshed and all_http_dead and len(still_missing) <= 25:
            record_unavailable_bundles(still_missing)
            if on_progress:
                on_progress({
                    "stage": "download",
                    "percent": 100,
                    "message": f"Downloaded {done_count} bundle(s) ({len(still_missing)} orphaned CDN key(s) skipped).",
                })
            return {
                "ok": True,
                "downloaded": done_count,
                "skipped": len(bundle_names) - total_missing,
                "unavailable": still_missing,
            }
        summary = _extract_readable_error(last_errors)
        raise RuntimeError(
            f"Download failed (remaining={len(still_missing)}): {summary} (see data/download_error.log)"
        )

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
