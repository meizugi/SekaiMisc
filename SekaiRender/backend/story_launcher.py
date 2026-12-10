"""Launch Standalone SekaiMvPlayer.exe (or Unity Editor) in Story Reader Live / Render MP4 mode."""

from __future__ import annotations

import concurrent.futures
import json
import os
import re
import shutil
import subprocess
import threading
import time
from pathlib import Path
from typing import Any, Callable

from .bundle_retarget import WIN64_BUNDLES_DIR, ensure_win64_bundles
from .config import (
    DATA_DIR,
    DEFAULT_UNITY_EXE,
    OUTPUT_DIR,
    ensure_dirs,
    find_ffmpeg_exe,
    find_standalone_player,
    UNITY_PROJECT_DIR,
)
from .downloader import download_bundles
from .story_audio import decode_story_audio_bundles
from .story_catalog import StoryCatalog

ProgressCallback = Callable[[dict[str, Any]], None]
_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
STORY_CONFIG_PATH = DATA_DIR / "story_config.json"


def _safe_filename(text: str) -> str:
    clean = re.sub(r'[<>:"/\\|?*\x00-\x1f]+', "_", (text or "").strip())
    clean = re.sub(r"\s+", " ", clean).strip(" .")
    return clean[:80] or "story"


def mix_story_audio_into_mp4(
    video_mp4: Path,
    audio_events_json: Path,
    final_mp4: Path,
    ffmpeg_exe: str,
    mute_bgm: bool = False,
    mute_voices: bool = False,
) -> bool:
    """Mix recorded BGM, SE, and Voice WAV timeline events into the rendered story MP4 using FFmpeg."""
    if not video_mp4.is_file() or not audio_events_json.is_file():
        return False

    manifest = json.loads(audio_events_json.read_text(encoding="utf-8"))
    duration = float(manifest.get("durationSec") or 0.0)
    raw_events = manifest.get("events") or []

    events: list[dict[str, Any]] = []
    for ev in raw_events:
        p = str(ev.get("path") or "")
        kind = str(ev.get("kind") or "")
        if not p or not Path(p).is_file():
            continue
        if kind == "bgm" and mute_bgm:
            continue
        if kind == "voice" and mute_voices:
            continue
        events.append(ev)

    if not events:
        if video_mp4.resolve() != final_mp4.resolve():
            shutil.copy2(video_mp4, final_mp4)
        return True

    # Build FFmpeg filter_complex with exact millisecond adelay per audio cue (looping BGM across its span)
    cmd = [ffmpeg_exe, "-y", "-i", str(video_mp4)]
    filter_parts: list[str] = []
    mix_labels: list[str] = []

    for idx, ev in enumerate(events, start=1):
        kind = str(ev.get("kind") or "")
        start_ms = max(0, int(round(float(ev.get("startSec") or 0.0) * 1000.0)))
        end_sec = float(ev.get("endSec") or 0.0)
        vol = max(0.0, min(2.0, float(ev.get("volume") or 1.0)))
        if kind == "bgm":
            cmd.extend(["-stream_loop", "-1", "-i", str(ev["path"])])
            span = max(0.1, (end_sec if end_sec > float(ev.get("startSec") or 0.0) else duration) - float(ev.get("startSec") or 0.0))
            fade_out_start = max(0.0, span - 0.5)
            lbl = f"a{idx}"
            filter_parts.append(
                f"[{idx}:a]atrim=0:{span:.3f},asetpts=PTS-STARTPTS,afade=t=in:st=0:d=0.35,afade=t=out:st={fade_out_start:.3f}:d=0.5,"
                f"volume={vol:.3f},adelay={start_ms}|{start_ms}[{lbl}]"
            )
            mix_labels.append(f"[{lbl}]")
        else:
            cmd.extend(["-i", str(ev["path"])])
            lbl = f"a{idx}"
            filter_parts.append(
                f"[{idx}:a]volume={vol:.3f},adelay={start_ms}|{start_ms}[{lbl}]"
            )
            mix_labels.append(f"[{lbl}]")

    filter_complex = ";".join(filter_parts) + f";{''.join(mix_labels)}amix=inputs={len(mix_labels)}:duration=longest:normalize=0,alimiter=limit=0.95[aout]"
    cmd.extend([
        "-filter_complex", filter_complex,
        "-map", "0:v:0",
        "-map", "[aout]",
        "-c:v", "copy",
        "-c:a", "aac",
        "-b:a", "192k",
        "-movflags", "+faststart",
        "-shortest",
        str(final_mp4),
    ])

    proc = subprocess.run(cmd, capture_output=True, text=True, creationflags=_NO_WINDOW)
    return proc.returncode == 0 and final_mp4.is_file() and final_mp4.stat().st_size > 0


