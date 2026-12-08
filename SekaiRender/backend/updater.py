"""In-app GitHub Releases updater supporting fast app-only patch zips and full NSIS installer upgrades."""

from __future__ import annotations

import hashlib
import json
import os
import shutil
import subprocess
import tempfile
import urllib.request
import zipfile
from pathlib import Path
from typing import Any, Callable

from .config import APP_ROOT, APP_VERSION, GITHUB_RELEASES_API, IS_FROZEN, find_standalone_player

ProgressCallback = Callable[[dict[str, Any]], None]
_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


def parse_semver(tag: str) -> tuple[int, ...]:
    """Parse tags like 'v1.2.3' or '1.2.3-beta' into comparable integer tuples."""
    clean = (tag or "").strip().lstrip("vV")
    clean = clean.split("-", 1)[0].split("+", 1)[0]
    parts: list[int] = []
    for seg in clean.split("."):
        digits = "".join(ch for ch in seg if ch.isdigit())
        if digits:
            parts.append(int(digits))
    return tuple(parts) if parts else (0,)


def is_newer_version(remote_tag: str, local_version: str = APP_VERSION) -> bool:
    r = parse_semver(remote_tag)
    l = parse_semver(local_version)
    n = max(len(r), len(l))
    r_pad = r + (0,) * (n - len(r))
    l_pad = l + (0,) * (n - len(l))
    return r_pad > l_pad


