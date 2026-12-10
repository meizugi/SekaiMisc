#!/usr/bin/env python3
"""Sync SekaiRender source files from the dev workspace into the SekaiMisc git checkout.

Usage:
  python tools/sync_to_repo.py [--dry-run] [--repo E:/Sekai-Modding/temp/resekai_build/SekaiMisc]
"""
from __future__ import annotations

import argparse
import filecmp
import shutil
from pathlib import Path

DEFAULT_SRC = Path(__file__).resolve().parents[1]
DEFAULT_REPO = DEFAULT_SRC.parent / "temp" / "resekai_build" / "SekaiMisc"

SYNC_ROOT_FILES = ("app.py", "README.md", "requirements.txt", "run.bat")
SYNC_SUBDIRS = ("backend", "ui", "unity", "tools")
SKIP_DIR_NAMES = {"__pycache__", "bin", "obj", "vgmstream", "ffmpeg", ".git"}
SKIP_SUFFIXES = {".pyc", ".pyo", ".exe", ".dll", ".pdb", ".zip", ".mp4", ".log", ".tmp"}


def collect_source_files(root: Path) -> set[Path]:
    files: set[Path] = set()
    for name in SYNC_ROOT_FILES:
        p = root / name
        if p.is_file():
            files.add(Path(name))
    for sub in SYNC_SUBDIRS:
        sdir = root / sub
        if not sdir.is_dir():
            continue
        for f in sdir.rglob("*"):
            if not f.is_file():
                continue
            rel = f.relative_to(root)
            if any(part in SKIP_DIR_NAMES for part in rel.parts):
                continue
            if f.suffix.lower() in SKIP_SUFFIXES:
                continue
            files.add(rel)
    return files


def main() -> int:
    parser = argparse.ArgumentParser(description="Sync SekaiRender source files into SekaiMisc/SekaiRender.")
    parser.add_argument("--src", type=Path, default=DEFAULT_SRC)
    parser.add_argument("--repo", type=Path, default=DEFAULT_REPO)
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args()

    src_root = args.src.resolve()
    dst_root = (args.repo / "SekaiRender").resolve()
    if not dst_root.is_dir():
        raise SystemExit(f"Target SekaiRender directory not found: {dst_root}")

    src_files = collect_source_files(src_root)
    dst_files = collect_source_files(dst_root)

    added, modified, deleted = [], [], []
    for rel in sorted(src_files):
        sf = src_root / rel
        df = dst_root / rel
        if not df.is_file():
            added.append(rel)
            if not args.dry_run:
                df.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(sf, df)
        elif not filecmp.cmp(sf, df, shallow=False):
            modified.append(rel)
            if not args.dry_run:
                shutil.copy2(sf, df)

    for rel in sorted(dst_files - src_files):
        df = dst_root / rel
        deleted.append(rel)
        if not args.dry_run:
            df.unlink(missing_ok=True)

    tag = " (DRY-RUN)" if args.dry_run else ""
    print(f"[sync_to_repo{tag}] {src_root} -> {dst_root}")
    for r in added:
        print(f"  [ADD] {r.as_posix()}")
    for r in modified:
        print(f"  [MOD] {r.as_posix()}")
    for r in deleted:
        print(f"  [DEL] {r.as_posix()}")
    print(f"Summary: +{len(added)} added, ~{len(modified)} modified, -{len(deleted)} deleted.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
