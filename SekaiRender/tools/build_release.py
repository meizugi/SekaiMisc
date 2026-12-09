"""Build release artifacts for GitHub Releases (`meizugi/SekaiMisc`):
  1. `dist/SekaiRender-app-update-<ver>.zip`  (~30 MB fast app-only patch: SekaiRender.exe + _internal/)
  2. `dist/SekaiRender-Setup-<ver>.exe`       (~666 MB full NSIS installer for new users & Unity updates)
  3. `dist/update_manifest.json`              (version, Unity player hash, asset names & SHA-256 checksums)

Usage:
  python tools/build_release.py                  # Uses APP_VERSION from backend/config.py
  python tools/build_release.py --version 1.1.0  # Override version string
  python tools/build_release.py --patch-only     # Build only the ~30 MB app patch + manifest (skip NSIS)
  python tools/build_release.py --sync-dist-data # Copy refreshed abcache.db + master/ from dist/ into dev data/ first
"""

from __future__ import annotations

import argparse
import hashlib
import json
import shutil
import subprocess
import sys
import zipfile
from pathlib import Path

APP_DIR = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(APP_DIR))

from backend.config import APP_VERSION  # noqa: E402

DIST_DIR = APP_DIR / "dist"
STAGE_FRESH = APP_DIR / "build" / "release_fresh" / "SekaiRender"
BUILD_STANDALONE = APP_DIR / "tools" / "build_standalone.py"
BUILD_INSTALLER = APP_DIR / "tools" / "build_installer.py"
BASE_INSTALLER_STATE = DIST_DIR / "base_installer_state.json"
GITHUB_DOWNLOAD_BASE = "https://github.com/meizugi/SekaiMisc/releases/download"


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        while True:
            chunk = f.read(1024 * 1024)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest().lower()


def compute_player_hash(player_dir: Path) -> str:
    acs = player_dir / "SekaiMvPlayer_Data" / "Managed" / "Assembly-CSharp.dll"
    target = acs if acs.is_file() else (player_dir / "SekaiMvPlayer.exe")
    return sha256_file(target) if target.is_file() else ""


