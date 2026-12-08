#!/usr/bin/env python3
"""
Headless PC CLI for rendering a Project SEKAI 3D gacha pull animation to MP4
using Unity 2022.3 LTS (OpenGLCore on GPU or CPU software OpenGL) and FFmpeg.
"""

from __future__ import annotations

import argparse
import os
import platform
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path


def find_unity(explicit: Path | None) -> Path:
    if explicit:
        if explicit.is_file():
            return explicit
        raise FileNotFoundError(f"Unity executable not found at: {explicit}")

    env = os.environ.get("UNITY_EDITOR_PATH")
    if env and Path(env).is_file():
        return Path(env)

    which = shutil.which("Unity") or shutil.which("Unity.exe")
    if which:
        return Path(which)

    candidates: list[Path] = []
    system = platform.system()
    if system == "Windows":
        for root in (
            Path(r"C:\Program Files\Unity\Hub\Editor"),
            Path(r"D:\Unity\Hub\Editor"),
            Path(r"E:\Unity\Hub\Editor"),
        ):
            if root.is_dir():
                candidates.extend(sorted(root.glob("2022.3*/Editor/Unity.exe"), reverse=True))
    elif system == "Darwin":
        hub = Path("/Applications/Unity/Hub/Editor")
        if hub.is_dir():
            candidates.extend(sorted(hub.glob("2022.3*/Unity.app/Contents/MacOS/Unity"), reverse=True))
    else:
        hub = Path.home() / "Unity" / "Hub" / "Editor"
        if hub.is_dir():
            candidates.extend(sorted(hub.glob("2022.3*/Editor/Unity"), reverse=True))

    for cand in candidates:
        if cand.is_file():
            return cand

    raise FileNotFoundError(
        "Unity 2022.3 Editor executable not found. Pass --unity <path> or set UNITY_EDITOR_PATH."
    )


def find_ffmpeg(explicit: Path | None) -> Path:
    if explicit:
        if explicit.is_file():
            return explicit
        raise FileNotFoundError(f"ffmpeg executable not found at: {explicit}")

    env = os.environ.get("FFMPEG_PATH")
    if env and Path(env).is_file():
        return Path(env)

    which = shutil.which("ffmpeg")
    if which:
        return Path(which)

    raise FileNotFoundError(
        "ffmpeg not found in PATH. Install FFmpeg and add it to PATH, or pass --ffmpeg <path>."
    )


def parse_pull(pull_str: str) -> list[int]:
    vals = [int(x.strip()) for x in pull_str.split(",") if x.strip()]
    if len(vals) not in (1, 10):
        raise ValueError(f"--pull must contain either 1 rarity (1-pull) or 10 rarities (10-pull); got {len(vals)}")
    for v in vals:
        if v not in (2, 3, 4):
            raise ValueError(f"Invalid orb rarity '{v}'; expected 2, 3, or 4")
    return vals


