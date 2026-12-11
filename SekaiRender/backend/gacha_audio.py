"""Decode and mix Project SEKAI 3rd-anniv Gacha BGM + SE tracks via vgmstream-cli.

Exact verified timings from decompiled ScreenLayerGachaAnimation / GachaTapWaitState / GachaSpawnAnimationState:
  - t =  0.000s: BGM_GACHA_SCENE_3RD_ANV (AISAC 0.0 -> stem #1)
  - t =  3.000s: SE_GACHA_TAP_3RD_ANV (cue #17) + BGM AISAC -> 0.5 (stem #2)
  - t =  6.200s: SE_GACHA_STAFF (cue #3)
  - t = 12.533s: SE_GACHA_BRANCH_1_3RD_ANV (cue #9, 2*/3*) or SE_GACHA_BRANCH_2_3RD_ANV (cue #10, 4*/flip)
                 + BGM AISAC -> 1.0 (stem #3)
  - t = 18.95..19.40s: smooth fade-out matching Fade Out Track (18.333..19.366s)
"""

from __future__ import annotations

import os
import subprocess
import tempfile
import wave
from pathlib import Path

import numpy as np
import UnityPy

from .config import AUDIO_DIR, BUNDLES_DIR, UNITY_FALLBACK_VERSION, VGMSTREAM_CLI_EXE, ensure_dirs, find_vgmstream_cli

UnityPy.config.FALLBACK_UNITY_VERSION = UNITY_FALLBACK_VERSION

_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0

GACHA_AUDIO_BUNDLES = [
    "gacha/sound/se/se_gacha",
    "sound/menu/menu_bgm/gacha_3rd",
]

SAMPLE_RATE = 44100
DEFAULT_DURATION_SEC = 19.45


def _extract_acb_from_bundle(bundle_path: Path, out_dir: Path) -> Path:
    env = UnityPy.load(str(bundle_path))
    acb_path: Path | None = None
    for obj in env.objects:
        if obj.type.name != "TextAsset":
            continue
        data = obj.read()
        raw = data.m_Script.encode("utf-8", "surrogateescape") if isinstance(data.m_Script, str) else bytes(data.m_Script)
        dst = out_dir / data.m_Name
        dst.write_bytes(raw)
        if data.m_Name.lower().endswith(".acb"):
            acb_path = dst
    if acb_path is None:
        raise FileNotFoundError(f"No .acb TextAsset found inside {bundle_path}")
    return acb_path


def _decode_cue_stereo(acb_path: Path, subsong_idx: int, tmp_dir: Path, tag: str) -> np.ndarray:
    vgm_cli = find_vgmstream_cli()
    if not vgm_cli:
        raise FileNotFoundError(f"vgmstream-cli not found at {VGMSTREAM_CLI_EXE} or on PATH")
    wav_path = tmp_dir / f"{tag}.wav"
    res = subprocess.run(
        [str(vgm_cli), "-s", str(subsong_idx), "-l", "1", "-f", "0", "-o", str(wav_path), str(acb_path)],
        capture_output=True,
        text=True,
        creationflags=_NO_WINDOW,
    )
    if res.returncode != 0 or not wav_path.is_file():
        raise RuntimeError(f"vgmstream-cli failed on {acb_path.name} cue #{subsong_idx}: {(res.stderr or res.stdout)[-300:]}")
    with wave.open(str(wav_path), "rb") as wf:
        sr = wf.getframerate()
        ch = wf.getnchannels()
        nf = wf.getnframes()
        raw = np.frombuffer(wf.readframes(nf), dtype=np.int16).astype(np.float32) / 32768.0
    if ch == 1:
        stereo = np.stack([raw, raw], axis=1)
    else:
        stereo = raw.reshape(-1, ch)[:, :2]
    if sr != SAMPLE_RATE and len(stereo) > 1:
        # Linear resample if any future cue differs from 44.1 kHz
        new_len = int(round(len(stereo) * SAMPLE_RATE / sr))
        xp = np.linspace(0.0, 1.0, len(stereo), endpoint=False)
        xq = np.linspace(0.0, 1.0, new_len, endpoint=False)
        stereo = np.stack([np.interp(xq, xp, stereo[:, 0]), np.interp(xq, xp, stereo[:, 1])], axis=1).astype(np.float32)
    return stereo


def _add_at(buf: np.ndarray, clip: np.ndarray, start_sec: float, gain: float = 1.0) -> None:
    s0 = max(0, int(round(start_sec * SAMPLE_RATE)))
    if s0 >= len(buf):
        return
    n = min(len(clip), len(buf) - s0)
    if n > 0:
        buf[s0 : s0 + n] += clip[:n] * gain