def compute_file_sha256(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        while True:
            chunk = f.read(1024 * 1024)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest().lower()


def compute_local_player_hash() -> str:
    """Compute a stable fingerprint of the installed Unity player's Assembly-CSharp.dll (or SekaiMvPlayer.exe)."""
    player_exe = find_standalone_player()
    if not player_exe:
        return ""
    acs = player_exe.parent / "SekaiMvPlayer_Data" / "Managed" / "Assembly-CSharp.dll"
    target = acs if acs.is_file() else player_exe
    try:
        return compute_file_sha256(target)
    except OSError:
        return ""


def _http_get_json(url: str, timeout: float = 8.0) -> Any:
    req = urllib.request.Request(
        url,
        headers={
            "Accept": "application/vnd.github+json",
            "User-Agent": f"SekaiRender/{APP_VERSION}",
        },
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def check_app_update(timeout: float = 8.0) -> dict[str, Any]:
    """Query GitHub Releases latest tag and select the smallest compatible update asset."""
    try:
        rel = _http_get_json(GITHUB_RELEASES_API, timeout=timeout)
    except Exception as exc:
        return {
            "ok": False,
            "currentVersion": APP_VERSION,
            "updateAvailable": False,
            "error": str(exc),
        }

    tag = str(rel.get("tag_name") or "").strip()
    latest_ver = tag.lstrip("vV") or "0.0.0"
    if not tag or not is_newer_version(tag, APP_VERSION):
        return {
            "ok": True,
            "currentVersion": APP_VERSION,
            "latestVersion": latest_ver,
            "updateAvailable": False,
            "releaseUrl": str(rel.get("html_url") or ""),
        }

    assets = rel.get("assets") or []
    by_name = {str(a.get("name") or ""): a for a in assets if a.get("browser_download_url")}

    manifest: dict[str, Any] = {}
    manifest_asset = by_name.get("update_manifest.json")
    if manifest_asset:
        try:
            manifest = _http_get_json(manifest_asset["browser_download_url"], timeout=timeout)
        except Exception:
            manifest = {}

    local_player_hash = compute_local_player_hash()
    remote_player_hash = str(manifest.get("playerHash") or "").lower().strip()
    player_needs_update = bool(remote_player_hash and local_player_hash and remote_player_hash != local_player_hash)

    # Locate fast app patch zip and full NSIS installer
    patch_asset = None
    patch_sha = str(manifest.get("appPatchSha256") or "").lower().strip()
    if manifest.get("appPatchAsset") and manifest["appPatchAsset"] in by_name:
        patch_asset = by_name[manifest["appPatchAsset"]]
    else:
        for nm, a in by_name.items():
            nl = nm.lower()
            if nl.endswith(".zip") and "app-update" in nl:
                patch_asset = a
                break

    installer_asset = None
    installer_sha = str(manifest.get("installerSha256") or "").lower().strip()
    if manifest.get("installerAsset") and manifest["installerAsset"] in by_name:
        installer_asset = by_name[manifest["installerAsset"]]
    else:
        for nm, a in by_name.items():
            nl = nm.lower()
            if nl.endswith(".exe") and "setup" in nl:
                installer_asset = a
                break

    selected = None
    update_kind = ""
    expected_sha = ""
    if patch_asset and not player_needs_update:
        selected = patch_asset
        update_kind = "app_patch"
        expected_sha = patch_sha
    elif installer_asset:
        selected = installer_asset
        update_kind = "installer"
        expected_sha = installer_sha
    elif patch_asset:
        selected = patch_asset
        update_kind = "app_patch"
        expected_sha = patch_sha

    return {
        "ok": True,
        "currentVersion": APP_VERSION,
        "latestVersion": latest_ver,
        "tag": tag,
        "updateAvailable": True,
        "canAutoInstall": bool(IS_FROZEN and selected is not None),
        "isFrozen": IS_FROZEN,
        "updateKind": update_kind,
        "playerNeedsUpdate": player_needs_update,
        "assetName": str(selected.get("name") or "") if selected else "",
        "downloadUrl": str(selected.get("browser_download_url") or "") if selected else "",
        "sizeBytes": int(selected.get("size") or 0) if selected else 0,
        "sha256": expected_sha,
        "releaseNotes": str(rel.get("body") or "").strip(),
        "releaseUrl": str(rel.get("html_url") or ""),
    }


def _download_with_progress(
    url: str,
    dst: Path,
    total_hint: int,
    on_progress: ProgressCallback | None,
    cancel_event: Any = None,
) -> Path:
    req = urllib.request.Request(url, headers={"User-Agent": f"SekaiRender/{APP_VERSION}"})
    dst.parent.mkdir(parents=True, exist_ok=True)
    downloaded = 0
    with urllib.request.urlopen(req, timeout=30.0) as resp:
        total = int(resp.headers.get("Content-Length") or total_hint or 0)
        with open(dst, "wb") as f:
            while True:
                if cancel_event and cancel_event.is_set():
                    raise RuntimeError("Update download cancelled.")
                chunk = resp.read(256 * 1024)
                if not chunk:
                    break
                f.write(chunk)
                downloaded += len(chunk)
                if on_progress:
                    pct = int(min(90, downloaded * 90 / max(1, total))) if total > 0 else 45
                    mb_done = downloaded / (1024 * 1024)
                    mb_tot = total / (1024 * 1024)
                    msg = (
                        f"Downloading update ({mb_done:.1f} / {mb_tot:.1f} MB)..."
                        if total > 0
                        else f"Downloading update ({mb_done:.1f} MB)..."
                    )
                    on_progress({"stage": "update", "percent": pct, "message": msg})
    return dst


def download_and_stage_update(
    update_info: dict[str, Any],
    on_progress: ProgressCallback | None = None,
    cancel_event: Any = None,
) -> dict[str, Any]:
    """Download, verify SHA-256, stage update files, and spawn detached self-updater script."""
    if not IS_FROZEN:
        return {
            "ok": False,
            "error": "In-app self-update is only available in the packaged SekaiRender.exe build (pull from git in dev mode).",
        }

    url = str(update_info.get("downloadUrl") or "")
    kind = str(update_info.get("updateKind") or "")
    asset_name = str(update_info.get("assetName") or "update_pkg")
    expected_sha = str(update_info.get("sha256") or "").lower().strip()
    total_hint = int(update_info.get("sizeBytes") or 0)
    if not url or kind not in ("app_patch", "installer"):
        return {"ok": False, "error": "No compatible update package found on this release."}

    stage_root = Path(tempfile.gettempdir()) / "SekaiRender_update"
    if stage_root.exists():
        shutil.rmtree(stage_root, ignore_errors=True)
    stage_root.mkdir(parents=True, exist_ok=True)

    pkg_path = stage_root / Path(asset_name).name
    if on_progress:
        on_progress({"stage": "update", "percent": 2, "message": f"Downloading {pkg_path.name}..."})

    _download_with_progress(url, pkg_path, total_hint, on_progress, cancel_event=cancel_event)

    if expected_sha:
        if on_progress:
            on_progress({"stage": "update", "percent": 92, "message": "Verifying SHA-256 checksum..."})
        actual_sha = compute_file_sha256(pkg_path)
        if actual_sha != expected_sha:
            shutil.rmtree(stage_root, ignore_errors=True)
            return {
                "ok": False,
                "error": f"Checksum mismatch (expected {expected_sha[:12]}..., got {actual_sha[:12]}...). Update aborted.",
            }

    app_dir = str(APP_ROOT.resolve())
    exe_path = str((APP_ROOT / "SekaiRender.exe").resolve())
    pid = os.getpid()
    helper_ps1 = stage_root / "apply_update.ps1"
    log_path = str((Path(tempfile.gettempdir()) / "SekaiRender_update.log").resolve())

    def _ps_quote(val: str) -> str:
        return val.replace("'", "''")

    wait_block = f"""$ErrorActionPreference = 'Stop'
$logFile = '{_ps_quote(log_path)}'
function Log($m) {{ Add-Content -LiteralPath $logFile -Value ("[" + (Get-Date -Format 'HH:mm:ss') + "] " + $m) }}
Set-Content -LiteralPath $logFile -Value ("[" + (Get-Date -Format 'HH:mm:ss') + "] Updater started (kind={kind}, waitPid={pid})")
try {{
    $appPid = {pid}
    for ($i = 0; $i -lt 80; $i++) {{
        if (-not (Get-Process -Id $appPid -ErrorAction SilentlyContinue)) {{ break }}
        Start-Sleep -Milliseconds 300
    }}
    Start-Sleep -Milliseconds 800
    Log "Parent PID $appPid exited."
"""

    if kind == "app_patch":
        if on_progress:
            on_progress({"stage": "update", "percent": 95, "message": "Extracting update package..."})
        extract_dir = stage_root / "extracted"
        with zipfile.ZipFile(pkg_path, "r") as zf:
            # Guard against zip-slip path traversal
            for member in zf.namelist():
                resolved = (extract_dir / member).resolve()
                if not str(resolved).startswith(str(extract_dir.resolve())):
                    shutil.rmtree(stage_root, ignore_errors=True)
                    return {"ok": False, "error": f"Unsafe path in update zip: {member}"}
            zf.extractall(extract_dir)

        # Support zip rooted either directly at SekaiRender.exe or inside SekaiRender/
        src_root = extract_dir
        if not (src_root / "SekaiRender.exe").is_file() and (src_root / "SekaiRender" / "SekaiRender.exe").is_file():
            src_root = src_root / "SekaiRender"
        if not (src_root / "SekaiRender.exe").is_file() or not (src_root / "_internal").is_dir():
            shutil.rmtree(stage_root, ignore_errors=True)
            return {"ok": False, "error": "Invalid app patch zip (missing SekaiRender.exe or _internal/)."}

        script = wait_block + f"""    $src = '{_ps_quote(str(src_root))}'
    $dst = '{_ps_quote(app_dir)}'
    $dstInt = Join-Path $dst '_internal'
    for ($try = 1; $try -le 10; $try++) {{
        try {{
            Copy-Item -LiteralPath (Join-Path $src 'SekaiRender.exe') -Destination (Join-Path $dst 'SekaiRender.exe') -Force
            if (Test-Path -LiteralPath $dstInt) {{ Remove-Item -LiteralPath $dstInt -Recurse -Force }}
            Copy-Item -LiteralPath (Join-Path $src '_internal') -Destination $dstInt -Recurse -Force
            break
        }} catch {{
            Log "Retry $try failed: $($_.Exception.Message)"
            if ($try -eq 10) {{ throw }}
            Start-Sleep -Milliseconds 600
        }}
    }}
    Log "App patch applied to $dst. Relaunching..."
    Start-Process -FilePath '{_ps_quote(exe_path)}' -WorkingDirectory $dst
    Start-Sleep -Seconds 2
    Remove-Item -LiteralPath '{_ps_quote(str(stage_root))}' -Recurse -Force -ErrorAction SilentlyContinue
    Log "Update complete."
}} catch {{
    Log ("ERROR: " + $_.Exception.ToString())
    exit 1
}}
"""
    else:
        # Full NSIS silent in-place upgrade (updates Unity player + app, preserves output/ and cached bundles)
        # Note: NSIS requires /D=<path> to be the final, UNQUOTED argument even if path contains spaces.
        script = wait_block + f"""    $installer = '{_ps_quote(str(pkg_path))}'
    $dst = '{_ps_quote(app_dir)}'
    Log "Running silent installer: $installer /S /D=$dst"
    $proc = Start-Process -FilePath $installer -ArgumentList ("/S /D=" + $dst) -Wait -PassThru
    Log ("Installer exited with code " + $proc.ExitCode)
    if ($proc.ExitCode -ne 0) {{ throw ("Installer failed with exit code " + $proc.ExitCode) }}
    Start-Sleep -Milliseconds 600
    Log "Relaunching SekaiRender..."
    Start-Process -FilePath '{_ps_quote(exe_path)}' -WorkingDirectory $dst
    Start-Sleep -Seconds 2
    Remove-Item -LiteralPath '{_ps_quote(str(stage_root))}' -Recurse -Force -ErrorAction SilentlyContinue
    Log "Update complete."
}} catch {{
    Log ("ERROR: " + $_.Exception.ToString())
    exit 1
}}
"""

    helper_ps1.write_text(script, encoding="utf-8")
    if on_progress:
        on_progress({"stage": "update", "percent": 100, "message": "Applying update and restarting SekaiRender..."})

    # IMPORTANT: Do NOT combine CREATE_NO_WINDOW with DETACHED_PROCESS — on Windows that
    # combination causes powershell.exe to exit immediately (rc=0) without executing -File.
    spawn_flags = _NO_WINDOW | getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)
    subprocess.Popen(
        [
            "powershell",
            "-NoProfile",
            "-ExecutionPolicy",
            "Bypass",
            "-WindowStyle",
            "Hidden",
            "-File",
            str(helper_ps1),
        ],
        stdin=subprocess.DEVNULL,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        creationflags=spawn_flags,
        close_fds=True,
    )
    return {"ok": True, "restarting": True, "updateKind": kind}
