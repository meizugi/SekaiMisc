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


def _find_powershell_exe() -> str:
    """Resolve full Windows PowerShell 5.1 path so updater does not depend on user PATH."""
    if os.name == "nt":
        sys_root = os.environ.get("SystemRoot") or r"C:\Windows"
        full = Path(sys_root) / "System32" / "WindowsPowerShell" / "v1.0" / "powershell.exe"
        if full.is_file():
            return str(full)
    return shutil.which("powershell") or "powershell"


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


def _compare_semver(a: str, b: str) -> int:
    """Return 1 if a > b, 0 if equal, -1 if a < b."""
    ra = parse_semver(a)
    rb = parse_semver(b)
    n = max(len(ra), len(rb))
    ra_pad = ra + (0,) * (n - len(ra))
    rb_pad = rb + (0,) * (n - len(rb))
    if ra_pad > rb_pad:
        return 1
    if ra_pad < rb_pad:
        return -1
    return 0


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


def _find_matching_base_installer(target_player_hash: str, timeout: float = 8.0) -> dict[str, Any] | None:
    """Fallback: scan recent GitHub releases for an NSIS installer whose manifest matches target_player_hash."""
    if not target_player_hash or "/releases" not in GITHUB_RELEASES_API:
        return None
    list_url = GITHUB_RELEASES_API.rsplit("/latest", 1)[0] + "?per_page=10"
    try:
        releases = _http_get_json(list_url, timeout=timeout)
    except Exception:
        return None
    if not isinstance(releases, list):
        return None
    for rel in releases:
        if not isinstance(rel, dict) or rel.get("draft"):
            continue
        assets = rel.get("assets") or []
        by_name = {str(a.get("name") or ""): a for a in assets if a.get("browser_download_url")}
        m_asset = by_name.get("update_manifest.json")
        if not m_asset:
            continue
        try:
            m = _http_get_json(m_asset["browser_download_url"], timeout=timeout)
        except Exception:
            continue
        if str(m.get("playerHash") or "").lower().strip() != target_player_hash:
            continue
        inst_name = str(m.get("installerAsset") or "").strip()
        inst = by_name.get(inst_name) if inst_name else None
        if not inst:
            for nm, a in by_name.items():
                if nm.lower().endswith(".exe") and "setup" in nm.lower():
                    inst = a
                    break
        if inst:
            return {
                "tag": str(rel.get("tag_name") or "").strip(),
                "asset": str(inst.get("name") or ""),
                "url": str(inst.get("browser_download_url") or ""),
                "sha256": str(m.get("installerSha256") or "").lower().strip(),
                "size": int(inst.get("size") or 0),
            }
    return None