def infer_mode(rarities: list[int]) -> str:
    top = max(rarities)
    if top >= 4:
        return "4star"
    if top == 3:
        return "3star"
    return "2star"


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Render a Project SEKAI 3D gacha pull animation to MP4 on PC (GPU or CPU)."
    )
    parser.add_argument(
        "--project",
        type=Path,
        required=True,
        help="Path to the patched ReSekai Unity project directory.",
    )
    parser.add_argument(
        "--output",
        type=Path,
        default=Path("gacha_render.mp4"),
        help="Destination MP4 file path (default: ./gacha_render.mp4).",
    )
    parser.add_argument(
        "--pull",
        default="4,2,2,2,2,3,2,2,2,2",
        help="Comma-separated orb rarities: 10 values for a 10-pull (slot 0..9) or 1 value for a single pull.",
    )
    parser.add_argument(
        "--mode",
        choices=("auto", "2star", "3star", "4star", "flip"),
        default="auto",
        help="Stage/beam outcome animation (default: auto from highest orb rarity; use 'flip' for 3*->4* fakeout).",
    )
    parser.add_argument("--width", type=int, default=1920, help="Output video width (default: 1920).")
    parser.add_argument("--height", type=int, default=1080, help="Output video height (default: 1080).")
    parser.add_argument("--fps", type=int, default=60, help="Output framerate (15..60, default: 60).")
    parser.add_argument("--crf", type=int, default=18, help="x264 quality CRF (lower=higher quality, default: 18).")
    parser.add_argument(
        "--spring-bones",
        action="store_true",
        help="Enable UTJ SpringBone hair physics during batch render (default: off for crisp keyframed bangs).",
    )
    parser.add_argument(
        "--audio-wav",
        type=Path,
        default=None,
        help="Optional pre-mixed 44.1kHz stereo WAV audio track to mux into the output MP4.",
    )
    parser.add_argument(
        "--mute",
        action="store_true",
        help="Disable audio muxing even when --audio-wav is provided.",
    )
    parser.add_argument(
        "--backend",
        choices=("gpu", "cpu"),
        default="gpu",
        help="Rendering backend: 'gpu' (OpenGLCore hardware GPU) or 'cpu' (software OpenGL via Mesa llvmpipe).",
    )
    parser.add_argument(
        "--mesa-dir",
        type=Path,
        default=None,
        help="Windows CPU mode only: directory containing Mesa3D software opengl32.dll (prepended to PATH).",
    )
    parser.add_argument("--unity", type=Path, default=None, help="Explicit path to Unity 2022.3 executable.")
    parser.add_argument("--ffmpeg", type=Path, default=None, help="Explicit path to ffmpeg executable.")
    parser.add_argument("--timeout", type=int, default=900, help="Render timeout in seconds (default: 900).")
    parser.add_argument("--keep-log", type=Path, default=None, help="Optional path to keep Unity's render log.")
    args = parser.parse_args()

    project = args.project.resolve()
    if not (project / "Assets" / "GachaViewer.cs").is_file():
        print(
            f"ERROR: GachaViewer.cs not found in {project / 'Assets'}. Run patch_project.py first.",
            file=sys.stderr,
        )
        return 2

    if (project / "Temp" / "UnityLockfile").exists():
        print(
            "ERROR: Unity Editor appears to have this project open (Temp/UnityLockfile exists). Close Unity first.",
            file=sys.stderr,
        )
        return 2

    try:
        rarities = parse_pull(args.pull)
        unity_exe = find_unity(args.unity)
        ffmpeg_exe = find_ffmpeg(args.ffmpeg)
    except (ValueError, FileNotFoundError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 2

    mode = infer_mode(rarities) if args.mode == "auto" else args.mode
    output = args.output.resolve()
    output.parent.mkdir(parents=True, exist_ok=True)

    env = os.environ.copy()
    env["SEKAI_RENDER_OUT"] = str(output)
    env["SEKAI_RENDER_MODE"] = mode
    env["SEKAI_RENDER_PULL"] = ",".join(str(r) for r in rarities)
    env["SEKAI_RENDER_WIDTH"] = str(args.width)
    env["SEKAI_RENDER_HEIGHT"] = str(args.height)
    env["SEKAI_RENDER_FPS"] = str(args.fps)
    env["SEKAI_RENDER_CRF"] = str(args.crf)
    env["SEKAI_SPRING_BONES"] = "1" if args.spring_bones else "0"
    env["SEKAI_MUTE_AUDIO"] = "1" if args.mute else "0"
    if args.audio_wav is not None:
        wav_p = args.audio_wav.resolve()
        if not wav_p.is_file():
            print(f"ERROR: --audio-wav file not found: {wav_p}", file=sys.stderr)
            return 2
        env["SEKAI_AUDIO_WAV"] = str(wav_p)
    env["FFMPEG_PATH"] = str(ffmpeg_exe)

    cmd: list[str] = []
    system = platform.system()
    if args.backend == "cpu":
        if system == "Linux":
            env["LIBGL_ALWAYS_SOFTWARE"] = "1"
            env.setdefault("GALLIUM_DRIVER", "llvmpipe")
            if not env.get("DISPLAY"):
                xvfb = shutil.which("xvfb-run")
                if not xvfb:
                    print(
                        "ERROR: Headless Linux CPU rendering requires an X display or 'xvfb-run' installed.",
                        file=sys.stderr,
                    )
                    return 2
                cmd.extend([xvfb, "-a", "-s", "-screen 0 1280x720x24"])
        elif system == "Windows":
            if args.mesa_dir:
                mesa_dir = args.mesa_dir.resolve()
                if not (mesa_dir / "opengl32.dll").is_file():
                    print(f"ERROR: opengl32.dll not found in --mesa-dir: {mesa_dir}", file=sys.stderr)
                    return 2
                env["PATH"] = str(mesa_dir) + os.pathsep + env.get("PATH", "")
            env["GALLIUM_DRIVER"] = "llvmpipe"
            env["MESA_GL_VERSION_OVERRIDE"] = "4.5"
            print(
                "Note: Windows CPU rendering requires Mesa3D software opengl32.dll "
                "(pass --mesa-dir or place opengl32.dll next to Unity.exe); otherwise Unity falls back to system OpenGL."
            )

    with tempfile.TemporaryDirectory(prefix="sekai_gacha_log_") as tmp_dir:
        log_path = args.keep_log.resolve() if args.keep_log else (Path(tmp_dir) / "unity_render.log")
        cmd.extend(
            [
                str(unity_exe),
                "-batchmode",
                "-force-glcore",
                "-projectPath",
                str(project),
                "-executeMethod",
                "BuildGachaViewerScene.RenderVideoBatch",
                "-logFile",
                str(log_path),
            ]
        )

        print(
            f"Rendering {mode} ({len(rarities)}-pull: {env['SEKAI_RENDER_PULL']}) "
            f"@ {args.width}x{args.height} {args.fps}fps [{args.backend.upper()}] -> {output}"
        )
        t0 = time.perf_counter()
        proc = subprocess.Popen(cmd, env=env)
        try:
            rc = proc.wait(timeout=args.timeout)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()
            print(f"ERROR: Unity timed out after {args.timeout}s", file=sys.stderr)
            return 124
        elapsed = time.perf_counter() - t0

        if rc != 0 or not output.is_file() or output.stat().st_size == 0:
            print(f"ERROR: Unity exited with code {rc} after {elapsed:.1f}s", file=sys.stderr)
            if log_path.is_file():
                lines = log_path.read_text(encoding="utf-8", errors="replace").splitlines()
                relevant = [
                    l for l in lines
                    if any(k in l for k in ("[GachaViewer]", "[BuildGachaViewerScene]", "error CS", "Exception", "ERROR"))
                ]
                tail = relevant[-25:] if relevant else lines[-25:]
                print("--- Unity log excerpt ---", file=sys.stderr)
                print("\n".join(tail), file=sys.stderr)
            return rc if rc != 0 else 1

        size_mb = output.stat().st_size / (1024 * 1024)
        print(f"Done in {elapsed:.1f}s -> {output} ({size_mb:.2f} MB)")
        return 0


if __name__ == "__main__":
    raise SystemExit(main())
