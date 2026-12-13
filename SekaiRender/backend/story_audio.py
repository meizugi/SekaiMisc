"""CriWare .acb/.awb audio extraction and cached WAV decoding for Story Reader."""

from __future__ import annotations

import concurrent.futures
import json
import os
import re
import subprocess
import warnings
from pathlib import Path
from typing import Any

import UnityPy

from .config import AUDIO_DIR, BUNDLES_DIR, UNITY_FALLBACK_VERSION, VGMSTREAM_CLI_EXE, find_vgmstream_cli

UnityPy.config.FALLBACK_UNITY_VERSION = UNITY_FALLBACK_VERSION
warnings.filterwarnings("ignore", category=UserWarning, module=r"UnityPy(\.|$)")

_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


def _probe_acb_loop_points(vgm_cli: str, acb_path: Path) -> dict[str, dict[str, float]]:
    """Query vgmstream-cli -m metadata to extract native CriWare loop start/end seconds per stream."""
    loops: dict[str, dict[str, float]] = {}
    try:
        proc = subprocess.run(
            [str(vgm_cli), "-m", "-S", "0", str(acb_path)],
            capture_output=True,
            text=True,
            creationflags=_NO_WINDOW,
            timeout=10,
        )
        if proc.returncode != 0 or not proc.stdout:
            return loops
        cur_name = acb_path.stem
        cur_rate = 44100.0
        cur_start = -1
        cur_end = -1

        def _flush() -> None:
            if cur_start >= 0 and cur_end > cur_start and cur_rate > 0:
                loops[cur_name] = {
                    "loopStartSec": round(cur_start / cur_rate, 6),
                    "loopEndSec": round(cur_end / cur_rate, 6),
                }

        for line in proc.stdout.splitlines():
            ls = line.strip()
            if ls.startswith("metadata for "):
                _flush()
                cur_name = acb_path.stem
                cur_rate = 44100.0
                cur_start = -1
                cur_end = -1
            elif ls.startswith("stream name:"):
                val = ls.split(":", 1)[1].strip()
                if val:
                    cur_name = val
            elif ls.startswith("sample rate:"):
                m = re.search(r"(\d+)", ls)
                if m:
                    cur_rate = float(m.group(1))
            elif ls.startswith("loop start:"):
                m = re.search(r"(\d+)\s+samples", ls)
                if m:
                    cur_start = int(m.group(1))
            elif ls.startswith("loop end:"):
                m = re.search(r"(\d+)\s+samples", ls)
                if m:
                    cur_end = int(m.group(1))
        _flush()
    except Exception:
        pass
    return loops