def check_app_update(timeout: float = 8.0) -> dict[str, Any]:
    """Query GitHub Releases latest tag and select the smallest compatible update path.

    Never silently applies an app-only patch over a mismatched Unity player:
    - Same playerHash -> fast 'app_patch' (~41 MB zip).
    - Different playerHash + installer on latest -> 'installer' (~315 MB NSIS).
    - Different playerHash + patch-only latest + matching baseInstallerUrl -> 'installer_then_patch'
      (downloads base NSIS + latest app patch and applies both in a single restart).
    - Same version but stale local playerHash -> self-healing player repair update.
    """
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
    if not tag:
        return {
            "ok": True,
            "currentVersion": APP_VERSION,
            "latestVersion": latest_ver,
            "updateAvailable": False,
            "releaseUrl": str(rel.get("html_url") or ""),
        }

    ver_cmp = _compare_semver(tag, APP_VERSION)
    if ver_cmp < 0:
        # Local version is newer than GitHub latest (e.g. dev build) — never downgrade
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
        for _attempt in range(2):
            try:
                manifest = _http_get_json(manifest_asset["browser_download_url"], timeout=max(timeout, 12.0))
                break
            except Exception:
                manifest = {}

    local_player_hash = compute_local_player_hash()
    remote_player_hash = str(manifest.get("playerHash") or "").lower().strip()
    player_hash_verified = bool(remote_player_hash and local_player_hash and remote_player_hash == local_player_hash)
    player_needs_update = bool(remote_player_hash and local_player_hash and remote_player_hash != local_player_hash)

    if ver_cmp == 0 and not player_needs_update:
        return {
            "ok": True,
            "currentVersion": APP_VERSION,
            "latestVersion": latest_ver,
            "updateAvailable": False,
            "releaseUrl": str(rel.get("html_url") or ""),
        }

    player_repair_needed = bool(ver_cmp == 0 and player_needs_update)

    # Locate fast app patch zip and full NSIS installer on latest release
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

    update_kind = ""
    download_url = ""
    asset_name = ""
    expected_sha = ""
    size_bytes = 0
    base_installer_url = ""
    base_installer_asset = ""
    base_installer_sha = ""
    base_installer_size = 0
    patch_download_url = ""
    patch_asset_name = ""
    patch_size_bytes = 0
    block_error = ""

    # Fail-closed: only select the fast app-only patch when local & remote playerHash are BOTH
    # present and proven identical. If update_manifest.json failed to fetch, fall back safely to the installer.
    if patch_asset and player_hash_verified:
        update_kind = "app_patch"
        download_url = str(patch_asset.get("browser_download_url") or "")
        asset_name = str(patch_asset.get("name") or "")
        expected_sha = patch_sha
        size_bytes = int(patch_asset.get("size") or 0)
    elif installer_asset:
        update_kind = "installer"
        download_url = str(installer_asset.get("browser_download_url") or "")
        asset_name = str(installer_asset.get("name") or "")
        expected_sha = installer_sha
        size_bytes = int(installer_asset.get("size") or 0)
    elif player_needs_update or patch_asset:
        # Fail-closed when playerHash is mismatched or unverified (e.g. missing local hash or manifest fetch failure):
        # resolve a matching base installer when remote_player_hash is known, otherwise block auto-patch.
        base_tag = ""
        base_url = ""
        base_name = ""
        base_sha = ""
        base_size = 0
        if remote_player_hash:
            base_tag = str(manifest.get("baseInstallerTag") or "").strip()
            base_url = str(manifest.get("baseInstallerUrl") or "").strip()
            base_name = str(manifest.get("baseInstallerAsset") or "").strip()
            base_sha = str(manifest.get("baseInstallerSha256") or "").lower().strip()
            base_size = int(manifest.get("baseInstallerSize") or 0)

            if not base_url:
                found = _find_matching_base_installer(remote_player_hash, timeout=timeout)
                if found:
                    base_tag = found["tag"]
                    base_url = found["url"]
                    base_name = found["asset"]
                    base_sha = found["sha256"]
                    base_size = found["size"]

        if base_url:
            if not base_name:
                base_name = base_url.rsplit("/", 1)[-1] or "SekaiRender-Setup.exe"
            if patch_asset and (not base_tag or _compare_semver(tag, base_tag) > 0):
                update_kind = "installer_then_patch"
                base_installer_url = base_url
                base_installer_asset = base_name
                base_installer_sha = base_sha
                base_installer_size = base_size
                patch_download_url = str(patch_asset.get("browser_download_url") or "")
                patch_asset_name = str(patch_asset.get("name") or "")
                patch_size_bytes = int(patch_asset.get("size") or 0)
                download_url = base_url
                asset_name = base_name
                expected_sha = base_sha
                size_bytes = base_size + patch_size_bytes
            else:
                update_kind = "installer"
                download_url = base_url
                asset_name = base_name
                expected_sha = base_sha
                size_bytes = base_size
        else:
            # Never silently overwrite only the app when player compatibility cannot be verified
            update_kind = "player_update_required"
            download_url = ""
            asset_name = ""
            expected_sha = ""
            size_bytes = 0
            block_error = (
                "Could not verify Unity player compatibility (no verified base installer or manifest playerHash). "
                "Please download the latest full SekaiRender Setup from GitHub Releases."
            )

    app_dir_writable = False
    if IS_FROZEN:
        try:
            probe = APP_ROOT / ".update_write_test"
            probe.write_text("ok", encoding="utf-8")
            probe.unlink(missing_ok=True)
            app_dir_writable = True
        except OSError:
            app_dir_writable = False

    can_auto = bool(
        IS_FROZEN
        and app_dir_writable
        and update_kind in ("app_patch", "installer", "installer_then_patch")
        and download_url
    )

    return {
        "ok": True,
        "currentVersion": APP_VERSION,
        "latestVersion": latest_ver,
        "tag": tag,
        "updateAvailable": True,
        "canAutoInstall": can_auto,
        "isFrozen": IS_FROZEN,
        "updateKind": update_kind,
        "playerNeedsUpdate": player_needs_update,
        "playerRepairNeeded": player_repair_needed,
        "assetName": asset_name,
        "downloadUrl": download_url,
        "sizeBytes": size_bytes,
        "sha256": expected_sha,
        "baseInstallerUrl": base_installer_url,
        "baseInstallerAsset": base_installer_asset,
        "baseInstallerSha256": base_installer_sha,
        "baseInstallerSize": base_installer_size,
        "patchDownloadUrl": patch_download_url,
        "patchAssetName": patch_asset_name,
        "patchSha256": patch_sha if update_kind == "installer_then_patch" else "",
        "patchSizeBytes": patch_size_bytes,
        "error": block_error,
        "releaseNotes": str(rel.get("body") or "").strip(),
        "releaseUrl": str(rel.get("html_url") or ""),
    }


