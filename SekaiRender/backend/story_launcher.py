"""Launch Standalone SekaiMvPlayer.exe in Story Reader Live / Render MP4 mode."""

from __future__ import annotations

import concurrent.futures
import json
import os
import re
import shutil
import subprocess
import tempfile
import threading
import time
from pathlib import Path
from typing import Any, Callable

from .bundle_retarget import WIN64_BUNDLES_DIR, ensure_win64_bundles
from .config import (
    DATA_DIR,
    OUTPUT_DIR,
    ensure_dirs,
    find_ffmpeg_exe,
    find_standalone_player,
)
from .downloader import download_bundles
from .story_audio import decode_story_audio_bundles_with_meta
from .story_catalog import StoryCatalog

ProgressCallback = Callable[[dict[str, Any]], None]
_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
STORY_CONFIG_PATH = DATA_DIR / "story_config.json"
_FFMPEG_SCRIPT_FLAG_CACHE: dict[str, str] = {}


def _resolve_filter_script_flag(ffmpeg_exe: str) -> str:
    cached = _FFMPEG_SCRIPT_FLAG_CACHE.get(ffmpeg_exe)
    if cached:
        return cached
    flag = "-/filter_complex"
    try:
        probe = subprocess.run([ffmpeg_exe, "-h", "full"], capture_output=True, text=True, creationflags=_NO_WINDOW)
        if "-filter_complex_script" in (probe.stdout or ""):
            flag = "-filter_complex_script"
    except OSError:
        flag = "-filter_complex_script"
    _FFMPEG_SCRIPT_FLAG_CACHE[ffmpeg_exe] = flag
    return flag


def _run_ffmpeg_with_filter(
    ffmpeg_exe: str,
    input_paths: list[str | Path],
    filter_complex: str,
    script_path: Path,
    output_args: list[str],
) -> subprocess.CompletedProcess[str]:
    script_path.write_text(filter_complex, encoding="utf-8")
    flag = _resolve_filter_script_flag(ffmpeg_exe)
    base_cmd = [ffmpeg_exe, "-y"]
    for p in input_paths:
        base_cmd.extend(["-i", str(p)])
    proc = subprocess.run(
        [*base_cmd, flag, str(script_path), *output_args],
        capture_output=True,
        text=True,
        creationflags=_NO_WINDOW,
    )
    if proc.returncode != 0 and "Unrecognized option" in (proc.stderr or ""):
        proc = subprocess.run(
            [*base_cmd, "-filter_complex", filter_complex, *output_args],
            capture_output=True,
            text=True,
            creationflags=_NO_WINDOW,
        )
    return proc


def _safe_filename(text: str) -> str:
    clean = re.sub(r'[<>:"/\\|?*\x00-\x1f]+', "_", (text or "").strip())
    clean = re.sub(r"\s+", " ", clean).strip(" .")
    return clean[:80] or "story"


def _stop_story_procs(proc_holder: list[subprocess.Popen] | None) -> None:
    if proc_holder is None:
        return
    for p in list(proc_holder):
        try:
            if p is not None and p.poll() is None:
                p.terminate()
                try:
                    p.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    p.kill()
                    p.wait(timeout=2)
        except Exception:
            pass
    proc_holder.clear()


