"""Launch Unity 3DMV & Gacha live viewer and deterministic MP4 renderer."""

from __future__ import annotations

import json
import os
import re
import subprocess
import threading
import time
from pathlib import Path
from typing import Any, Callable

from .audio_decoder import decode_vocal_bundle_to_wav
from .config import (
    CONFIG_PATH,
    DATA_DIR,
    DEFAULT_UNITY_EXE,
    OUTPUT_DIR,
    UNITY_PROJECT_DIR,
    ensure_dirs,
    find_ffmpeg_exe,
    find_standalone_player,
)

ProgressCallback = Callable[[dict], None]


def write_mv_config(
    mv_id: str,
    title: str,
    slots: list[dict[str, Any]],
    filler_sec: float,
    vocal_assetbundle_name: str | None,
    mute_audio: bool,
    mode: str,
    export_opts: dict[str, Any] | None = None,
    bundle_files: list[str] | None = None,
) -> dict[str, Any]:
    """Decode song audio (if requested) and write data/mv_config.json for Unity."""
    ensure_dirs()
    audio_wav = ""
    audio_dur = 0.0
    if vocal_assetbundle_name:
        wav_path, audio_dur = decode_vocal_bundle_to_wav(vocal_assetbundle_name)
        audio_wav = str(wav_path.resolve())

    exp = export_opts or {}
    out_mp4 = exp.get("outputPath") or str(
        (OUTPUT_DIR / f"mv_{mv_id}_{int(time.time())}.mp4").resolve()
    )

    cfg = {
        "appMode": "3dmv",
        "mvId": mv_id,
        "title": title,
        "mode": mode,  # "live" or "render"
        "fillerSec": float(filler_sec),
        "audioWavPath": audio_wav,
        "audioDurationSec": float(audio_dur),
        "muteAudio": bool(mute_audio),
        "width": int(exp.get("width", 1280)),
        "height": int(exp.get("height", 720)),
        "fps": int(exp.get("fps", 60)),
        "crf": int(exp.get("crf", 18)),
        "maxDurationSec": float(exp.get("maxDurationSec", 0.0)),
        "startSec": float(exp.get("startSec", 0.0)),
        "trimSilentIntro": bool(exp.get("trimSilentIntro", True)),
        "enableSpringBones": bool(exp.get("enableSpringBones", True)),
        "enableDof": bool(exp.get("enableDof", True)),
        "enableCutIn": bool(exp.get("enableCutIn", False)),
        "cutInChildIds": [str(x) for x in (exp.get("cutInChildIds") or [])],
        "officialSlotCharIds": [int(x) for x in (exp.get("officialSlotCharIds") or [])],
        "bundleFiles": [str(Path(p).resolve()) for p in (bundle_files or []) if Path(p).is_file()],
        "ffmpegPath": find_ffmpeg_exe(),
        "outputMp4Path": out_mp4,
        "slots": [
            {
                "slot": int(s["slot"]),
                "characterId": int(s["characterId"]),
                "heightCm": float(s.get("heightCm", 158.0)),
                "isMale": bool(s.get("isMale", False)),
                "skinColor": str(s.get("skinColor") or "#fff5e8"),
                "skinShadow1": str(s.get("skinShadow1") or "#f4b6cd"),
                "skinShadow2": str(s.get("skinShadow2") or "#e982a5"),
                "bodyName": str(s.get("bodyName") or ""),
                "bodyType": str(s.get("bodyType") or "ladies_m"),
                "bodyColorBundle": str(s.get("bodyColorBundle") or ""),
                "faceName": str(s.get("faceName") or ""),
                "headName": str(s.get("headName") or ""),
                "headColorBundle": str(s.get("headColorBundle") or ""),
                "isHeelOffset": bool(s.get("isHeelOffset", True)),
                "defaultHeelOffset": float(s.get("defaultHeelOffset", 0.0)),
                "useHairShadow": bool(s.get("useHairShadow", True)),
                "isInsertCharacter": bool(s.get("isInsertCharacter", False)),
                "prefabType": int(s.get("prefabType", 0)),
            }
            for s in slots
        ],
    }

    CONFIG_PATH.write_text(json.dumps(cfg, indent=2, ensure_ascii=False), encoding="utf-8")
    return cfg