def build_app_patch_zip(src_app_dir: Path, out_zip: Path) -> Path:
    """Zip ONLY SekaiRender.exe + _internal/ (~30 MB) for fast in-app self-updates."""
    if out_zip.is_file():
        out_zip.unlink()
    exe_file = src_app_dir / "SekaiRender.exe"
    internal_dir = src_app_dir / "_internal"
    if not exe_file.is_file() or not internal_dir.is_dir():
        raise FileNotFoundError(f"Expected SekaiRender.exe and _internal/ in {src_app_dir}")

    with zipfile.ZipFile(out_zip, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
        zf.write(exe_file, "SekaiRender.exe")
        for fp in sorted(internal_dir.rglob("*")):
            if fp.is_file():
                rel = fp.relative_to(src_app_dir).as_posix()
                zf.write(fp, rel)
    return out_zip


def sync_dist_catalog_to_dev() -> None:
    """Copy fresher abcache.db & master/ from dist/SekaiRender/data into dev data/ so releases ship the newest songs."""
    src_data = DIST_DIR / "SekaiRender" / "data"
    dst_data = APP_DIR / "data"
    if not src_data.is_dir():
        return
    for fn in ("abcache.db", "abcache_slim.msgpack"):
        sp = src_data / fn
        dp = dst_data / fn
        if sp.is_file() and (not dp.is_file() or sp.stat().st_mtime > dp.stat().st_mtime):
            shutil.copy2(sp, dp)
            print(f"[build_release] Synced fresher {fn} from dist/ into dev data/.")
    src_m = src_data / "master"
    dst_m = dst_data / "master"
    if src_m.is_dir():
        dst_m.mkdir(parents=True, exist_ok=True)
        for fp in src_m.glob("*.json"):
            dp = dst_m / fp.name
            if not dp.is_file() or fp.stat().st_mtime > dp.stat().st_mtime:
                shutil.copy2(fp, dp)


def _load_matching_base_installer(player_hash: str) -> dict[str, object]:
    """Load saved base full-installer metadata matching player_hash for --patch-only releases."""
    if not player_hash:
        return {}
    candidates = [BASE_INSTALLER_STATE, DIST_DIR / "update_manifest.json"]
    for fp in candidates:
        if not fp.is_file():
            continue
        try:
            data = json.loads(fp.read_text(encoding="utf-8"))
        except Exception:
            continue
        if str(data.get("playerHash") or "").lower().strip() != player_hash:
            continue
        base_url = str(data.get("baseInstallerUrl") or "").strip()
        if base_url:
            return {
                "baseInstallerTag": str(data.get("baseInstallerTag") or "").strip(),
                "baseInstallerAsset": str(data.get("baseInstallerAsset") or "").strip(),
                "baseInstallerSha256": str(data.get("baseInstallerSha256") or "").lower().strip(),
                "baseInstallerSize": int(data.get("baseInstallerSize") or 0),
                "baseInstallerUrl": base_url,
            }
        inst_asset = str(data.get("installerAsset") or "").strip()
        inst_sha = str(data.get("installerSha256") or "").lower().strip()
        ver = str(data.get("version") or "").strip().lstrip("vV")
        if inst_asset and ver:
            tag = f"v{ver}"
            local_setup = DIST_DIR / inst_asset
            return {
                "baseInstallerTag": tag,
                "baseInstallerAsset": inst_asset,
                "baseInstallerSha256": inst_sha,
                "baseInstallerSize": local_setup.stat().st_size if local_setup.is_file() else 0,
                "baseInstallerUrl": f"{GITHUB_DOWNLOAD_BASE}/{tag}/{inst_asset}",
            }
    return {}


def main() -> int:
    parser = argparse.ArgumentParser(description="Build SekaiRender GitHub Release assets")
    parser.add_argument("--version", default=APP_VERSION, help=f"Release version (default: {APP_VERSION})")
    parser.add_argument("--patch-only", action="store_true", help="Skip rebuilding the full NSIS installer")
    parser.add_argument(
        "--keep-dist-player",
        action="store_true",
        help="Reuse existing dist/SekaiRender/player instead of dist/player (preserves existing playerHash)",
    )
    parser.add_argument(
        "--allow-unmatched-base",
        action="store_true",
        help="Allow --patch-only even if no matching baseInstaller metadata exists for this playerHash",
    )
    parser.add_argument("--sync-dist-data", action="store_true", help="Sync newer abcache/master from dist/ into dev data/ first")
    args = parser.parse_args()

    ver = args.version.strip().lstrip("vV")
    if args.sync_dist_data:
        sync_dist_catalog_to_dev()

    local_dist = DIST_DIR / "SekaiRender"
    effective_player_dir = (
        (local_dist / "player")
        if ((args.patch_only or args.keep_dist_player) and (local_dist / "player").is_dir())
        else (DIST_DIR / "player")
    )
    player_hash = compute_player_hash(effective_player_dir)

    if args.patch_only:
        base_meta = _load_matching_base_installer(player_hash)
        if not base_meta and not args.allow_unmatched_base:
            raise RuntimeError(
                f"Cannot build --patch-only: no recorded full installer matches playerHash={player_hash[:12]}...!\n"
                "Run a full build (without --patch-only) whenever the Unity player changes so users skipping versions "
                "can upgrade cleanly, or pass --allow-unmatched-base to override."
            )
    else:
        base_meta = {}

    # 1. Build fresh PyInstaller bundle into a clean stage (never locks or wipes dist/SekaiRender/output/)
    if STAGE_FRESH.exists():
        shutil.rmtree(STAGE_FRESH)
    standalone_cmd = [
        sys.executable,
        str(BUILD_STANDALONE),
        "--minimal-data",
        "--out-dir",
        str(STAGE_FRESH),
        "--player-dir",
        str(effective_player_dir),
    ]
    proc = subprocess.run(standalone_cmd, cwd=str(APP_DIR))
    if proc.returncode != 0:
        raise RuntimeError(f"build_standalone.py failed (rc={proc.returncode})")

    # Safely update local dist/SekaiRender/ without touching output/ or cached bundles
    try:
        if local_dist.is_dir():
            shutil.copy2(STAGE_FRESH / "SekaiRender.exe", local_dist / "SekaiRender.exe")
            if (local_dist / "_internal").exists():
                shutil.rmtree(local_dist / "_internal")
            shutil.copytree(STAGE_FRESH / "_internal", local_dist / "_internal")
            if not args.patch_only and not args.keep_dist_player and (STAGE_FRESH / "player").is_dir():
                if (local_dist / "player").exists():
                    shutil.rmtree(local_dist / "player")
                shutil.copytree(STAGE_FRESH / "player", local_dist / "player")
            for fn in ("abcache.db", "abcache_slim.msgpack", "costumes_index.msgpack"):
                sp = STAGE_FRESH / "data" / fn
                if sp.is_file():
                    shutil.copy2(sp, local_dist / "data" / fn)
            if (STAGE_FRESH / "data" / "master").is_dir():
                if (local_dist / "data" / "master").exists():
                    shutil.rmtree(local_dist / "data" / "master")
                shutil.copytree(STAGE_FRESH / "data" / "master", local_dist / "data" / "master")
        else:
            shutil.copytree(STAGE_FRESH, local_dist)
    except PermissionError as exc:
        print(f"[build_release] WARNING: local dist/SekaiRender is in use ({exc}); continuing release build from clean stage.")

    # 2. Build fast ~41 MB app-only update zip
    patch_name = f"SekaiRender-app-update-{ver}.zip"
    patch_zip = DIST_DIR / patch_name
    build_app_patch_zip(STAGE_FRESH, patch_zip)
    patch_sha = sha256_file(patch_zip)
    patch_mb = patch_zip.stat().st_size / (1024 * 1024)
    print(f"[build_release] Built app patch: {patch_zip} ({patch_mb:.1f} MB, sha256={patch_sha[:12]}...)")

    # 3. Build full NSIS Setup EXE (unless --patch-only)
    installer_name = f"SekaiRender-Setup-{ver}.exe"
    installer_sha = ""
    installer_size = 0
    if not args.patch_only:
        inst_cmd = [
            sys.executable,
            str(BUILD_INSTALLER),
            "--version",
            ver,
            "--skip-pyinstaller",
            "--app-dir",
            str(STAGE_FRESH),
            "--player-dir",
            str(effective_player_dir),
        ]
        proc2 = subprocess.run(inst_cmd, cwd=str(APP_DIR))
        if proc2.returncode != 0:
            raise RuntimeError(f"build_installer.py failed (rc={proc2.returncode})")
        setup_default = DIST_DIR / "SekaiRender-Setup.exe"
        setup_ver = DIST_DIR / installer_name
        shutil.copy2(setup_default, setup_ver)
        installer_sha = sha256_file(setup_ver)
        installer_size = setup_ver.stat().st_size
        inst_mb = installer_size / (1024 * 1024)
        print(f"[build_release] Built installer: {setup_ver} ({inst_mb:.1f} MB, sha256={installer_sha[:12]}...)")
        base_meta = {
            "baseInstallerTag": f"v{ver}",
            "baseInstallerAsset": installer_name,
            "baseInstallerSha256": installer_sha,
            "baseInstallerSize": installer_size,
            "baseInstallerUrl": f"{GITHUB_DOWNLOAD_BASE}/v{ver}/{installer_name}",
        }
        BASE_INSTALLER_STATE.write_text(
            json.dumps({"playerHash": player_hash, **base_meta}, indent=2),
            encoding="utf-8",
        )

    # 4. Write update_manifest.json for GitHub Releases auto-updater
    manifest = {
        "version": ver,
        "playerHash": player_hash,
        "appPatchAsset": patch_name,
        "appPatchSha256": patch_sha,
        "installerAsset": installer_name if installer_sha else "",
        "installerSha256": installer_sha,
        **base_meta,
    }
    manifest_path = DIST_DIR / "update_manifest.json"
    manifest_path.write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    print(f"[build_release] Wrote {manifest_path} (playerHash={player_hash[:12]}...)")

    # Cleanup temp staging dirs
    for junk in (
        APP_DIR / "build" / "release_fresh",
        APP_DIR / "build" / "pyinstaller",
        APP_DIR / "build" / "installer_stage",
    ):
        if junk.exists():
            shutil.rmtree(junk, ignore_errors=True)

    print("\n[build_release] Upload these files to a GitHub Release tagged v" + ver + " on meizugi/SekaiMisc:")
    print(f"  - {manifest_path}")
    print(f"  - {patch_zip}")
    if installer_sha:
        print(f"  - {DIST_DIR / installer_name}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