def _download_with_progress(
    url: str,
    dst: Path,
    total_hint: int,
    on_progress: ProgressCallback | None,
    cancel_event: Any = None,
    pct_start: int = 2,
    pct_end: int = 90,
    label: str = "Downloading update",
) -> Path:
    req = urllib.request.Request(url, headers={"User-Agent": f"SekaiRender/{APP_VERSION}"})
    dst.parent.mkdir(parents=True, exist_ok=True)
    downloaded = 0
    span = max(1, pct_end - pct_start)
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
                    pct = (
                        int(min(pct_end, pct_start + downloaded * span / max(1, total)))
                        if total > 0
                        else (pct_start + span // 2)
                    )
                    mb_done = downloaded / (1024 * 1024)
                    mb_tot = total / (1024 * 1024)
                    msg = (
                        f"{label} ({mb_done:.1f} / {mb_tot:.1f} MB)..."
                        if total > 0
                        else f"{label} ({mb_done:.1f} MB)..."
                    )
                    on_progress({"stage": "update", "percent": pct, "message": msg})
    return dst


def _extract_app_patch_zip(zip_path: Path, extract_dir: Path) -> Path:
    """Safely extract an app-patch zip and return the directory containing SekaiRender.exe and _internal/."""
    with zipfile.ZipFile(zip_path, "r") as zf:
        base_resolved = extract_dir.resolve()
        for member in zf.namelist():
            resolved = (extract_dir / member).resolve()
            if not resolved.is_relative_to(base_resolved):
                raise ValueError(f"Unsafe path in update zip: {member}")
        zf.extractall(extract_dir)

    src_root = extract_dir
    if not (src_root / "SekaiRender.exe").is_file() and (src_root / "SekaiRender" / "SekaiRender.exe").is_file():
        src_root = src_root / "SekaiRender"
    if not (src_root / "SekaiRender.exe").is_file() or not (src_root / "_internal").is_dir():
        raise ValueError("Invalid app patch zip (missing SekaiRender.exe or _internal/).")
    return src_root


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
    if not url or kind not in ("app_patch", "installer", "installer_then_patch"):
        return {
            "ok": False,
            "error": str(update_info.get("error") or "No compatible update package found on this release."),
        }

    stage_root = Path(tempfile.gettempdir()) / "SekaiRender_update"
    if stage_root.exists():
        shutil.rmtree(stage_root, ignore_errors=True)
    stage_root.mkdir(parents=True, exist_ok=True)

    try:
        app_dir = str(APP_ROOT.resolve())
        exe_path = str((APP_ROOT / "SekaiRender.exe").resolve())
        pid = os.getpid()
        helper_ps1 = stage_root / "apply_update.ps1"
        log_path = str((Path(tempfile.gettempdir()) / "SekaiRender_update.log").resolve())

        def _ps_quote(val: str) -> str:
            return val.replace("'", "''")

        wait_block = f"""$ErrorActionPreference = 'Stop'
$logFile = '{_ps_quote(log_path)}'
$dst = '{_ps_quote(app_dir)}'
$exePath = '{_ps_quote(exe_path)}'
$stageRoot = '{_ps_quote(str(stage_root))}'
$fallbackOpenTarget = $stageRoot
$statusForm = $null
$statusLabel = $null
$statusSub = $null
$hasWinForms = $false
try {{
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    $hasWinForms = $true
}} catch {{ }}

function Log($m) {{
    Add-Content -LiteralPath $logFile -Value ("[" + (Get-Date -Format 'HH:mm:ss') + "] " + $m)
}}

function Show-UpdaterWindow([string]$msg) {{
    if (-not $hasWinForms) {{ return }}
    try {{
        $f = New-Object System.Windows.Forms.Form
        $f.Text = 'SekaiRender Updater'
        $f.Size = New-Object System.Drawing.Size(440, 145)
        $f.StartPosition = 'CenterScreen'
        $f.FormBorderStyle = 'FixedDialog'
        $f.MaximizeBox = $false
        $f.MinimizeBox = $false
        $f.ControlBox = $false
        $f.TopMost = $true
        $f.BackColor = [System.Drawing.Color]::FromArgb(244, 247, 251)

        $lbl = New-Object System.Windows.Forms.Label
        $lbl.Location = New-Object System.Drawing.Point(20, 18)
        $lbl.Size = New-Object System.Drawing.Size(395, 24)
        $lbl.Font = New-Object System.Drawing.Font('Segoe UI', 10, [System.Drawing.FontStyle]::Bold)
        $lbl.Text = $msg
        $f.Controls.Add($lbl)

        $sub = New-Object System.Windows.Forms.Label
        $sub.Location = New-Object System.Drawing.Point(20, 44)
        $sub.Size = New-Object System.Drawing.Size(395, 20)
        $sub.Font = New-Object System.Drawing.Font('Segoe UI', 8.5)
        $sub.ForeColor = [System.Drawing.Color]::FromArgb(90, 102, 118)
        $sub.Text = 'Please wait - SekaiRender will reopen automatically.'
        $f.Controls.Add($sub)

        $pb = New-Object System.Windows.Forms.ProgressBar
        $pb.Location = New-Object System.Drawing.Point(20, 74)
        $pb.Size = New-Object System.Drawing.Size(390, 18)
        $pb.Style = [System.Windows.Forms.ProgressBarStyle]::Marquee
        $pb.MarqueeAnimationSpeed = 28
        $f.Controls.Add($pb)

        $f.Show()
        $f.Activate()
        [System.Windows.Forms.Application]::DoEvents()
        $script:statusForm = $f
        $script:statusLabel = $lbl
        $script:statusSub = $sub
    }} catch {{ }}
}}

function Set-UpdaterStatus([string]$msg, [string]$subText = '') {{
    if ($script:statusLabel) {{
        try {{
            $script:statusLabel.Text = $msg
            if ($subText -ne '') {{ $script:statusSub.Text = $subText }}
            [System.Windows.Forms.Application]::DoEvents()
        }} catch {{ }}
    }}
}}

function Close-UpdaterWindow() {{
    if ($script:statusForm) {{
        try {{ $script:statusForm.Close(); $script:statusForm.Dispose() }} catch {{ }}
        $script:statusForm = $null
        $script:statusLabel = $null
        $script:statusSub = $null
    }}
}}

function Wait-ProcessWithUI($proc, [string]$baseMsg) {{
    $null = $proc.Handle
    $t0 = Get-Date
    while (-not $proc.HasExited) {{
        $sec = [int]((Get-Date) - $t0).TotalSeconds
        Set-UpdaterStatus $baseMsg ("Elapsed: " + $sec + "s - do not launch SekaiRender manually.")
        Start-Sleep -Milliseconds 150
    }}
    $proc.WaitForExit()
}}

function Wait-AppDirUnlocked([string]$dir, [string]$exe) {{
    $normDir = $dir.TrimEnd('\\') + '\\'
    for ($i = 0; $i -lt 50; $i++) {{
        $blocking = @()
        foreach ($pn in @('SekaiRender', 'SekaiMvPlayer')) {{
            foreach ($p in (Get-Process -Name $pn -ErrorAction SilentlyContinue)) {{
                try {{
                    if ($p.Path -and $p.Path.StartsWith($normDir, [System.StringComparison]::OrdinalIgnoreCase)) {{
                        $blocking += $p
                    }}
                }} catch {{ }}
            }}
        }}
        if ($blocking.Count -eq 0) {{ break }}
        Set-UpdaterStatus 'Waiting for SekaiRender to finish closing...' ("Closing remaining processes (" + $blocking.Count + ")...")
        Start-Sleep -Milliseconds 300
    }}
    for ($i = 0; $i -lt 40; $i++) {{
        if (-not (Test-Path -LiteralPath $exe)) {{ return }}
        try {{
            $fs = [System.IO.File]::Open($exe, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
            $fs.Close()
            return
        }} catch {{
            Set-UpdaterStatus 'Waiting for Windows to release app files...' 'Almost ready to install...'
            Start-Sleep -Milliseconds 350
        }}
    }}
}}

$backupExe = Join-Path $dst 'SekaiRender.exe.upd_bak'
$backupInt = Join-Path $dst '_internal.upd_bak'
$dstInt = Join-Path $dst '_internal'
$movedExe = $false
$movedInt = $false

function Backup-OldAppFiles() {{
    if (Test-Path -LiteralPath $backupExe) {{ Remove-Item -LiteralPath $backupExe -Force -ErrorAction SilentlyContinue }}
    if (Test-Path -LiteralPath $backupInt) {{ Remove-Item -LiteralPath $backupInt -Recurse -Force -ErrorAction SilentlyContinue }}
    for ($try = 1; $try -le 20; $try++) {{
        try {{
            if (-not $script:movedExe -and (Test-Path -LiteralPath $exePath)) {{
                Move-Item -LiteralPath $exePath -Destination $backupExe -Force
                $script:movedExe = $true
            }}
            if (-not $script:movedInt -and (Test-Path -LiteralPath $dstInt)) {{
                Move-Item -LiteralPath $dstInt -Destination $backupInt -Force
                $script:movedInt = $true
            }}
            Log "Staged old app files cleanly on attempt $try."
            return
        }} catch {{
            Log "Lock wait attempt $try failed: $($_.Exception.Message)"
            Set-UpdaterStatus 'Waiting for files to unlock...' ("Retry $try/20...")
            Start-Sleep -Milliseconds 500
        }}
    }}
    throw "Could not unlock SekaiRender.exe or _internal/ after 20 retries. Close any open SekaiRender windows and try again."
}}

function Restore-OldAppFiles() {{
    try {{
        if ($script:movedExe -and (Test-Path -LiteralPath $backupExe)) {{
            if (Test-Path -LiteralPath $exePath) {{ Remove-Item -LiteralPath $exePath -Force -ErrorAction SilentlyContinue }}
            Move-Item -LiteralPath $backupExe -Destination $exePath -Force
            $script:movedExe = $false
        }}
        if ($script:movedInt -and (Test-Path -LiteralPath $backupInt)) {{
            if (Test-Path -LiteralPath $dstInt) {{ Remove-Item -LiteralPath $dstInt -Recurse -Force -ErrorAction SilentlyContinue }}
            Move-Item -LiteralPath $backupInt -Destination $dstInt -Force
            $script:movedInt = $false
        }}
    }} catch {{
        Log ("Rollback warning: " + $_.Exception.Message)
    }}
}}

function Cleanup-OldAppBackups() {{
    if (Test-Path -LiteralPath $backupExe) {{ Remove-Item -LiteralPath $backupExe -Force -ErrorAction SilentlyContinue }}
    if (Test-Path -LiteralPath $backupInt) {{ Remove-Item -LiteralPath $backupInt -Recurse -Force -ErrorAction SilentlyContinue }}
}}

Set-Content -LiteralPath $logFile -Value ("[" + (Get-Date -Format 'HH:mm:ss') + "] Updater started (kind={kind}, waitPid={pid})")
try {{
    Show-UpdaterWindow 'Waiting for SekaiRender to close...'
    $appPid = {pid}
    for ($i = 0; $i -lt 80; $i++) {{
        if (-not (Get-Process -Id $appPid -ErrorAction SilentlyContinue)) {{ break }}
        Set-UpdaterStatus 'Waiting for SekaiRender to close...'
        Start-Sleep -Milliseconds 250
    }}
    Start-Sleep -Milliseconds 500
    Wait-AppDirUnlocked $dst $exePath
    Log "Parent PID $appPid exited and app files are unlocked."
"""

        catch_block = """} catch {
    $errMsg = $_.Exception.Message
    Log ("ERROR: " + $_.Exception.ToString())
    Restore-OldAppFiles
    Close-UpdaterWindow
    if ($hasWinForms) {
        try {
            $detail = "SekaiRender could not finish installing the update automatically:`r`n`r`n$errMsg`r`n`r`nLog: $logFile`r`n`r`nYour previous version was kept intact. You can run the downloaded installer manually from the folder that opens next."
            [System.Windows.Forms.MessageBox]::Show($detail, 'SekaiRender Update Failed', [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Warning) | Out-Null
            if (Test-Path -LiteralPath $fallbackOpenTarget) {
                Start-Process -FilePath 'explorer.exe' -ArgumentList ('/select,"' + $fallbackOpenTarget + '"')
            }
        } catch { }
    }
    exit 1
} finally {
    Close-UpdaterWindow
}
"""

        if kind == "installer_then_patch":
            base_url = str(update_info.get("baseInstallerUrl") or url)
            base_name = Path(str(update_info.get("baseInstallerAsset") or asset_name)).name
            base_sha = str(update_info.get("baseInstallerSha256") or expected_sha).lower().strip()
            base_hint = int(update_info.get("baseInstallerSize") or 0)

            patch_url = str(update_info.get("patchDownloadUrl") or "")
            patch_name = Path(str(update_info.get("patchAssetName") or "app_patch.zip")).name
            patch_sha = str(update_info.get("patchSha256") or "").lower().strip()
            patch_hint = int(update_info.get("patchSizeBytes") or 0)
            if not base_url or not patch_url:
                shutil.rmtree(stage_root, ignore_errors=True)
                return {"ok": False, "error": "Missing base installer or app patch URL for combined update."}

            installer_path = stage_root / base_name
            if on_progress:
                on_progress({"stage": "update", "percent": 2, "message": f"Step 1/2: Downloading Unity player base ({base_name})..."})
            _download_with_progress(
                base_url, installer_path, base_hint, on_progress, cancel_event=cancel_event,
                pct_start=2, pct_end=70, label="Step 1/2: Downloading Unity player",
            )
            if base_sha:
                if on_progress:
                    on_progress({"stage": "update", "percent": 71, "message": "Verifying Unity player installer checksum..."})
                actual = compute_file_sha256(installer_path)
                if actual != base_sha:
                    shutil.rmtree(stage_root, ignore_errors=True)
                    return {
                        "ok": False,
                        "error": f"Base installer checksum mismatch (expected {base_sha[:12]}..., got {actual[:12]}...). Update aborted.",
                    }

            patch_path = stage_root / patch_name
            if on_progress:
                on_progress({"stage": "update", "percent": 72, "message": f"Step 2/2: Downloading latest app patch ({patch_name})..."})
            _download_with_progress(
                patch_url, patch_path, patch_hint, on_progress, cancel_event=cancel_event,
                pct_start=72, pct_end=92, label="Step 2/2: Downloading latest app patch",
            )
            if patch_sha:
                if on_progress:
                    on_progress({"stage": "update", "percent": 93, "message": "Verifying app patch checksum..."})
                actual = compute_file_sha256(patch_path)
                if actual != patch_sha:
                    shutil.rmtree(stage_root, ignore_errors=True)
                    return {
                        "ok": False,
                        "error": f"App patch checksum mismatch (expected {patch_sha[:12]}..., got {actual[:12]}...). Update aborted.",
                    }

            if on_progress:
                on_progress({"stage": "update", "percent": 95, "message": "Extracting latest app patch..."})
            try:
                src_root = _extract_app_patch_zip(patch_path, stage_root / "extracted")
            except Exception as exc:
                shutil.rmtree(stage_root, ignore_errors=True)
                return {"ok": False, "error": str(exc)}

            # Run silent base NSIS installer first (upgrades Unity player), then overlay latest app patch
            script = wait_block + f"""    $installer = '{_ps_quote(str(installer_path))}'
    $fallbackOpenTarget = $installer
    $src = '{_ps_quote(str(src_root))}'
    Backup-OldAppFiles
    Log "Step 1/2: Running silent base installer: $installer /S /D=$dst"
    Set-UpdaterStatus 'Installing SekaiRender update (Step 1/2: Unity player)...'
    $proc = Start-Process -FilePath $installer -ArgumentList ("/S /D=" + $dst) -PassThru
    Wait-ProcessWithUI $proc 'Installing SekaiRender update (Step 1/2: Unity player)...'
    Log ("Base installer exited with code " + $proc.ExitCode)
    if ($proc.ExitCode -ne 0) {{ throw ("Base installer failed with exit code " + $proc.ExitCode) }}
    if (-not (Test-Path -LiteralPath $exePath) -or -not (Test-Path -LiteralPath $dstInt)) {{
        throw "Base installer finished without writing SekaiRender.exe or _internal/."
    }}
    Start-Sleep -Milliseconds 500
    Log "Step 2/2: Applying latest app patch overlay from $src"
    Set-UpdaterStatus 'Installing SekaiRender update (Step 2/2: App patch)...'
    for ($try = 1; $try -le 10; $try++) {{
        try {{
            Copy-Item -LiteralPath (Join-Path $src 'SekaiRender.exe') -Destination $exePath -Force
            if (Test-Path -LiteralPath $dstInt) {{ Remove-Item -LiteralPath $dstInt -Recurse -Force }}
            Copy-Item -LiteralPath (Join-Path $src '_internal') -Destination $dstInt -Recurse -Force
            break
        }} catch {{
            Log "Patch overlay retry $try failed: $($_.Exception.Message)"
            if ($try -eq 10) {{ throw }}
            Start-Sleep -Milliseconds 600
        }}
    }}
    Cleanup-OldAppBackups
    Log "Combined update complete. Relaunching SekaiRender..."
    Set-UpdaterStatus 'Update complete! Relaunching SekaiRender...'
    Start-Process -FilePath $exePath -WorkingDirectory $dst
    Start-Sleep -Seconds 2
    Remove-Item -LiteralPath $stageRoot -Recurse -Force -ErrorAction SilentlyContinue
    Log "Update complete."
""" + catch_block
        else:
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

            if kind == "app_patch":
                if on_progress:
                    on_progress({"stage": "update", "percent": 95, "message": "Extracting update package..."})
                try:
                    src_root = _extract_app_patch_zip(pkg_path, stage_root / "extracted")
                except Exception as exc:
                    shutil.rmtree(stage_root, ignore_errors=True)
                    return {"ok": False, "error": str(exc)}

                script = wait_block + f"""    $src = '{_ps_quote(str(src_root))}'
    Backup-OldAppFiles
    Set-UpdaterStatus 'Applying SekaiRender update...'
    Copy-Item -LiteralPath (Join-Path $src 'SekaiRender.exe') -Destination $exePath -Force
    Copy-Item -LiteralPath (Join-Path $src '_internal') -Destination $dstInt -Recurse -Force
    if (-not (Test-Path -LiteralPath $exePath) -or -not (Test-Path -LiteralPath $dstInt)) {{
        throw "App patch copy did not produce SekaiRender.exe or _internal/."
    }}
    Cleanup-OldAppBackups
    Log "App patch applied to $dst. Relaunching..."
    Set-UpdaterStatus 'Update complete! Relaunching SekaiRender...'
    Start-Process -FilePath $exePath -WorkingDirectory $dst
    Start-Sleep -Seconds 2
    Remove-Item -LiteralPath $stageRoot -Recurse -Force -ErrorAction SilentlyContinue
    Log "Update complete."
""" + catch_block
            else:
                # Full NSIS silent in-place upgrade (updates Unity player + app, preserves output/ and cached bundles)
                # Note: NSIS requires /D=<path> to be the final, UNQUOTED argument even if path contains spaces.
                script = wait_block + f"""    $installer = '{_ps_quote(str(pkg_path))}'
    $fallbackOpenTarget = $installer
    Backup-OldAppFiles
    Log "Running silent installer: $installer /S /D=$dst"
    Set-UpdaterStatus 'Installing SekaiRender update...'
    $proc = Start-Process -FilePath $installer -ArgumentList ("/S /D=" + $dst) -PassThru
    Wait-ProcessWithUI $proc 'Installing SekaiRender update...'
    Log ("Installer exited with code " + $proc.ExitCode)
    if ($proc.ExitCode -ne 0) {{ throw ("Installer failed with exit code " + $proc.ExitCode) }}
    if (-not (Test-Path -LiteralPath $exePath) -or -not (Test-Path -LiteralPath $dstInt)) {{
        throw "Installer exited 0 without writing SekaiRender.exe or _internal/."
    }}
    Cleanup-OldAppBackups
    Start-Sleep -Milliseconds 400
    Log "Relaunching SekaiRender..."
    Set-UpdaterStatus 'Update complete! Relaunching SekaiRender...'
    Start-Process -FilePath $exePath -WorkingDirectory $dst
    Start-Sleep -Seconds 2
    Remove-Item -LiteralPath $stageRoot -Recurse -Force -ErrorAction SilentlyContinue
    Log "Update complete."
""" + catch_block

        # UTF-8 with BOM so Windows PowerShell 5.1 preserves non-ASCII Unicode paths/usernames
        helper_ps1.write_text(script, encoding="utf-8-sig")
        if on_progress:
            on_progress({"stage": "update", "percent": 100, "message": "Applying update and restarting SekaiRender..."})

        # IMPORTANT: Do NOT combine CREATE_NO_WINDOW with DETACHED_PROCESS — on Windows that
        # combination causes powershell.exe to exit immediately (rc=0) without executing -File.
        # Pass -STA so System.Windows.Forms progress/error dialogs always run on an STA thread.
        spawn_flags = _NO_WINDOW | getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)
        subprocess.Popen(
            [
                _find_powershell_exe(),
                "-STA",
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
    except Exception:
        shutil.rmtree(stage_root, ignore_errors=True)
        raise