def decode_story_audio_bundle_with_meta(bundle_rel: str, out_dir: Path) -> tuple[dict[str, str], dict[str, dict[str, float]]]:
    """Extract CriWare .acb/.awb TextAssets from a JP audio bundle and batch-decode all named cues + BGM loop metadata."""
    src = BUNDLES_DIR / bundle_rel
    if not src.is_file():
        return {}, {}
    vgm_cli = find_vgmstream_cli()
    if not vgm_cli:
        raise FileNotFoundError(f"vgmstream-cli missing at {VGMSTREAM_CLI_EXE} and not found on PATH")

    out_dir.mkdir(parents=True, exist_ok=True)
    is_bgm = "/bgm/" in bundle_rel
    marker = out_dir / ".decoded_cues.json"
    sig = f"{src.stat().st_size}:{src.stat().st_mtime_ns}"
    if marker.is_file():
        try:
            cached = json.loads(marker.read_text(encoding="utf-8"))
            if cached.get("sig") == sig and isinstance(cached.get("cues"), dict):
                if (not is_bgm or "loops" in cached) and all(Path(p).is_file() for p in cached["cues"].values()):
                    return cached["cues"], cached.get("loops") or {}
        except Exception:
            pass

    env = UnityPy.load(str(src))
    acb_files: list[Path] = []
    for obj in env.objects:
        if obj.type.name != "TextAsset":
            continue
        ta = obj.read()
        raw = ta.m_Script.encode("utf-8", "surrogateescape") if isinstance(ta.m_Script, str) else bytes(ta.m_Script)
        name = str(ta.m_Name or "audio.acb")
        dst = out_dir / name
        dst.write_bytes(raw)
        if name.lower().endswith(".acb"):
            acb_files.append(dst)

    cues: dict[str, str] = {}
    loops: dict[str, dict[str, float]] = {}
    for acb in acb_files:
        # Decode all subsongs in one single vgmstream-cli call using cue stream name (?n)
        out_pat = str(out_dir / "?n.wav")
        proc = subprocess.run(
            [str(vgm_cli), "-S", "0", "-o", out_pat, str(acb)],
            capture_output=True,
            text=True,
            creationflags=_NO_WINDOW,
        )
        if proc.returncode != 0:
            single_wav = out_dir / f"{acb.stem}.wav"
            p2 = subprocess.run(
                [str(vgm_cli), "-o", str(single_wav), str(acb)],
                capture_output=True,
                text=True,
                creationflags=_NO_WINDOW,
            )
            if p2.returncode == 0 and single_wav.is_file():
                cues[acb.stem] = str(single_wav.resolve())

        for wav in out_dir.glob("*.wav"):
            if wav.stat().st_size > 44:
                cues[wav.stem] = str(wav.resolve())
        if acb.stem not in cues and len(cues) == 1:
            cues[acb.stem] = next(iter(cues.values()))

        if is_bgm:
            acb_loops = _probe_acb_loop_points(str(vgm_cli), acb)
            loops.update(acb_loops)
            if acb.stem not in loops and len(acb_loops) == 1:
                loops[acb.stem] = next(iter(acb_loops.values()))

    marker.write_text(json.dumps({"sig": sig, "cues": cues, "loops": loops}, indent=2), encoding="utf-8")
    return cues, loops


def decode_story_audio_bundle(bundle_rel: str, out_dir: Path) -> dict[str, str]:
    cues, _ = decode_story_audio_bundle_with_meta(bundle_rel, out_dir)
    return cues


def decode_story_audio_bundles_with_meta(
    audio_bundles: list[str], scenario_id: str
) -> tuple[dict[str, str], dict[str, dict[str, float]]]:
    """Decode all voice, BGM, and SE bundles for a story episode in parallel into (cues, bgm_loops)."""
    tasks: list[tuple[str, Path]] = []
    seen: set[str] = set()
    for b in audio_bundles:
        if not b or b in seen:
            continue
        seen.add(b)
        safe = b.replace("/", "__").replace("\\", "__")
        if "/bgm/" in b:
            out_dir = AUDIO_DIR / "story_bgm" / Path(b).name
        elif "/se/" in b or b.endswith("scenario_se"):
            out_dir = AUDIO_DIR / "story_se" / safe
        else:
            out_dir = AUDIO_DIR / "story_voice" / (scenario_id or safe)
        tasks.append((b, out_dir))

    if not tasks:
        return {}, {}

    audio_map: dict[str, str] = {}
    bgm_loops: dict[str, dict[str, float]] = {}
    workers = max(1, min(6, len(tasks)))
    with concurrent.futures.ThreadPoolExecutor(max_workers=workers) as pool:
        futs = [pool.submit(decode_story_audio_bundle_with_meta, b, out_dir) for b, out_dir in tasks]
        for fut in futs:
            cues, loops = fut.result()
            if cues:
                audio_map.update(cues)
            if loops:
                bgm_loops.update(loops)
    return audio_map, bgm_loops


def decode_story_audio_bundles(audio_bundles: list[str], scenario_id: str) -> dict[str, str]:
    audio_map, _ = decode_story_audio_bundles_with_meta(audio_bundles, scenario_id)
    return audio_map
