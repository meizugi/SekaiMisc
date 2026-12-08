"""Run or render the Project SEKAI 3D Gacha animation using the standalone Win64 Unity player (no Unity Editor needed at runtime)."""
from __future__ import annotations

import argparse
import json
import os
import shutil
import subprocess
import sys
from pathlib import Path

import UnityPy
from UnityPy.enums import BuildTarget, TextureFormat

from gacha_audio import build_gacha_wav

UnityPy.config.FALLBACK_UNITY_VERSION = "2022.3.32f1"

UNITY_BUNDLES = [
    "shader/common", "shader/extend_live", "shader/live", "shader/particles",
    "shader/rp_common", "shader/sandbox", "shader/unlit",
    "live_pv/model/characterv2/face/common",
    "live_pv/sp/gacha/main", "live_pv/sp/gacha/effect",
    "live_pv/sp/gacha/model/character", "live_pv/sp/gacha/model/stage",
    "live_pv/sp/gacha/signal", "live_pv/sp/gacha/timeline",
]
MOBILE_TAGS = ("ASTC", "ETC", "EAC", "PVRTC")


def retarget_bundle(src: Path, dst: Path) -> Path:
    if dst.is_file() and dst.stat().st_mtime >= src.stat().st_mtime:
        return dst
    dst.parent.mkdir(parents=True, exist_ok=True)
    env = UnityPy.load(str(src))
    for obj in env.objects:
        if obj.type.name == "Texture2D":
            tex = obj.read()
            try:
                tname = TextureFormat(int(tex.m_TextureFormat)).name
            except ValueError:
                tname = ""
            if any(tag in tname for tag in MOBILE_TAGS):
                img = tex.image
                tex.set_image(img, target_format=TextureFormat.RGBA32, mipmap_count=max(1, int(getattr(tex, "m_MipCount", 1) or 1)))
                tex.save()
    bf = env.file
    if hasattr(bf, "version_engine"):
        bf.version_engine = "2022.3.32f1"
    for sub in bf.files.values():
        if hasattr(sub, "target_platform"):
            sub.unity_version = "2022.3.32f1"
            sub._m_target_platform = int(BuildTarget.StandaloneWindows64)
            sub.target_platform = BuildTarget.StandaloneWindows64
            if hasattr(sub, "mark_changed"):
                sub.mark_changed()
            else:
                sub.is_changed = True
    tmp = dst.with_name(dst.name + ".tmp")
    tmp.write_bytes(bf.save(packer="lz4"))
    tmp.replace(dst)
    return dst


def main() -> int:
    ap = argparse.ArgumentParser(description="Standalone Project SEKAI 3D Gacha viewer & MP4 renderer.")
    ap.add_argument("--player", type=Path, required=True, help="Path to built SekaiGachaPlayer.exe (or SekaiMvPlayer.exe)")
    ap.add_argument("--bundles", type=Path, required=True, help="Directory with downloaded Android AssetBundles")
    ap.add_argument("--cache-dir", type=Path, default=Path("./cache_win64"), help="Win64 retargeted bundle cache")
    ap.add_argument("--vgmstream", type=Path, default=Path("./vgmstream-cli.exe"), help="Path to vgmstream-cli.exe for audio")
    ap.add_argument("--mode", choices=["2star", "3star", "4star", "3to4"], default="4star")
    ap.add_argument("--pull", default="4,2,2,2,2,3,2,2,2,2", help="Comma-separated 1 or 10 orb rarities (2/3/4)")
    ap.add_argument("--live", action="store_true", help="Launch interactive 3D window instead of exporting MP4")
    ap.add_argument("--out", type=Path, default=Path("./gacha_out.mp4"), help="Output MP4 path (when not --live)")
    ap.add_argument("--width", type=int, default=1920)
    ap.add_argument("--height", type=int, default=1080)
    ap.add_argument("--fps", type=int, default=60)
    ap.add_argument("--crf", type=int, default=18)
    ap.add_argument("--mute", action="store_true", help="Mute BGM/SE audio")
    ap.add_argument("--dof", action="store_true", help="Enable Depth of Field")
    ap.add_argument("--ffmpeg", default=shutil.which("ffmpeg") or "ffmpeg")
    ap.add_argument("--pause-file", type=Path, default=Path("./render_pause.flag"))
    args = ap.parse_args()

    bundle_files = []
    for rel in UNITY_BUNDLES:
        src = args.bundles / rel
        if src.is_file():
            bundle_files.append(str(retarget_bundle(src, args.cache_dir / rel).resolve()))

    variant = "rainbow" if args.mode in ("4star", "3to4") else "normal"
    audio_wav = ""
    if not args.mute and args.vgmstream.is_file():
        wav_out = args.cache_dir / f"gacha_{variant}.wav"
        if not wav_out.is_file():
            build_gacha_wav(args.bundles, args.vgmstream, wav_out, variant)
        audio_wav = str(wav_out.resolve())

    pull = [max(2, min(4, int(x.strip()))) for x in args.pull.split(",") if x.strip()]
    cfg_path = args.cache_dir / "gacha_config.json"
    cfg_path.parent.mkdir(parents=True, exist_ok=True)
    cfg = {
        "appMode": "gacha",
        "mode": "live" if args.live else "render",
        "gachaMode": args.mode,
        "gachaPull": pull,
        "audioWavPath": audio_wav,
        "muteAudio": bool(args.mute),
        "enableSpringBones": False,
        "enableDof": bool(args.dof),
        "width": args.width,
        "height": args.height,
        "fps": args.fps,
        "crf": args.crf,
        "ffmpegPath": args.ffmpeg,
        "outputMp4Path": str(args.out.resolve()),
        "pauseFlagPath": str(args.pause_file.resolve()),
        "bundleFiles": bundle_files,
    }
    cfg_path.write_text(json.dumps(cfg, indent=2), encoding="utf-8")

    env = os.environ.copy()
    env["SEKAI_MV_CONFIG"] = str(cfg_path.resolve())
    cmd = [str(args.player.resolve()), "-force-glcore", "-logFile", str((args.cache_dir / "player.log").resolve())]
    if not args.live:
        cmd.extend(["-screen-width", "640", "-screen-height", "360", "-screen-fullscreen", "0"])
    proc = subprocess.run(cmd, env=env)
    return proc.returncode


if __name__ == "__main__":
    raise SystemExit(main())
