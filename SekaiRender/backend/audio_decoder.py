"""Extract and decode Project SEKAI music/long/* CRI ACB bundles to WAV via vgmstream-cli."""

from __future__ import annotations

import os
import shutil
import struct
import subprocess
import tempfile
import wave
from pathlib import Path

import UnityPy

from .config import AUDIO_DIR, BUNDLES_DIR, UNITY_FALLBACK_VERSION, VGMSTREAM_CLI_EXE

UnityPy.config.FALLBACK_UNITY_VERSION = UNITY_FALLBACK_VERSION
_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


def _find_vgmstream_cli() -> str:
    if VGMSTREAM_CLI_EXE.is_file():
        return str(VGMSTREAM_CLI_EXE)
    found = shutil.which("vgmstream-cli")
    if found:
        return found
    raise FileNotFoundError(
        f"vgmstream-cli not found at {VGMSTREAM_CLI_EXE} or on PATH. "
        "Project SEKAI uses CRI HCA v3.0, which FFmpeg's built-in HCA decoder misparses into static noise."
    )


def extract_hca_from_acb(acb_bytes: bytes) -> bytes:
    """Locate the embedded AFS2 container inside an ACB blob and return the first HCA track."""
    idx = acb_bytes.find(b"AFS2")
    if idx == -1:
        # Check if raw HCA directly
        hca_idx = acb_bytes.find(b"HCA\x00")
        if hca_idx != -1:
            return acb_bytes[hca_idx:]
        raise ValueError("No AFS2 or HCA header found in ACB payload.")

    afs = acb_bytes[idx:]
    if len(afs) < 16:
        raise ValueError("Truncated AFS2 header.")
    magic, ver, off_size, id_size, _pad, count, align, _key = struct.unpack_from("<4sBBBBIHH", afs, 0)
    if magic != b"AFS2" or count < 1:
        raise ValueError(f"Invalid AFS2 header: magic={magic!r}, count={count}")

    pos = 16 + count * id_size
    off_fmt = "<I" if off_size == 4 else "<H"
    offsets = [struct.unpack_from(off_fmt, afs, pos + i * off_size)[0] for i in range(count + 1)]

    start = offsets[0]
    if align > 0 and (start % align) != 0:
        start += align - (start % align)
    end = offsets[1]
    if end <= start or end > len(afs):
        raise ValueError(f"Invalid AFS2 track bounds [{start}:{end}] (len={len(afs)})")
    return afs[start:end]


def decode_vocal_bundle_to_wav(vocal_assetbundle_name: str, force: bool = False) -> tuple[Path, float]:
    """Decode `music/long/{vocal_assetbundle_name}` into `data/audio/{vocal}.wav`.

    Returns `(wav_path, duration_seconds)`.
    """
    AUDIO_DIR.mkdir(parents=True, exist_ok=True)
    wav_path = AUDIO_DIR / f"{vocal_assetbundle_name}.wav"

    if wav_path.is_file() and wav_path.stat().st_size > 44 and not force:
        return wav_path, probe_duration(wav_path)

    bundle_path = BUNDLES_DIR / "music" / "long" / vocal_assetbundle_name
    if not bundle_path.is_file():
        raise FileNotFoundError(f"Audio bundle not downloaded: {bundle_path}")

    env = UnityPy.load(str(bundle_path))
    acb_bytes: bytes | None = None
    for obj in env.objects:
        if obj.type.name == "TextAsset":
            data = obj.read()
            script = data.m_Script
            raw = script.encode("utf-8", "surrogateescape") if isinstance(script, str) else bytes(script)
            if b"@UTF" in raw[:16] or b"AFS2" in raw or b"HCA\x00" in raw:
                acb_bytes = raw
                break

    if acb_bytes is None:
        raise RuntimeError(f"No ACB TextAsset found in bundle {bundle_path}")

    hca_bytes = extract_hca_from_acb(acb_bytes)
    vgmstream_cli = _find_vgmstream_cli()

    with tempfile.TemporaryDirectory(prefix="sekai_hca_") as tmp:
        hca_path = Path(tmp) / f"{vocal_assetbundle_name}.hca"
        hca_path.write_bytes(hca_bytes)
        tmp_wav = Path(tmp) / f"{vocal_assetbundle_name}.wav"
        res = subprocess.run(
            [vgmstream_cli, "-i", "-o", str(tmp_wav), str(hca_path)],
            capture_output=True,
            text=True,
            creationflags=_NO_WINDOW,
        )
        if res.returncode != 0 or not tmp_wav.is_file():
            raise RuntimeError(f"vgmstream-cli HCA decode failed (rc={res.returncode}): {res.stderr.strip() or res.stdout.strip()}")
        wav_path.write_bytes(tmp_wav.read_bytes())

    return wav_path, probe_duration(wav_path)


def probe_duration(media_path: Path) -> float:
    if media_path.suffix.lower() == ".wav" and media_path.is_file():
        try:
            with wave.open(str(media_path), "rb") as wf:
                rate = wf.getframerate()
                if rate > 0:
                    return float(wf.getnframes()) / float(rate)
        except Exception:
            pass
    ffprobe = shutil.which("ffprobe")
    if not ffprobe:
        return 0.0
    res = subprocess.run(
        [
            ffprobe,
            "-v",
            "error",
            "-show_entries",
            "format=duration",
            "-of",
            "default=noprint_wrappers=1:nokey=1",
            str(media_path),
        ],
        capture_output=True,
        text=True,
        creationflags=_NO_WINDOW,
    )
    if res.returncode == 0 and res.stdout.strip():
        try:
            return float(res.stdout.strip())
        except ValueError:
            pass
    return 0.0
