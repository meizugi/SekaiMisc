"""Decode and mix Project SEKAI 3rd-anniv Gacha BGM + SE audio tracks via vgmstream-cli.

Usage:
  python gacha_audio.py --bundles ./bundles --vgmstream ./vgmstream-cli.exe --out-dir ./audio --variant both
"""
from __future__ import annotations

import argparse
import os
import subprocess
import tempfile
import wave
from pathlib import Path

import numpy as np
import UnityPy

UnityPy.config.FALLBACK_UNITY_VERSION = "2022.3.32f1"
SAMPLE_RATE = 44100
DEFAULT_DURATION_SEC = 19.45


def _extract_acb(bundle_path: Path, out_dir: Path) -> Path:
    env = UnityPy.load(str(bundle_path))
    acb = None
    for obj in env.objects:
        if obj.type.name != "TextAsset":
            continue
        data = obj.read()
        raw = data.m_Script.encode("utf-8", "surrogateescape") if isinstance(data.m_Script, str) else bytes(data.m_Script)
        dst = out_dir / data.m_Name
        dst.write_bytes(raw)
        if data.m_Name.lower().endswith(".acb"):
            acb = dst
    if acb is None:
        raise FileNotFoundError(f"No .acb TextAsset inside {bundle_path}")
    return acb


def _decode_cue(vgmstream: Path, acb: Path, subsong: int, tmp: Path, tag: str) -> np.ndarray:
    wav_path = tmp / f"{tag}.wav"
    res = subprocess.run([str(vgmstream), "-s", str(subsong), "-l", "1", "-f", "0", "-o", str(wav_path), str(acb)], capture_output=True, text=True)
    if res.returncode != 0 or not wav_path.is_file():
        raise RuntimeError(f"vgmstream failed on {acb.name} #{subsong}: {(res.stderr or res.stdout)[-300:]}")
    with wave.open(str(wav_path), "rb") as wf:
        sr, ch, nf = wf.getframerate(), wf.getnchannels(), wf.getnframes()
        raw = np.frombuffer(wf.readframes(nf), dtype=np.int16).astype(np.float32) / 32768.0
    stereo = np.stack([raw, raw], axis=1) if ch == 1 else raw.reshape(-1, ch)[:, :2]
    if sr != SAMPLE_RATE and len(stereo) > 1:
        new_len = int(round(len(stereo) * SAMPLE_RATE / sr))
        xp = np.linspace(0.0, 1.0, len(stereo), endpoint=False)
        xq = np.linspace(0.0, 1.0, new_len, endpoint=False)
        stereo = np.stack([np.interp(xq, xp, stereo[:, 0]), np.interp(xq, xp, stereo[:, 1])], axis=1).astype(np.float32)
    return stereo


def _add_at(buf: np.ndarray, clip: np.ndarray, start_sec: float, gain: float) -> None:
    s0 = max(0, int(round(start_sec * SAMPLE_RATE)))
    n = min(len(clip), max(0, len(buf) - s0))
    if n > 0:
        buf[s0 : s0 + n] += clip[:n] * gain


def _xfade(total: int, split: int, fade: int) -> tuple[np.ndarray, np.ndarray]:
    a = np.ones(total, dtype=np.float32)
    b = np.zeros(total, dtype=np.float32)
    f0 = max(0, split - fade // 2)
    f1 = min(total, f0 + fade)
    if f1 > f0:
        t = np.linspace(0.0, np.pi * 0.5, f1 - f0, dtype=np.float32)
        a[f0:f1], b[f0:f1] = np.cos(t), np.sin(t)
    a[f1:], b[f1:] = 0.0, 1.0
    return a, b


def build_gacha_wav(bundles_dir: Path, vgmstream: Path, out_wav: Path, variant: str = "rainbow") -> Path:
    key = "rainbow" if variant == "rainbow" else "normal"
    se_b = bundles_dir / "gacha" / "sound" / "se" / "se_gacha"
    bgm_b = bundles_dir / "sound" / "menu" / "menu_bgm" / "gacha_3rd"
    for p in (se_b, bgm_b):
        if not p.is_file():
            raise FileNotFoundError(f"Missing gacha audio bundle: {p}")
    total_samples = int(round(DEFAULT_DURATION_SEC * SAMPLE_RATE))
    with tempfile.TemporaryDirectory(prefix="sekai_gacha_aud_") as td:
        tmp = Path(td)
        bgm_acb = _extract_acb(bgm_b, tmp)
        se_acb = _extract_acb(se_b, tmp)
        bgm1 = _decode_cue(vgmstream, bgm_acb, 1, tmp, "bgm1")
        bgm2 = _decode_cue(vgmstream, bgm_acb, 2, tmp, "bgm2")
        bgm3 = _decode_cue(vgmstream, bgm_acb, 3, tmp, "bgm3")
        se_tap = _decode_cue(vgmstream, se_acb, 17, tmp, "se_tap")
        se_staff = _decode_cue(vgmstream, se_acb, 3, tmp, "se_staff")
        se_branch = _decode_cue(vgmstream, se_acb, 10 if key == "rainbow" else 9, tmp, "se_branch")

    def fit(arr: np.ndarray) -> np.ndarray:
        out = np.zeros((total_samples, 2), dtype=np.float32)
        n = min(len(arr), total_samples)
        out[:n] = arr[:n]
        return out

    fade_n = int(round(0.35 * SAMPLE_RATE))
    w1a, w1b = _xfade(total_samples, int(round(3.0 * SAMPLE_RATE)), fade_n)
    w2a, w2b = _xfade(total_samples, int(round(12.5333 * SAMPLE_RATE)), fade_n)
    mix = (fit(bgm1) * w1a[:, None] + fit(bgm2) * (w1b * w2a)[:, None] + fit(bgm3) * (w1b * w2b)[:, None]) * 0.52
    _add_at(mix, se_tap, 3.000, 0.82)
    _add_at(mix, se_staff, 6.200, 0.58)
    _add_at(mix, se_branch, 12.5333, 0.88)

    fo0 = int(round(18.90 * SAMPLE_RATE))
    if total_samples > fo0:
        mix[fo0:] *= np.linspace(1.0, 0.0, total_samples - fo0, dtype=np.float32)[:, None]
    peak = float(np.abs(mix).max())
    if peak > 0.92:
        mix *= 0.92 / peak

    pcm = np.clip(mix, -1.0, 1.0)
    pcm16 = (pcm * 32767.0).astype(np.int16)
    out_wav.parent.mkdir(parents=True, exist_ok=True)
    with wave.open(str(out_wav), "wb") as wf:
        wf.setnchannels(2)
        wf.setsampwidth(2)
        wf.setframerate(SAMPLE_RATE)
        wf.writeframes(pcm16.tobytes())
    return out_wav


def main() -> int:
    ap = argparse.ArgumentParser(description="Build synced gacha_normal.wav / gacha_rainbow.wav from Project SEKAI bundles.")
    ap.add_argument("--bundles", type=Path, required=True, help="Directory containing downloaded bundles")
    ap.add_argument("--vgmstream", type=Path, required=True, help="Path to vgmstream-cli.exe")
    ap.add_argument("--out-dir", type=Path, default=Path("./audio"))
    ap.add_argument("--variant", choices=["normal", "rainbow", "both"], default="both")
    args = ap.parse_args()
    variants = ["normal", "rainbow"] if args.variant == "both" else [args.variant]
    for v in variants:
        out = build_gacha_wav(args.bundles, args.vgmstream, args.out_dir / f"gacha_{v}.wav", v)
        print(f"Generated {out} ({out.stat().st_size / 1024:.1f} KB)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