def write_gacha_config(
    gacha_mode: str,
    gacha_pull: list[int],
    audio_wav_path: str,
    mute_audio: bool,
    mode: str,
    export_opts: dict[str, Any] | None = None,
    bundle_files: list[str] | None = None,
) -> dict[str, Any]:
    """Write data/mv_config.json configured for GachaViewer (appMode='gacha')."""
    ensure_dirs()
    exp = export_opts or {}
    clean_mode = (gacha_mode or "4star").strip().lower()
    clean_pull = [max(2, min(4, int(x))) for x in (gacha_pull or [4, 2, 2, 2, 2, 3, 2, 2, 2, 2])][:10]
    if not clean_pull:
        clean_pull = [4]
    pull_tag = "10pull" if len(clean_pull) > 1 else "1pull"
    out_mp4 = exp.get("outputPath") or str(
        (OUTPUT_DIR / f"gacha_{clean_mode}_{pull_tag}_{int(time.time())}.mp4").resolve()
    )
    pause_flag = (DATA_DIR / "render_pause.flag").resolve()
    if pause_flag.exists():
        try:
            pause_flag.unlink()
        except OSError:
            pass

    cfg = {
        "appMode": "gacha",
        "mode": mode,  # "live" or "render"
        "gachaMode": clean_mode,
        "gachaPull": clean_pull,
        "audioWavPath": str(Path(audio_wav_path).resolve()) if audio_wav_path and Path(audio_wav_path).is_file() else "",
        "muteAudio": bool(mute_audio),
        "width": int(exp.get("width", 1920)),
        "height": int(exp.get("height", 1080)),
        "fps": int(exp.get("fps", 60)),
        "crf": int(exp.get("crf", 18)),
        "enableSpringBones": bool(exp.get("enableSpringBones", False)),
        "enableDof": bool(exp.get("enableDof", False)),
        "pauseFlagPath": str(pause_flag),
        "bundleFiles": [str(Path(p).resolve()) for p in (bundle_files or []) if Path(p).is_file()],
        "ffmpegPath": find_ffmpeg_exe(),
        "outputMp4Path": out_mp4,
    }

    CONFIG_PATH.write_text(json.dumps(cfg, indent=2, ensure_ascii=False), encoding="utf-8")
    return cfg