def run_story_session(
    payload: dict[str, Any],
    catalog: StoryCatalog,
    on_progress: ProgressCallback | None = None,
    cancel_event: threading.Event | None = None,
    proc_holder: list[subprocess.Popen] | None = None,
) -> dict[str, Any]:
    """Download, retarget, decode audio, write story_config.json, and launch Story Reader (live or render MP4)."""
    ensure_dirs()
    uid = str(payload.get("uid") or "")
    mode = str(payload.get("mode") or "live").lower()
    if mode not in ("live", "render"):
        mode = "live"

    if on_progress:
        on_progress({"stage": "story", "percent": 5, "message": "Inspecting story episode dependencies..."})
    plan = catalog.resolve_episode_plan(uid)
    ep = plan["episode"]
    scenario_id = plan["scenarioId"]

    # 1. Download missing Story + Live2D + Audio bundles
    missing = plan["missingBundles"]
    if missing:
        if on_progress:
            mb = plan["missingBytes"] / (1024 * 1024)
            on_progress({"stage": "download", "percent": 10, "message": f"Downloading {len(missing)} story bundles ({mb:.1f} MB)..."})
        dl_res = download_bundles(
            missing,
            on_progress=lambda p: on_progress({
                "stage": "download",
                "percent": 10 + int(p.get("percent", 0) * 0.35),
                "message": p.get("message", "Downloading story bundles..."),
            }) if on_progress else None,
            cancel_event=cancel_event,
        )
        if not dl_res.get("ok"):
            return dl_res

    if cancel_event and cancel_event.is_set():
        return {"ok": False, "cancelled": True}

    # 2 & 3. Retarget non-audio bundles to Win64 AND decode voice/BGM/SE audio concurrently
    if on_progress:
        on_progress({"stage": "retarget", "percent": 50, "message": "Preparing Live2D textures and decoding episode audio..."})

    want_audio = not payload.get("muteAudio")
    audio_map: dict[str, str] = {}
    with concurrent.futures.ThreadPoolExecutor(max_workers=2) as prep_pool:
        retarget_fut = prep_pool.submit(
            ensure_win64_bundles,
            plan["nonAudioBundles"],
            lambda p: on_progress({
                "stage": "retarget",
                "percent": 50 + int(p.get("percent", 0) * 0.28),
                "message": p.get("message", "Converting Live2D textures..."),
            }) if on_progress else None,
        )
        audio_fut = (
            prep_pool.submit(decode_story_audio_bundles, plan["audioBundles"], scenario_id)
            if want_audio
            else None
        )
        retarget_fut.result()
        if audio_fut is not None:
            audio_map = audio_fut.result()

    if cancel_event and cancel_event.is_set():
        return {"ok": False, "cancelled": True}

    # 4. Build StoryConfig JSON
    win64_files = [
        str((WIN64_BUNDLES_DIR / rel).resolve())
        for rel in plan["nonAudioBundles"]
        if (WIN64_BUNDLES_DIR / rel).is_file()
    ]
    scen_win64 = str((WIN64_BUNDLES_DIR / ep["scenarioBundle"]).resolve())

    width = int(payload.get("width") or 1280)
    height = int(payload.get("height") or 720)
    fps = int(payload.get("fps") or 60)
    crf = int(payload.get("crf") or 18)
    ffmpeg_exe = find_ffmpeg_exe() or "ffmpeg"

    safe_title = _safe_filename(f"{scenario_id}_{ep.get('title', '')}")
    final_mp4 = OUTPUT_DIR / f"story_{safe_title}_{width}x{height}_{fps}fps.mp4"
    raw_video_mp4 = DATA_DIR / f"_story_video_{scenario_id}.mp4"
    audio_events_json = DATA_DIR / f"_story_audio_events_{scenario_id}.json"

    custom_tl = payload.get("translationMap") or []

    cfg = {
        "appMode": "story",
        "mode": mode,
        "scenarioId": scenario_id,
        "title": f"{ep.get('groupTitle', '')} — {ep.get('title', '')}".strip(" —"),
        "scenarioBundlePath": scen_win64,
        "fallbackBackground": str(ep.get("fallbackBackground") or ""),
        "bundleFiles": win64_files,
        "audioMap": [{"key": k, "path": v} for k, v in sorted(audio_map.items())],
        "translationMap": custom_tl,
        "width": width,
        "height": height,
        "fps": fps,
        "crf": crf,
        "muteAudio": bool(payload.get("muteAudio", False)),
        "muteVoices": bool(payload.get("muteVoices", False)),
        "muteBgm": bool(payload.get("muteBgm", False)),
        "autoAdvance": bool(payload.get("autoAdvance", True)),
        "hideUi": bool(payload.get("hideUi", False)),
        "textSpeed": float(payload.get("textSpeed") or 16.67),
        "autoHoldPadSec": float(payload.get("autoHoldPadSec") or 0.55),
        "maxDurationSec": float(payload.get("maxDurationSec") or 0.0),
        "ffmpegPath": ffmpeg_exe,
        "outputMp4Path": str(raw_video_mp4.resolve()) if mode == "render" else "",
        "audioEventsJsonPath": str(audio_events_json.resolve()) if mode == "render" else "",
    }
    STORY_CONFIG_PATH.write_text(json.dumps(cfg, indent=2, ensure_ascii=False), encoding="utf-8")

    player_exe = find_standalone_player()
    env = os.environ.copy()
    env["SEKAI_MV_CONFIG"] = str(STORY_CONFIG_PATH.resolve())
    video_enc = str(payload.get("videoEncoder") or "").strip()
    if video_enc:
        env["SEKAI_VIDEO_ENCODER"] = video_enc
    log_path = DATA_DIR / ("story_render.log" if mode == "render" else "story_live.log")

    if player_exe:
        if mode == "render":
            cmd = [
                str(player_exe),
                "-batchmode",
                "-force-glcore",
                "-screen-fullscreen", "0",
                "-screen-width", str(width),
                "-screen-height", str(height),
                "-logFile", str(log_path),
            ]
        else:
            cmd = [
                str(player_exe),
                "-force-glcore",
                "-screen-fullscreen", "0",
                "-screen-width", "1280",
                "-screen-height", "720",
                "-logFile", str(log_path),
            ]
    else:
        unity_exe = DEFAULT_UNITY_EXE if DEFAULT_UNITY_EXE.is_file() else None
        if not unity_exe:
            return {"ok": False, "error": "Neither SekaiMvPlayer.exe nor Unity Editor was found."}
        cmd = [
            str(unity_exe),
            "-force-glcore",
            "-projectPath", str(UNITY_PROJECT_DIR),
            "-executeMethod", "BuildMvScene.LaunchLive",
            "-logFile", str(log_path),
        ]

    if mode == "live":
        if on_progress:
            on_progress({"stage": "launch", "percent": 100, "message": f"Launching Story Reader ({scenario_id})..."})
        proc = subprocess.Popen(cmd, env=env, creationflags=0)
        if proc_holder is not None:
            proc_holder.clear()
            proc_holder.append(proc)
        return {"ok": True, "mode": "live", "scenarioId": scenario_id, "pid": proc.pid}

    # Headless Render MP4 mode
    if raw_video_mp4.is_file():
        raw_video_mp4.unlink(missing_ok=True)
    if audio_events_json.is_file():
        audio_events_json.unlink(missing_ok=True)

    if on_progress:
        on_progress({"stage": "render", "percent": 78, "message": f"Rendering {scenario_id} ({width}x{height} @ {fps}fps)..."})

    proc = subprocess.Popen(cmd, env=env, creationflags=_NO_WINDOW)
    if proc_holder is not None:
        proc_holder.clear()
        proc_holder.append(proc)

    while proc.poll() is None:
        if cancel_event and cancel_event.is_set():
            proc.terminate()
            try:
                proc.wait(timeout=4)
            except subprocess.TimeoutExpired:
                proc.kill()
            return {"ok": False, "cancelled": True}
        time.sleep(0.35)

    if proc.returncode != 0 or not raw_video_mp4.is_file():
        return {
            "ok": False,
            "error": f"Story render exited with code {proc.returncode}. Check {log_path}.",
        }

    # Mix recorded BGM + SE + Voice WAV events into final MP4
    if on_progress:
        on_progress({"stage": "mux", "percent": 94, "message": "Mixing synced BGM, SE, and voices into MP4..."})

    if not payload.get("muteAudio") and audio_events_json.is_file():
        ok_mix = mix_story_audio_into_mp4(
            raw_video_mp4,
            audio_events_json,
            final_mp4,
            ffmpeg_exe=ffmpeg_exe,
            mute_bgm=bool(payload.get("muteBgm", False)),
            mute_voices=bool(payload.get("muteVoices", False)),
        )
        if not ok_mix:
            shutil.copy2(raw_video_mp4, final_mp4)
    else:
        shutil.copy2(raw_video_mp4, final_mp4)

    raw_video_mp4.unlink(missing_ok=True)

    if on_progress:
        on_progress({"stage": "done", "percent": 100, "message": f"Exported {final_mp4.name}"})
    return {
        "ok": True,
        "mode": "render",
        "scenarioId": scenario_id,
        "outputPath": str(final_mp4.resolve()),
        "sizeBytes": final_mp4.stat().st_size if final_mp4.is_file() else 0,
    }
