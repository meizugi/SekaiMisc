"""Build the Windows Setup Installer (`dist/SekaiRender-Setup.exe`) via NSIS.

Stages a clean `--minimal-data` portable build (keeping your full local `dist/SekaiRender` untouched)
with the embedded Proseka `.ico` icon, then compiles a single LZMA-compressed Setup wizard EXE.

Usage:
  python tools/build_installer.py
  python tools/build_installer.py --version 1.0.0
  python tools/build_installer.py --skip-pyinstaller
"""

from __future__ import annotations

import argparse
import shutil
import subprocess
import sys
from pathlib import Path

APP_DIR = Path(__file__).resolve().parents[1]
WORKSPACE_ROOT = APP_DIR.parent
DIST_DIR = APP_DIR / "dist"
STAGE_DIR = APP_DIR / "build" / "installer_stage" / "SekaiRender"
ASSETS_DIR = APP_DIR / "assets"
NSI_SCRIPT = APP_DIR / "tools" / "installer.nsi"
BUILD_STANDALONE = APP_DIR / "tools" / "build_standalone.py"


def find_makensis() -> Path:
    candidates: list[Path] = [
        WORKSPACE_ROOT / "temp" / "nsis" / "nsis-3.11" / "makensis.exe",
        WORKSPACE_ROOT / "temp" / "nsis" / "makensis.exe",
        Path(r"C:\Program Files (x86)\NSIS\makensis.exe"),
        Path(r"C:\Program Files\NSIS\makensis.exe"),
    ]
    found = shutil.which("makensis")
    if found:
        candidates.insert(0, Path(found))
    for c in candidates:
        if c.is_file():
            return c.resolve()
    raise FileNotFoundError(
        "makensis.exe not found. Download portable NSIS 3.x into temp/nsis/ or install NSIS."
    )


def main() -> int:
    parser = argparse.ArgumentParser(description="Build SekaiRender Windows Setup installer")
    parser.add_argument("--version", default="1.0.0", help="Installer version string (default: 1.0.0)")
    parser.add_argument(
        "--skip-pyinstaller",
        action="store_true",
        help="Reuse existing SekaiRender.exe + _internal/ from dist/SekaiRender",
    )
    parser.add_argument(
        "--app-dir",
        type=Path,
        default=None,
        help="Source directory containing SekaiRender.exe and _internal/ (defaults to dist/SekaiRender)",
    )
    parser.add_argument(
        "--player-dir",
        type=Path,
        default=None,
        help="Optional Unity standalone player directory (defaults to dist/player)",
    )
    args = parser.parse_args()

    makensis = find_makensis()
    for req in ("app_icon.ico", "installer_welcome.bmp", "installer_header.bmp"):
        if not (ASSETS_DIR / req).is_file():
            raise FileNotFoundError(f"Missing installer asset: {ASSETS_DIR / req}")

    # 1. Rebuild dist/SekaiRender (with icon) if needed, then stage a clean minimal-data copy
    if not args.skip_pyinstaller:
        print("[build_installer] Rebuilding SekaiRender.exe with embedded icon...")
        proc = subprocess.run([sys.executable, str(BUILD_STANDALONE)], cwd=str(APP_DIR))
        if proc.returncode != 0:
            raise RuntimeError(f"build_standalone.py failed (rc={proc.returncode})")

    print(f"[build_installer] Staging lean --minimal-data tree at {STAGE_DIR}...")
    if STAGE_DIR.exists():
        shutil.rmtree(STAGE_DIR)
    STAGE_DIR.mkdir(parents=True, exist_ok=True)

    # Copy freshly built SekaiRender.exe + _internal/ into stage, then run minimal-data assembly
    src_dist = args.app_dir.resolve() if args.app_dir else (DIST_DIR / "SekaiRender")
    shutil.copy2(src_dist / "SekaiRender.exe", STAGE_DIR / "SekaiRender.exe")
    shutil.copytree(src_dist / "_internal", STAGE_DIR / "_internal")
    stage_cmd = [sys.executable, str(BUILD_STANDALONE), "--minimal-data", "--skip-pyinstaller", "--out-dir", str(STAGE_DIR)]
    if args.player_dir:
        stage_cmd.extend(["--player-dir", str(args.player_dir.resolve())])
    proc2 = subprocess.run(stage_cmd, cwd=str(APP_DIR))
    if proc2.returncode != 0:
        raise RuntimeError(f"Minimal staging failed (rc={proc2.returncode})")

    # Strip any local runtime logs or temp configs from stage/data
    for junk in ("unity_render.log", "unity_live.log", "mv_config.json", "presets.json"):
        p = STAGE_DIR / "data" / junk
        if p.is_file():
            p.unlink()

    # 2. Compile Setup EXE via NSIS (LZMA solid compression)
    out_exe = DIST_DIR / "SekaiRender-Setup.exe"
    if out_exe.is_file():
        out_exe.unlink()

    cmd = [
        str(makensis),
        "/V3",
        "/INPUTCHARSET",
        "UTF8",
        f"/DAPP_VERSION={args.version}",
        f"/DSTAGE_DIR={STAGE_DIR}",
        f"/DASSETS_DIR={ASSETS_DIR}",
        f"/DOUT_FILE={out_exe}",
        str(NSI_SCRIPT),
    ]
    print(f"[build_installer] Compiling Windows installer with {makensis}...")
    proc3 = subprocess.run(cmd, cwd=str(APP_DIR))
    if proc3.returncode != 0 or not out_exe.is_file():
        raise RuntimeError(f"NSIS compilation failed (rc={proc3.returncode})")

    size_mb = out_exe.stat().st_size / (1024 * 1024)
    print(f"\n[build_installer] SUCCESS: {out_exe} ({size_mb:.1f} MB)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
