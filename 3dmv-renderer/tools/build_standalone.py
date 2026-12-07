"""Build the portable standalone Windows desktop app (`dist/Sekai3DMVStudio/`).

Prerequisites:
  1. Build `dist/player/SekaiMvPlayer.exe` once via Unity batchmode:
     Unity.exe -batchmode -quit -projectPath data/unity_project -executeMethod BuildMvScene.BuildStandalonePlayer
  2. Install PyInstaller in the project virtualenv (`uv pip install pyinstaller`).

Usage:
  python tools/build_standalone.py                # Full self-contained bundle (with cached bundles)
  python tools/build_standalone.py --minimal-data # Lean release bundle (master DB + abcache + shader/* only)
"""

from __future__ import annotations

import argparse
import shutil
import subprocess
import sys
from pathlib import Path

APP_DIR = Path(__file__).resolve().parents[1]
DIST_DIR = APP_DIR / "dist"
BUILD_DIR = APP_DIR / "build" / "pyinstaller"
PLAYER_SRC_DIR = DIST_DIR / "player"
OUT_APP_DIR = DIST_DIR / "Sekai3DMVStudio"


def _find_ffmpeg() -> Path:
    candidates: list[Path] = [
        APP_DIR / "tools" / "ffmpeg" / "ffmpeg.exe",
    ]
    which_ff = shutil.which("ffmpeg")
    if which_ff:
        candidates.append(Path(which_ff))
    winget_root = Path.home() / "AppData" / "Local" / "Microsoft" / "WinGet" / "Packages"
    if winget_root.is_dir():
        candidates.extend(winget_root.glob("Gyan.FFmpeg*/**/bin/ffmpeg.exe"))
    for c in candidates:
        if c.is_file():
            return c.resolve()
    raise FileNotFoundError("ffmpeg.exe not found in tools/ffmpeg, PATH, or WinGet packages.")


def _copy_tree(src: Path, dst: Path, ignore_names: set[str] | None = None) -> None:
    if not src.exists():
        return
    if dst.exists():
        shutil.rmtree(dst)
    ignore = shutil.ignore_patterns(*(ignore_names or set())) if ignore_names else None
    shutil.copytree(src, dst, ignore=ignore)


def _dir_size_mb(path: Path) -> float:
    if not path.exists():
        return 0.0
    if path.is_file():
        return path.stat().st_size / (1024 * 1024)
    total = sum(p.stat().st_size for p in path.rglob("*") if p.is_file())
    return total / (1024 * 1024)


def run_pyinstaller(python_exe: Path) -> None:
    BUILD_DIR.mkdir(parents=True, exist_ok=True)
    cmd = [
        str(python_exe),
        "-m",
        "PyInstaller",
        "--noconfirm",
        "--clean",
        "--onedir",
        "--windowed",
        "--name",
        "Sekai3DMVStudio",
        "--distpath",
        str(DIST_DIR),
        "--workpath",
        str(BUILD_DIR / "work"),
        "--specpath",
        str(BUILD_DIR),
        "--paths",
        str(APP_DIR),
        "--add-data",
        f"{APP_DIR / 'ui'};ui",
        "--collect-all",
        "UnityPy",
        "--collect-all",
        "sssekai",
        "--collect-all",
        "webview",
        "--collect-all",
        "pythonnet",
        "--collect-all",
        "clr_loader",
        "--collect-all",
        "certifi",
        "--collect-all",
        "tpk_ar",
        "--collect-all",
        "fmod_toolkit",
        "--collect-all",
        "astc_encoder",
        "--collect-all",
        "etcpak",
        "--collect-all",
        "texture2ddecoder",
        "--collect-all",
        "archspec",
        "--hidden-import",
        "lz4.block",
        "--hidden-import",
        "brotli",
        "--hidden-import",
        "Crypto.Cipher.AES",
        "--hidden-import",
        "PIL.Image",
        "--hidden-import",
        "msgpack",
        "--hidden-import",
        "sssekai.__main__",
        "--hidden-import",
        "coloredlogs",
        "--hidden-import",
        "tqdm",
        str(APP_DIR / "app.py"),
    ]
    print("[build_standalone] Running PyInstaller...")
    proc = subprocess.run(cmd, cwd=str(APP_DIR))
    if proc.returncode != 0:
        raise RuntimeError(f"PyInstaller failed with exit code {proc.returncode}")


