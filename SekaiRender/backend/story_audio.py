"""CriWare .acb/.awb audio extraction and cached WAV decoding for Story Reader."""

from __future__ import annotations

import concurrent.futures
import json
import os
import subprocess
import warnings
from pathlib import Path

import UnityPy

from .config import AUDIO_DIR, BUNDLES_DIR, UNITY_FALLBACK_VERSION, VGMSTREAM_CLI_EXE, find_vgmstream_cli

UnityPy.config.FALLBACK_UNITY_VERSION = UNITY_FALLBACK_VERSION
warnings.filterwarnings("ignore", category=UserWarning, module=r"UnityPy(\.|$)")

_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


def decode_story_audio_bundle(bundle_rel: str, out_dir: Path) -> dict[str, str]:
    """Extract CriWare .acb/.awb TextAssets from a JP audio bundle and batch-decode all named cues to WAV."""
    src = BUNDLES_DIR / bundle_rel
    if not src.is_file():
        return {}
    vgm_cli = find_vgmstream_cli()
    if not vgm_cli:
        raise FileNotFoundError(f"vgmstream-cli missing at {VGMSTREAM_CLI_EXE} and not found on PATH")

    out_dir.mkdir(parents=True, exist_ok=True)
    marker = out_dir / ".decoded_cues.json"
    sig = f"{src.stat().st_size}:{src.stat().st_mtime_ns}"
    if marker.is_file():
        try:
            cached = json.loads(marker.read_text(encoding="utf-8"))
            if cached.get("sig") == sig and isinstance(cached.get("cues"), dict):
                if all(Path(p).is_file() for p in cached["cues"].values()):
                    return cached["cues"]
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
            # Fallback single-stream decode (e.g. single BGM track)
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
        # Also alias bundle stem (e.g. bgm00170) to the first decoded wav if single track
        if acb.stem not in cues and len(cues) == 1:
            cues[acb.stem] = next(iter(cues.values()))

    marker.write_text(json.dumps({"sig": sig, "cues": cues}, indent=2), encoding="utf-8")
    return cues


def decode_story_audio_bundles(audio_bundles: list[str], scenario_id: str) -> dict[str, str]:
    """Decode all voice, BGM, and SE bundles for a story episode in parallel into a unified {cueName: wavPath} map."""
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
        return {}

    audio_map: dict[str, str] = {}
    workers = max(1, min(6, len(tasks)))
    with concurrent.futures.ThreadPoolExecutor(max_workers=workers) as pool:
        futs = [pool.submit(decode_story_audio_bundle, b, out_dir) for b, out_dir in tasks]
        for fut in futs:
            cues = fut.result()
            if cues:
                audio_map.update(cues)
    return audio_map