class UnityRunner:
    """Manages active Unity Live or Render process."""

    def __init__(self) -> None:
        self._proc: subprocess.Popen | None = None
        self._lock = threading.Lock()

    def is_running(self) -> bool:
        with self._lock:
            return self._proc is not None and self._proc.poll() is None

    def stop(self) -> bool:
        pause_flag = DATA_DIR / "render_pause.flag"
        if pause_flag.exists():
            try:
                pause_flag.unlink()
            except OSError:
                pass
        with self._lock:
            if self._proc is not None and self._proc.poll() is None:
                self._proc.terminate()
                try:
                    self._proc.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    self._proc.kill()
                self._proc = None
                return True
            return False

    def set_render_paused(self, paused: bool) -> bool:
        pause_flag = DATA_DIR / "render_pause.flag"
        if paused:
            pause_flag.parent.mkdir(parents=True, exist_ok=True)
            pause_flag.write_text("paused\n", encoding="utf-8")
            return True
        if pause_flag.exists():
            try:
                pause_flag.unlink()
            except OSError:
                pass
        return False

    def launch_live(self, on_progress: ProgressCallback | None = None, label: str = "3DMV") -> dict[str, Any]:
        """Launch standalone SekaiMvPlayer.exe (preferred) or Unity Editor in Live mode."""
        player_exe = find_standalone_player()
        if player_exe is None:
            if not DEFAULT_UNITY_EXE.is_file():
                raise FileNotFoundError(f"Neither standalone SekaiMvPlayer.exe nor Unity Editor ({DEFAULT_UNITY_EXE}) found.")
            if not (UNITY_PROJECT_DIR / "Assets").is_dir():
                raise FileNotFoundError(f"Unity project not initialized at {UNITY_PROJECT_DIR}")

        self.stop()
        log_path = DATA_DIR / "unity_live.log"
        env = os.environ.copy()
        env["SEKAI_MV_CONFIG"] = str(CONFIG_PATH.resolve())

        if player_exe is not None:
            cmd = [
                str(player_exe),
                "-force-glcore",
                "-screen-width",
                "1280",
                "-screen-height",
                "720",
                "-screen-fullscreen",
                "0",
                "-logFile",
                str(log_path),
            ]
        else:
            cmd = [
                str(DEFAULT_UNITY_EXE),
                "-projectPath",
                str(UNITY_PROJECT_DIR),
                "-force-glcore",
                "-executeMethod",
                "BuildMvScene.LaunchLive",
                "-logFile",
                str(log_path),
            ]
        if on_progress:
            on_progress({"stage": "live", "percent": 50, "message": f"Launching {label} live window..."})

        proc = subprocess.Popen(cmd, env=env)
        with self._lock:
            self._proc = proc
        if on_progress:
            on_progress({"stage": "live", "percent": 100, "message": f"{label} live viewer started (PID {proc.pid})."})
        return {"ok": True, "pid": proc.pid, "logPath": str(log_path), "standalone": player_exe is not None}

    def render_mp4(
        self,
        output_mp4: str,
        on_progress: ProgressCallback | None = None,
        label: str = "3DMV",
        video_encoder: str | None = None,
    ) -> dict[str, Any]:
        """Run deterministic MP4 export via standalone Player (preferred) or Unity Editor + FFmpeg."""
        player_exe = find_standalone_player()
        if player_exe is None:
            if not DEFAULT_UNITY_EXE.is_file():
                raise FileNotFoundError(f"Neither standalone SekaiMvPlayer.exe nor Unity Editor ({DEFAULT_UNITY_EXE}) found.")
            if not (UNITY_PROJECT_DIR / "Assets").is_dir():
                raise FileNotFoundError(f"Unity project not initialized at {UNITY_PROJECT_DIR}")

        self.stop()
        Path(output_mp4).parent.mkdir(parents=True, exist_ok=True)
        log_path = DATA_DIR / "unity_render.log"
        if log_path.exists():
            try:
                log_path.unlink()
            except OSError:
                pass

        env = os.environ.copy()
        env["SEKAI_MV_CONFIG"] = str(CONFIG_PATH.resolve())
        if video_encoder:
            env["SEKAI_VIDEO_ENCODER"] = str(video_encoder)

        if player_exe is not None:
            # Headless GPU OpenGLCore (-batchmode without -nographics) skips DWM SwapBuffers VSync pacing
            # while running 1 full Unity tick per video frame so particles & timelines stay 100% smooth.
            cmd = [
                str(player_exe),
                "-batchmode",
                "-force-glcore",
                "-logFile",
                str(log_path),
            ]
        else:
            cmd = [
                str(DEFAULT_UNITY_EXE),
                "-projectPath",
                str(UNITY_PROJECT_DIR),
                "-force-glcore",
                "-executeMethod",
                "BuildMvScene.RenderMp4",
                "-logFile",
                str(log_path),
            ]

        if on_progress:
            on_progress({"stage": "render", "percent": 2, "message": f"Starting {label} renderer..."})

        proc = subprocess.Popen(cmd, env=env)
        with self._lock:
            self._proc = proc

        # Tail unity_render.log for [MvViewer] PROGRESS lines
        last_pos = 0
        last_pct = 2
        while proc.poll() is None:
            time.sleep(0.5)
            if log_path.is_file():
                try:
                    with open(log_path, "r", encoding="utf-8", errors="replace") as f:
                        f.seek(last_pos)
                        chunk = f.read()
                        last_pos = f.tell()
                    for line in chunk.splitlines():
                        m = re.search(r"\[MvViewer\]\s+PROGRESS\s+(\d+)/(\d+)\s+\((\d+(?:\.\d+)?)s/(\d+(?:\.\d+)?)s\)", line)
                        if m:
                            cur_f, tot_f = int(m.group(1)), max(1, int(m.group(2)))
                            pct = min(99, max(last_pct, int(cur_f * 100 / tot_f)))
                            last_pct = pct
                            if on_progress:
                                on_progress(
                                    {
                                        "stage": "render",
                                        "percent": pct,
                                        "message": f"Rendering frame {cur_f}/{tot_f} ({m.group(3)}s / {m.group(4)}s)",
                                    }
                                )
                        elif "[MvViewer] SETUP" in line and on_progress:
                            on_progress({"stage": "render", "percent": 5, "message": line.split("[MvViewer]")[-1].strip()})
                except OSError:
                    pass

        rc = proc.wait()
        with self._lock:
            self._proc = None

        out_p = Path(output_mp4)
        file_ok = out_p.is_file() and out_p.stat().st_size > 1000
        log_completed = False
        if rc != 0 and file_ok and log_path.is_file():
            try:
                log_txt = log_path.read_text(encoding="utf-8", errors="ignore")
                mv_ok = "[MvViewer] DONE " in log_txt and "ffmpegExit=0" in log_txt
                gacha_ok = "[GachaViewer] RENDER_COMPLETE " in log_txt and "[GachaViewer] ffmpeg exit code = 0" in log_txt
                log_completed = mv_ok or gacha_ok
            except OSError:
                pass
        ok = file_ok and (rc == 0 or log_completed)
        if on_progress:
            on_progress(
                {
                    "stage": "render",
                    "percent": 100 if ok else last_pct,
                    "message": f"Export complete: {out_p.name} ({out_p.stat().st_size / 1048576:.1f} MB)" if ok else f"Render failed (exit {rc})",
                }
            )
        return {
            "ok": ok,
            "exitCode": rc,
            "outputPath": str(out_p),
            "sizeBytes": out_p.stat().st_size if out_p.is_file() else 0,
            "logPath": str(log_path),
        }