def _build_event_filter_part(ev: dict[str, Any], input_idx: int, duration: float) -> tuple[str, str]:
    kind = str(ev.get("kind") or "")
    start_ms = max(0, int(round(float(ev.get("startSec") or 0.0) * 1000.0)))
    end_sec = float(ev.get("endSec") or 0.0)
    vol = max(0.0, min(2.0, float(ev.get("volume") or 1.0)))
    lbl = f"a{input_idx}"
    if kind == "bgm":
        span = max(0.1, (end_sec if end_sec > float(ev.get("startSec") or 0.0) else duration) - float(ev.get("startSec") or 0.0))
        fade_out_start = max(0.0, span - 0.5)
        ls = float(ev.get("loopStartSec") or 0.0)
        le = float(ev.get("loopEndSec") or 0.0)
        if le > ls + 0.2:
            # Native CriWare intro + seamless loop body (intro [0..le] then repeat [ls..le])
            loop_len = le - ls
            reps = max(1, int((span - le) / max(0.1, loop_len)) + 2) if span > le else 0
            if reps > 0:
                part = (
                    f"[{input_idx}:a]asplit=2[bi{input_idx}][bl{input_idx}];"
                    f"[bi{input_idx}]atrim=0:{le:.4f},asetpts=PTS-STARTPTS[bi_t{input_idx}];"
                    f"[bl{input_idx}]atrim={ls:.4f}:{le:.4f},asetpts=PTS-STARTPTS,aloop=loop={reps}:size=2000000000[bl_t{input_idx}];"
                    f"[bi_t{input_idx}][bl_t{input_idx}]concat=n=2:v=0:a=1,"
                    f"atrim=0:{span:.3f},asetpts=PTS-STARTPTS,afade=t=in:st=0:d=0.35,afade=t=out:st={fade_out_start:.3f}:d=0.5,"
                    f"volume={vol:.3f},adelay={start_ms}|{start_ms}[{lbl}]"
                )
            else:
                part = (
                    f"[{input_idx}:a]atrim=0:{span:.3f},asetpts=PTS-STARTPTS,afade=t=in:st=0:d=0.35,afade=t=out:st={fade_out_start:.3f}:d=0.5,"
                    f"volume={vol:.3f},adelay={start_ms}|{start_ms}[{lbl}]"
                )
        else:
            part = (
                f"[{input_idx}:a]aloop=loop=-1:size=2000000000,atrim=0:{span:.3f},asetpts=PTS-STARTPTS,afade=t=in:st=0:d=0.35,afade=t=out:st={fade_out_start:.3f}:d=0.5,"
                f"volume={vol:.3f},adelay={start_ms}|{start_ms}[{lbl}]"
            )
    else:
        part = f"[{input_idx}:a]volume={vol:.3f},adelay={start_ms}|{start_ms}[{lbl}]"
    return part, f"[{lbl}]"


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

    batch_size = 24
    chunks = [events[i : i + batch_size] for i in range(0, len(events), batch_size)]

    with tempfile.TemporaryDirectory(prefix="sekai_story_mix_") as tmp_str:
        tmp_dir = Path(tmp_str)

        if len(chunks) == 1:
            chunk = chunks[0]
            in_paths: list[str | Path] = [video_mp4]
            filter_parts: list[str] = []
            mix_labels: list[str] = []
            for idx, ev in enumerate(chunk, start=1):
                in_paths.append(ev["path"])
                part, lbl = _build_event_filter_part(ev, idx, duration)
                filter_parts.append(part)
                mix_labels.append(lbl)
            filter_complex = (
                ";".join(filter_parts)
                + f";{''.join(mix_labels)}amix=inputs={len(mix_labels)}:duration=longest:normalize=0,alimiter=limit=0.95,apad[aout]"
            )
            proc = _run_ffmpeg_with_filter(
                ffmpeg_exe,
                in_paths,
                filter_complex,
                tmp_dir / "filter_final.txt",
                [
                    "-map", "0:v:0",
                    "-map", "[aout]",
                    "-c:v", "copy",
                    "-c:a", "aac",
                    "-b:a", "192k",
                    "-movflags", "+faststart",
                    "-shortest",
                    str(final_mp4),
                ],
            )
            return proc.returncode == 0 and final_mp4.is_file() and final_mp4.stat().st_size > 0

        # Multi-chunk staged mixing: keep every FFmpeg CLI invocation <= 24 inputs and filter graph in a script file
        stems: list[Path] = []
        for ci, chunk in enumerate(chunks):
            in_paths = []
            filter_parts = []
            mix_labels = []
            for idx, ev in enumerate(chunk):
                in_paths.append(ev["path"])
                part, lbl = _build_event_filter_part(ev, idx, duration)
                filter_parts.append(part)
                mix_labels.append(lbl)
            filter_complex = (
                ";".join(filter_parts)
                + f";{''.join(mix_labels)}amix=inputs={len(mix_labels)}:duration=longest:normalize=0[aout]"
            )
            stem_path = tmp_dir / f"stem_{ci}.wav"
            proc = _run_ffmpeg_with_filter(
                ffmpeg_exe,
                in_paths,
                filter_complex,
                tmp_dir / f"filter_script_{ci}.txt",
                [
                    "-map", "[aout]",
                    "-vn",
                    "-ar", "44100",
                    "-ac", "2",
                    "-c:a", "pcm_f32le",
                    str(stem_path),
                ],
            )
            if proc.returncode != 0 or not stem_path.is_file() or stem_path.stat().st_size == 0:
                return False
            stems.append(stem_path)

        reduce_round = 0
        while len(stems) > batch_size:
            next_stems: list[Path] = []
            for bi in range(0, len(stems), batch_size):
                group = stems[bi : bi + batch_size]
                if len(group) == 1:
                    next_stems.append(group[0])
                    continue
                in_lbls = "".join(f"[{k}:a]" for k in range(len(group)))
                out_stem = tmp_dir / f"stem_r{reduce_round}_{bi}.wav"
                proc = _run_ffmpeg_with_filter(
                    ffmpeg_exe,
                    list(group),
                    f"{in_lbls}amix=inputs={len(group)}:duration=longest:normalize=0[aout]",
                    tmp_dir / f"filter_reduce_{reduce_round}_{bi}.txt",
                    [
                        "-map", "[aout]",
                        "-vn",
                        "-ar", "44100",
                        "-ac", "2",
                        "-c:a", "pcm_f32le",
                        str(out_stem),
                    ],
                )
                if proc.returncode != 0 or not out_stem.is_file() or out_stem.stat().st_size == 0:
                    return False
                next_stems.append(out_stem)
            stems = next_stems
            reduce_round += 1

        in_lbls = "".join(f"[{k}:a]" for k in range(1, len(stems) + 1))
        proc = _run_ffmpeg_with_filter(
            ffmpeg_exe,
            [video_mp4, *stems],
            f"{in_lbls}amix=inputs={len(stems)}:duration=longest:normalize=0,alimiter=limit=0.95,apad[aout]",
            tmp_dir / "filter_final.txt",
            [
                "-map", "0:v:0",
                "-map", "[aout]",
                "-c:v", "copy",
                "-c:a", "aac",
                "-b:a", "192k",
                "-movflags", "+faststart",
                "-shortest",
                str(final_mp4),
            ],
        )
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
    bgm_loops: dict[str, dict[str, float]] = {}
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
            prep_pool.submit(decode_story_audio_bundles_with_meta, plan["audioBundles"], scenario_id)
            if want_audio
            else None
        )
        retarget_fut.result()
        if audio_fut is not None:
            audio_map, bgm_loops = audio_fut.result()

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
        "bgmLoops": [
            {"key": k, "loopStartSec": v.get("loopStartSec", 0.0), "loopEndSec": v.get("loopEndSec", 0.0)}
            for k, v in sorted(bgm_loops.items())
        ],
        "playerName": str(payload.get("playerName") or "プレイヤー"),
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

    if not player_exe:
        return {"ok": False, "error": "Standalone SekaiMvPlayer.exe was not found."}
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

    if mode == "live":
        _stop_story_procs(proc_holder)
        if on_progress:
            on_progress({"stage": "launch", "percent": 100, "message": f"Launching Story Reader ({scenario_id})..."})
        proc = subprocess.Popen(cmd, env=env, creationflags=0)
        if proc_holder is not None:
            proc_holder.append(proc)
        return {"ok": True, "mode": "live", "scenarioId": scenario_id, "pid": proc.pid}

    # Headless Render MP4 mode
    _stop_story_procs(proc_holder)
    try:
        if raw_video_mp4.is_file():
            raw_video_mp4.unlink(missing_ok=True)
        if audio_events_json.is_file():
            audio_events_json.unlink(missing_ok=True)
        if log_path.is_file():
            log_path.unlink(missing_ok=True)

        if on_progress:
            on_progress({"stage": "render", "percent": 78, "message": f"Rendering {scenario_id} ({width}x{height} @ {fps}fps)..."})

        proc = subprocess.Popen(cmd, env=env, creationflags=_NO_WINDOW)
        if proc_holder is not None:
            proc_holder.append(proc)

        last_pos = 0
        last_frame_emitted = -1
        last_pct = 78
        while proc.poll() is None:
            if cancel_event and cancel_event.is_set():
                proc.terminate()
                try:
                    proc.wait(timeout=4)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait(timeout=2)
                return {"ok": False, "cancelled": True}
            time.sleep(0.15)
            if log_path.is_file():
                try:
                    with open(log_path, "r", encoding="utf-8", errors="replace") as f:
                        f.seek(last_pos)
                        chunk = f.read()
                        last_pos = f.tell()
                    latest_prog = None
                    for line in chunk.splitlines():
                        m = re.search(r"\[StoryViewer\]\s+PROGRESS\s+frame=(\d+)\s+time=(\d+(?:\.\d+)?)s\s+snippet=(\d+)/(\d+)", line)
                        if m:
                            latest_prog = m
                    if latest_prog is not None:
                        cur_f = int(latest_prog.group(1))
                        cur_t = latest_prog.group(2)
                        cur_s = int(latest_prog.group(3))
                        tot_s = max(1, int(latest_prog.group(4)))
                        if cur_f > last_frame_emitted:
                            last_frame_emitted = cur_f
                            pct = min(93, max(last_pct, 78 + int((cur_s / tot_s) * 15)))
                            last_pct = pct
                            if on_progress:
                                on_progress({
                                    "stage": "render",
                                    "percent": pct,
                                    "message": f"Rendering frame {cur_f} ({cur_t}s · snippet {cur_s}/{tot_s})",
                                })
                except OSError:
                    pass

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
                return {
                    "ok": False,
                    "error": "Story audio muxing failed (FFmpeg error). Check FFmpeg and story_render.log.",
                }
        else:
            shutil.copy2(raw_video_mp4, final_mp4)
    finally:
        raw_video_mp4.unlink(missing_ok=True)
        audio_events_json.unlink(missing_ok=True)

    if on_progress:
        on_progress({"stage": "done", "percent": 100, "message": f"Exported {final_mp4.name}"})
    return {
        "ok": True,
        "mode": "render",
        "scenarioId": scenario_id,
        "outputPath": str(final_mp4.resolve()),
        "sizeBytes": final_mp4.stat().st_size if final_mp4.is_file() else 0,
    }
