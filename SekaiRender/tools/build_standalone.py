"""Build the portable standalone Windows desktop app (`dist/SekaiRender/`).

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
OUT_APP_DIR = DIST_DIR / "SekaiRender"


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


def run_pyinstaller(python_exe: Path, dist_parent: Path | None = None) -> None:
    BUILD_DIR.mkdir(parents=True, exist_ok=True)
    target_dist = dist_parent or DIST_DIR
    icon_path = APP_DIR / "assets" / "app_icon.ico"
    cmd = [
        str(python_exe),
        "-m",
        "PyInstaller",
        "--noconfirm",
        "--clean",
        "--onedir",
        "--windowed",
        "--name",
        "SekaiRender",
        "--distpath",
        str(target_dist),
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
        "numpy",
        "--hidden-import",
        "msgpack",
        "--hidden-import",
        "sssekai.__main__",
        "--hidden-import",
        "coloredlogs",
        "--hidden-import",
        "tqdm",
    ]
    if icon_path.is_file():
        cmd.extend(["--icon", str(icon_path)])
    cmd.append(str(APP_DIR / "app.py"))
    print("[build_standalone] Running PyInstaller...")
    proc = subprocess.run(cmd, cwd=str(APP_DIR))
    if proc.returncode != 0:
        raise RuntimeError(f"PyInstaller failed with exit code {proc.returncode}")


def assemble_portable_bundle(
    minimal_data: bool,
    out_dir: Path | None = None,
    player_dir: Path | None = None,
) -> None:
    target_dir = out_dir or OUT_APP_DIR
    src_player = player_dir.resolve() if player_dir else PLAYER_SRC_DIR
    if not (src_player / "SekaiMvPlayer.exe").is_file():
        raise FileNotFoundError(
            f"Standalone Unity player missing: {src_player / 'SekaiMvPlayer.exe'}\n"
            "Build it first via BuildMvScene.BuildStandalonePlayer."
        )
    ffmpeg_src = _find_ffmpeg()
    vgm_src = APP_DIR / "tools" / "vgmstream"
    if not (vgm_src / "vgmstream-cli.exe").is_file():
        raise FileNotFoundError(f"vgmstream-cli.exe missing under {vgm_src}")

    print(f"[build_standalone] Copying Unity standalone player from {src_player}...")
    _copy_tree(
        src_player,
        target_dir / "player",
        ignore_names={"SekaiMvPlayer_BurstDebugInformation_DoNotShip"},
    )

    print(f"[build_standalone] Copying ffmpeg ({ffmpeg_src}) and vgmstream...")
    ff_dst = target_dir / "tools" / "ffmpeg"
    ff_dst.mkdir(parents=True, exist_ok=True)
    shutil.copy2(ffmpeg_src, ff_dst / "ffmpeg.exe")
    _copy_tree(vgm_src, target_dir / "tools" / "vgmstream")

    print("[build_standalone] Populating data/...")
    src_data = APP_DIR / "data"
    dst_data = target_dir / "data"
    dst_data.mkdir(parents=True, exist_ok=True)

    # Never bundle developer app_settings.json so fresh installs get defaults and upgrades preserve user settings
    for fname in ("abcache.db", "abcache_slim.msgpack", "costumes_index.msgpack"):
        fp = src_data / fname
        if fp.is_file():
            shutil.copy2(fp, dst_data / fname)

    _copy_tree(src_data / "master", dst_data / "master")

    if minimal_data:
        _copy_tree(src_data / "bundles" / "shader", dst_data / "bundles" / "shader")
        # Include compact (~12 MB) Gacha 3D + audio bundles so Gacha mode works out-of-the-box
        for rel in (
            "live_pv/sp/gacha",
            "live_pv/model/characterv2/face/common",
            "live_pv/model/character_settings/water_eye_preset",
            "gacha/sound/se/se_gacha",
            "sound/menu/menu_bgm/gacha_3rd",
        ):
            src_item = src_data / "bundles" / rel
            dst_item = dst_data / "bundles" / rel
            if src_item.is_dir():
                _copy_tree(src_item, dst_item)
            elif src_item.is_file():
                dst_item.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(src_item, dst_item)
        (dst_data / "bundles_win64").mkdir(parents=True, exist_ok=True)
        # Bundle compact character portraits + song jackets (~4-5 MB) so the Song Browser renders artwork instantly offline
        for tsub in ("char", "jacket"):
            if (src_data / "thumbs" / tsub).is_dir():
                _copy_tree(src_data / "thumbs" / tsub, dst_data / "thumbs" / tsub)
        (dst_data / "thumbs" / "costume").mkdir(parents=True, exist_ok=True)
        (dst_data / "audio").mkdir(parents=True, exist_ok=True)
    else:
        _copy_tree(src_data / "bundles", dst_data / "bundles")
        _copy_tree(src_data / "bundles_win64", dst_data / "bundles_win64")
        _copy_tree(src_data / "thumbs", dst_data / "thumbs")
        _copy_tree(src_data / "audio", dst_data / "audio")

    (target_dir / "output").mkdir(parents=True, exist_ok=True)

    required_files = [
        target_dir / "SekaiRender.exe",
        target_dir / "_internal" / "ui" / "index.html",
        target_dir / "player" / "SekaiMvPlayer.exe",
        target_dir / "tools" / "ffmpeg" / "ffmpeg.exe",
        target_dir / "tools" / "vgmstream" / "vgmstream-cli.exe",
        target_dir / "data" / "abcache.db",
        target_dir / "data" / "master" / "musics.json",
    ]
    missing = [str(p) for p in required_files if not p.is_file()]
    if missing:
        raise RuntimeError(f"Portable bundle verification failed; missing files: {missing}")

    print("\n[build_standalone] Portable app assembled successfully:")
    print(f"  Root:          {target_dir}")
    print(f"  Total size:    {_dir_size_mb(target_dir):.1f} MB")
    print(f"  _internal/:    {_dir_size_mb(target_dir / '_internal'):.1f} MB")
    print(f"  player/:       {_dir_size_mb(target_dir / 'player'):.1f} MB")
    print(f"  tools/:        {_dir_size_mb(target_dir / 'tools'):.1f} MB")
    print(f"  data/:         {_dir_size_mb(target_dir / 'data'):.1f} MB")


def main() -> int:
    parser = argparse.ArgumentParser(description="Build standalone SekaiRender desktop bundle")
    parser.add_argument(
        "--minimal-data",
        action="store_true",
        help="Copy only master DB, abcache.db, and shader/* (downloads MVs on demand)",
    )
    parser.add_argument(
        "--skip-pyinstaller",
        action="store_true",
        help="Skip PyInstaller rebuild and only re-copy player/tools/data into target output folder",
    )
    parser.add_argument(
        "--out-dir",
        type=Path,
        default=None,
        help="Optional target output directory (defaults to dist/SekaiRender)",
    )
    parser.add_argument(
        "--player-dir",
        type=Path,
        default=None,
        help="Optional Unity standalone player directory (defaults to dist/player)",
    )
    args = parser.parse_args()

    out_dir = args.out_dir.resolve() if args.out_dir else OUT_APP_DIR
    if not args.skip_pyinstaller:
        run_pyinstaller(Path(sys.executable), dist_parent=out_dir.parent)
        built = out_dir.parent / "SekaiRender"
        if built != out_dir:
            if out_dir.exists():
                shutil.rmtree(out_dir)
            built.rename(out_dir)
    assemble_portable_bundle(minimal_data=args.minimal_data, out_dir=out_dir, player_dir=args.player_dir)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