def assemble_portable_bundle(minimal_data: bool) -> None:
    if not (PLAYER_SRC_DIR / "SekaiMvPlayer.exe").is_file():
        raise FileNotFoundError(
            f"Standalone Unity player missing: {PLAYER_SRC_DIR / 'SekaiMvPlayer.exe'}\n"
            "Build it first via BuildMvScene.BuildStandalonePlayer."
        )
    ffmpeg_src = _find_ffmpeg()
    vgm_src = APP_DIR / "tools" / "vgmstream"
    if not (vgm_src / "vgmstream-cli.exe").is_file():
        raise FileNotFoundError(f"vgmstream-cli.exe missing under {vgm_src}")

    print("[build_standalone] Copying Unity standalone player...")
    _copy_tree(
        PLAYER_SRC_DIR,
        OUT_APP_DIR / "player",
        ignore_names={"SekaiMvPlayer_BurstDebugInformation_DoNotShip"},
    )

    print(f"[build_standalone] Copying ffmpeg ({ffmpeg_src}) and vgmstream...")
    ff_dst = OUT_APP_DIR / "tools" / "ffmpeg"
    ff_dst.mkdir(parents=True, exist_ok=True)
    shutil.copy2(ffmpeg_src, ff_dst / "ffmpeg.exe")
    _copy_tree(vgm_src, OUT_APP_DIR / "tools" / "vgmstream")

    print("[build_standalone] Populating data/...")
    src_data = APP_DIR / "data"
    dst_data = OUT_APP_DIR / "data"
    dst_data.mkdir(parents=True, exist_ok=True)

    for fname in ("abcache.db", "abcache_slim.msgpack", "costumes_index.msgpack", "app_settings.json"):
        fp = src_data / fname
        if fp.is_file():
            shutil.copy2(fp, dst_data / fname)

    _copy_tree(src_data / "master", dst_data / "master")

    if minimal_data:
        _copy_tree(src_data / "bundles" / "shader", dst_data / "bundles" / "shader")
        (dst_data / "bundles_win64").mkdir(parents=True, exist_ok=True)
        (dst_data / "thumbs").mkdir(parents=True, exist_ok=True)
        (dst_data / "audio").mkdir(parents=True, exist_ok=True)
    else:
        _copy_tree(src_data / "bundles", dst_data / "bundles")
        _copy_tree(src_data / "bundles_win64", dst_data / "bundles_win64")
        _copy_tree(src_data / "thumbs", dst_data / "thumbs")
        _copy_tree(src_data / "audio", dst_data / "audio")

    (OUT_APP_DIR / "output").mkdir(parents=True, exist_ok=True)

    required_files = [
        OUT_APP_DIR / "Sekai3DMVStudio.exe",
        OUT_APP_DIR / "_internal" / "ui" / "index.html",
        OUT_APP_DIR / "player" / "SekaiMvPlayer.exe",
        OUT_APP_DIR / "tools" / "ffmpeg" / "ffmpeg.exe",
        OUT_APP_DIR / "tools" / "vgmstream" / "vgmstream-cli.exe",
        OUT_APP_DIR / "data" / "abcache.db",
        OUT_APP_DIR / "data" / "master" / "musics.json",
    ]
    missing = [str(p) for p in required_files if not p.is_file()]
    if missing:
        raise RuntimeError(f"Portable bundle verification failed; missing files: {missing}")

    print("\n[build_standalone] Portable app assembled successfully:")
    print(f"  Root:          {OUT_APP_DIR}")
    print(f"  Total size:    {_dir_size_mb(OUT_APP_DIR):.1f} MB")
    print(f"  _internal/:    {_dir_size_mb(OUT_APP_DIR / '_internal'):.1f} MB")
    print(f"  player/:       {_dir_size_mb(OUT_APP_DIR / 'player'):.1f} MB")
    print(f"  tools/:        {_dir_size_mb(OUT_APP_DIR / 'tools'):.1f} MB")
    print(f"  data/:         {_dir_size_mb(OUT_APP_DIR / 'data'):.1f} MB")


def main() -> int:
    parser = argparse.ArgumentParser(description="Build standalone Sekai3DMVStudio desktop bundle")
    parser.add_argument(
        "--minimal-data",
        action="store_true",
        help="Copy only master DB, abcache.db, and shader/* (downloads MVs on demand)",
    )
    parser.add_argument(
        "--skip-pyinstaller",
        action="store_true",
        help="Skip PyInstaller rebuild and only re-copy player/tools/data into dist/Sekai3DMVStudio",
    )
    args = parser.parse_args()

    if not args.skip_pyinstaller:
        run_pyinstaller(Path(sys.executable))
    assemble_portable_bundle(minimal_data=args.minimal_data)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