def _cosine_xfade_weights(total: int, split_sample: int, fade_samples: int) -> tuple[np.ndarray, np.ndarray]:
    a = np.ones(total, dtype=np.float32)
    b = np.zeros(total, dtype=np.float32)
    f0 = max(0, split_sample - fade_samples // 2)
    f1 = min(total, f0 + fade_samples)
    if f1 > f0:
        t = np.linspace(0.0, np.pi * 0.5, f1 - f0, dtype=np.float32)
        a[f0:f1] = np.cos(t)
        b[f0:f1] = np.sin(t)
    a[f1:] = 0.0
    b[f1:] = 1.0
    return a, b


def _write_wav(path: Path, stereo: np.ndarray) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    pcm = np.clip(stereo, -1.0, 1.0)
    pcm_i16 = (pcm * 32767.0).astype("<i2")
    tmp = path.with_suffix(".wav.tmp")
    with wave.open(str(tmp), "wb") as wf:
        wf.setnchannels(2)
        wf.setsampwidth(2)
        wf.setframerate(SAMPLE_RATE)
        wf.writeframes(pcm_i16.tobytes())
    tmp.replace(path)


def ensure_gacha_audio_wav(
    variant: str,
    *,
    bundles_dir: Path | None = None,
    out_dir: Path | None = None,
    force: bool = False,
) -> Path:
    """Build (or reuse cached) 44.1kHz stereo WAV for gacha variant: 'normal' (2*/3*) or 'rainbow' (4*/flip)."""
    ensure_dirs()
    key = "rainbow" if variant in ("rainbow", "4star", "flip", "r04", "r03_r04", "4", "3to4") else "normal"
    target_dir = out_dir or AUDIO_DIR
    out_wav = target_dir / f"gacha_{key}.wav"
    wait_wav = target_dir / "gacha_wait_bgm.wav"
    if (
        out_wav.is_file()
        and out_wav.stat().st_size > 100_000
        and wait_wav.is_file()
        and wait_wav.stat().st_size > 100_000
        and not force
    ):
        return out_wav

    broot = bundles_dir or BUNDLES_DIR
    se_bundle = broot / "gacha" / "sound" / "se" / "se_gacha"
    bgm_bundle = broot / "sound" / "menu" / "menu_bgm" / "gacha_3rd"
    if not se_bundle.is_file():
        raise FileNotFoundError(f"Missing gacha SE bundle: {se_bundle}")
    if not bgm_bundle.is_file():
        raise FileNotFoundError(f"Missing gacha BGM bundle: {bgm_bundle}")

    total_samples = int(round(DEFAULT_DURATION_SEC * SAMPLE_RATE))
    with tempfile.TemporaryDirectory(prefix="sekai_gacha_aud_") as td:
        tmp = Path(td)
        se_acb = _extract_acb_from_bundle(se_bundle, tmp)
        bgm_acb = _extract_acb_from_bundle(bgm_bundle, tmp)

        bgm1 = _decode_cue_stereo(bgm_acb, 1, tmp, "bgm1")
        bgm2 = _decode_cue_stereo(bgm_acb, 2, tmp, "bgm2")
        bgm3 = _decode_cue_stereo(bgm_acb, 3, tmp, "bgm3")

        se_tap = _decode_cue_stereo(se_acb, 17, tmp, "se_tap")
        se_staff = _decode_cue_stereo(se_acb, 3, tmp, "se_staff")
        branch_cue = 10 if key == "rainbow" else 9
        se_branch = _decode_cue_stereo(se_acb, branch_cue, tmp, f"se_branch_{key}")

    # Build continuous 3-stage AISAC BGM bed (0.0 -> 0.5 at 3.0s -> 1.0 at 12.533s)
    def fit(arr: np.ndarray) -> np.ndarray:
        out = np.zeros((total_samples, 2), dtype=np.float32)
        n = min(len(arr), total_samples)
        out[:n] = arr[:n]
        return out

    fade_n = int(round(0.35 * SAMPLE_RATE))
    w1_a, w1_b = _cosine_xfade_weights(total_samples, int(round(3.0 * SAMPLE_RATE)), fade_n)
    w2_a, w2_b = _cosine_xfade_weights(total_samples, int(round(12.5333 * SAMPLE_RATE)), fade_n)

    bgm_bed = fit(bgm1) * w1_a[:, None] + fit(bgm2) * (w1_b * w2_a)[:, None] + fit(bgm3) * (w1_b * w2_b)[:, None]

    mix = bgm_bed * 0.52
    _add_at(mix, se_tap, 3.000, gain=0.82)
    _add_at(mix, se_staff, 6.200, gain=0.58)
    _add_at(mix, se_branch, 12.5333, gain=0.88)

    # Smooth fade-out at end of pull animation (18.90s -> 19.45s)
    fo0 = int(round(18.90 * SAMPLE_RATE))
    fo1 = total_samples
    if fo1 > fo0:
        mix[fo0:fo1] *= np.linspace(1.0, 0.0, fo1 - fo0, dtype=np.float32)[:, None]

    # Gentle peak-safe normalization (no hard clipping)
    peak = float(np.abs(mix).max())
    if peak > 0.92:
        mix *= 0.92 / peak

    _write_wav(out_wav, mix)
    # Also write full-length wait-loop BGM (38.14s, native loop 8.368s..38.140s) for seamless pre-tap waiting in Live mode
    if not wait_wav.is_file() or wait_wav.stat().st_size < 100_000 or force:
        wait_mix = bgm1 * 0.52
        w_peak = float(np.abs(wait_mix).max())
        if w_peak > 0.92:
            wait_mix = wait_mix * (0.92 / w_peak)
        _write_wav(wait_wav, wait_mix)
    return out_wav
