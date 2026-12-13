using System;
using System.IO;
using System.Linq;
using Sekai;
using Sekai.Core;
using Sekai.Rendering;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Timeline;
using Debug = UnityEngine.Debug;

public partial class GachaViewer
{
    private void StopRecordingResources()
    {
        if (_recorder != null)
        {
            if (_mainCam != null)
            {
                if (_mainCam.targetTexture == _recorder.RenderTarget)
                    _mainCam.targetTexture = null;
                _mainCam.enabled = true;
            }
            int code = _recorder.StopAndDispose("GachaViewer");
            Debug.Log($"[GachaViewer] ffmpeg exit code = {code}");
            _recorder = null;
        }
        if (_renderHookGo != null)
        {
            Destroy(_renderHookGo);
            _renderHookGo = null;
        }
        Time.captureFramerate = 0;
        _frameEvaluated = false;
        _recording = false;
    }

    private void BeginRecording(string outputMp4, int width, int height, int fps, int crf)
    {
        try
        {
            BeginRecordingInternal(outputMp4, width, height, fps, crf);
        }
        catch (Exception ex)
        {
            Debug.LogError("[GachaViewer] BeginRecording FAILED: " + ex);
            StopRecordingResources();
            ExitApp(3);
        }
    }

    private void BeginRecordingInternal(string outputMp4, int width, int height, int fps, int crf)
    {
        _recordOutMp4 = Path.GetFullPath(outputMp4);
        string outDir = Path.GetDirectoryName(_recordOutMp4);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        _recordedFrames = 0;
        _elapsedSimTime = 0.0;

        string ffmpegExe = FindFfmpeg();
        if (string.IsNullOrEmpty(ffmpegExe))
        {
            Debug.LogError("[GachaViewer] ffmpeg not found! Install ffmpeg and add it to PATH or set FFMPEG_PATH.");
            ExitApp(2);
            return;
        }

        Time.captureFramerate = fps;
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = -1;
        Application.runInBackground = true;

        _recorder = new FfmpegPipeRecorder();
        _recorder.AllocateTargets(width, height, fps);

        SpawnAndPlay(currentMode, _recorder.RenderTarget);
        RenderSettings.skybox = null;
        if (_mainCam != null)
        {
            _mainCam.aspect = (float)width / height;
            _mainCam.clearFlags = CameraClearFlags.SolidColor;
            _mainCam.backgroundColor = Color.black;
            // Manual _mainCam.Render() runs in OnLateRenderCapture; disabling automatic render avoids 2x GPU work per frame!
            _mainCam.enabled = false;
        }
        if (_director != null)
        {
            var ta = _director.playableAsset as TimelineAsset;
            if (ta != null)
            {
                var lt = ta.GetOutputTracks().Where(t => t != null).FirstOrDefault(t => t.name == "Loop Track");
                if (lt != null) lt.muted = true;
            }
            _director.timeUpdateMode = DirectorUpdateMode.Manual;
            _director.RebuildGraph();
            _director.time = 0.0;
            _director.Evaluate();
            _triggered = true;
        }

        double rawDur = (_director != null && _director.duration > 1.0) ? _director.duration : 19.3667;
        double targetDuration = Math.Min(rawDur - 0.06, GachaEndHoldSec);
        _totalRecordFrames = Math.Max(1, (int)Math.Ceiling(targetDuration * fps));

        string audioWav = (!muteAudio && !string.IsNullOrEmpty(_audioWavPath) && File.Exists(_audioWavPath))
            ? _audioWavPath
            : null;
        string ffArgs = FfmpegPipeRecorder.BuildArgs(width, height, fps, crf, _recordOutMp4, audioWav, 0.0, padAudio: false, ffmpegExe: ffmpegExe, useNv12: _recorder.UsingNv12);
        _recorder.StartProcess(ffmpegExe, ffArgs, "GachaFfmpegWriter");

        _frameEvaluated = false;
        _renderHookGo = new GameObject("GachaRenderEndHook");
        _renderHookGo.AddComponent<GachaRenderEndHook>().Owner = this;
        _recording = true;

        Debug.Log($"[MvViewer] SETUP Starting Gacha FFmpeg ({width}x{height} @ {fps}fps, {_totalRecordFrames} frames, encoder={_recorder.ActiveEncoder}, nv12={_recorder.UsingNv12}, async={_recorder.UsingAsyncReadback}, audio={audioWav != null}): {_recordOutMp4}");
    }

    internal void OnLateRenderCapture()
    {
        if (!_recording || !_frameEvaluated || _recorder == null) return;
        _frameEvaluated = false;

        try { _charaUpdateMethod?.Invoke(_chara, null); } catch { }
        try { _charaHair?.OnUpdate(); } catch { }

        if (_postEffect != null)
        {
            if (!enableDof)
                _postEffect.SetFocalLength(0f);
            try { _postEffectLateUpdateMethod?.Invoke(_postEffect, null); } catch { }
            if (enableDof)
            {
                try { _applySekaiDofMethod?.Invoke(_postEffect, null); } catch { }
            }
            else
            {
                Shader.SetGlobalVector(ShaderPropertyID.CoCParams, Vector4.zero);
            }
        }
        if (_meshFlare != null)
        {
            try { _meshFlareUpdateMethod?.Invoke(_meshFlare, null); } catch { }
        }

        if (_mainCam != null)
        {
            if (_fovParamTransform != null)
            {
                float rawFov = _fovParamTransform.localPosition.z * 100f;
                if (rawFov > 1f && rawFov < 179f)
                    _mainCam.fieldOfView = SekaiCameraAspect.CalculateVerticalFov(rawFov);
            }
            _mainCam.targetTexture = _recorder.RenderTarget;
            _mainCam.aspect = (float)_recordWidth / _recordHeight;
            _mainCam.Render();
        }

        if (!_recorder.CaptureRenderTarget())
        {
            StopRecordingResources();
            ExitApp(3);
            return;
        }

        _recordedFrames++;
        _elapsedSimTime = _recordedFrames / (double)_recordFps;
        double rawDurRec = (_director != null && _director.duration > 1.0) ? _director.duration : 19.3667;
        double targetDuration = Math.Min(rawDurRec - 0.06, GachaEndHoldSec);
        if (_recordedFrames % 10 == 0 || _recordedFrames >= _totalRecordFrames)
            Debug.Log($"[MvViewer] PROGRESS {_recordedFrames}/{_totalRecordFrames} ({_elapsedSimTime:F2}s/{targetDuration:F2}s)");

        bool finished = (_elapsedSimTime >= targetDuration) || (_recordedFrames >= _recordFps * 25);
        if (finished)
        {
            StopRecordingResources();
            Debug.Log($"[GachaViewer] RENDER_COMPLETE frames={_recordedFrames} out={_recordOutMp4}");
            ExitApp(0);
        }
    }

    private bool IsMouseOverHud()
    {
        Vector3 mp = Input.mousePosition;
        float yTop = Screen.height - mp.y;
        return mp.x >= 10f && mp.x <= 400f && yTop >= 10f && yTop <= 215f;
    }

    private void SyncLiveAudio(float effectiveTimelineTime)
    {
        if (_waitAudioSrc != null) _waitAudioSrc.mute = muteAudio;
        if (_audioSrc != null) _audioSrc.mute = muteAudio;

        // Before tap: loop the full 38.14s gacha_3rd wait BGM seamlessly between its native loop points (8.368s..38.140s).
        if (!_triggered)
        {
            if (_audioSrc != null && _audioSrc.isPlaying)
                _audioSrc.Stop();

            if (_waitAudioSrc != null && _waitAudioClip != null)
            {
                if (!_waitAudioSrc.isPlaying)
                {
                    _waitAudioSrc.Play();
                }
                else
                {
                    float loopEnd = Mathf.Min(WaitBgmLoopEndSec, _waitAudioClip.length - 0.05f);
                    if (_waitAudioSrc.time >= loopEnd)
                        _waitAudioSrc.time = Mathf.Min(WaitBgmLoopStartSec, loopEnd * 0.5f);
                }
            }
            else if (_audioSrc != null && _audioClip != null)
            {
                if (!_audioSrc.isPlaying)
                {
                    _audioSrc.time = Mathf.Clamp(effectiveTimelineTime, 0f, Math.Min(2.9f, _audioClip.length - 0.1f));
                    _audioSrc.Play();
                }
                else if (_audioSrc.time >= 2.92f)
                {
                    _audioSrc.time = 0f;
                }
            }
            return;
        }

        // Post-tap: LoopBehaviour.OnTrigger() shifts all post-tap clips earlier by (3.0 - clickTime),
        // so effectiveTimelineTime (= _director.time + TriggerInvokedOffesetTime) jumps immediately to 3.000s!
        if (_waitAudioSrc != null && _waitAudioSrc.isPlaying)
            _waitAudioSrc.Stop();

        if (_audioSrc == null || _audioClip == null) return;

        float targetAudioTime = Mathf.Clamp(effectiveTimelineTime, 0f, _audioClip.length - 0.05f);
        if (!_audioSyncedPostTap)
        {
            _audioSyncedPostTap = true;
            _audioSrc.time = targetAudioTime;
            _audioSrc.Play();
        }
        else if (_audioSrc.isPlaying && effectiveTimelineTime < _audioClip.length - 0.1f)
        {
            if (Mathf.Abs(_audioSrc.time - targetAudioTime) > 0.08f)
                _audioSrc.time = targetAudioTime;
        }
    }

    private void TogglePause()
    {
        if (_director == null) return;
        double rawDur = _director.duration > 1.0 ? _director.duration : 19.3667;
        double endHold = Math.Min(rawDur - 0.06, GachaEndHoldSec);
        if (_completed || (_triggered && GetEffectiveTimelineTime() >= endHold - 0.02))
        {
            SpawnAndPlay(currentMode);
            return;
        }
        _paused = !_paused;
        if (_paused)
        {
            _director.Pause();
            if (_audioSrc != null && _audioSrc.isPlaying) _audioSrc.Pause();
            if (_waitAudioSrc != null && _waitAudioSrc.isPlaying) _waitAudioSrc.Pause();
        }
        else
        {
            _director.Resume();
            if (_audioSyncedPostTap)
            {
                if (_audioSrc != null) _audioSrc.UnPause();
            }
            else if (_waitAudioSrc != null && _waitAudioClip != null)
            {
                _waitAudioSrc.UnPause();
            }
            else if (_audioSrc != null)
            {
                _audioSrc.UnPause();
            }
        }
        _status = _paused ? "Paused" : "Playing";
    }

    private void ToggleMute()
    {
        muteAudio = !muteAudio;
        if (_audioSrc != null) _audioSrc.mute = muteAudio;
        if (_waitAudioSrc != null) _waitAudioSrc.mute = muteAudio;
    }

    private void TriggerLoop()
    {
        if (_waitTimeline != null && !_triggered)
        {
            _waitTimeline.Trigger = true;
            _triggered = true;
            _audioSyncedPostTap = false;
            _status = "Triggered";
            // Immediately hand off from wait BGM to pull SE/BGM on the exact click frame (0ms delay)
            SyncLiveAudio((float)GetEffectiveTimelineTime());
        }
    }

    private void PrepareAudioForLive(RarityMode mode)
    {
        string wavPath = _audioWavPath;
        string dir = !string.IsNullOrEmpty(wavPath) ? Path.GetDirectoryName(wavPath) : null;
        if (!string.IsNullOrEmpty(wavPath))
        {
            string wantName = (mode == RarityMode.Rainbow4Star || mode == RarityMode.Flip3To4Star) ? "gacha_rainbow.wav" : "gacha_normal.wav";
            string alt = !string.IsNullOrEmpty(dir) ? Path.Combine(dir, wantName) : wantName;
            if (File.Exists(alt)) wavPath = alt;
        }
        if (string.IsNullOrEmpty(wavPath) || !File.Exists(wavPath))
            return;

        if (_audioClip != null)
        {
            Destroy(_audioClip);
            _audioClip = null;
        }
        _audioClip = WavLoader.LoadClip(wavPath);
        if (_audioClip == null) return;

        if (_audioSrc == null)
        {
            _audioSrc = gameObject.AddComponent<AudioSource>();
            _audioSrc.playOnAwake = false;
            _audioSrc.spatialBlend = 0f;
            _audioSrc.loop = false;
        }
        _audioSrc.clip = _audioClip;
        _audioSrc.mute = muteAudio;
        _audioSrc.Stop();

        string waitPath = !string.IsNullOrEmpty(dir) ? Path.Combine(dir, "gacha_wait_bgm.wav") : "gacha_wait_bgm.wav";
        if (File.Exists(waitPath))
        {
            if (_waitAudioClip == null)
                _waitAudioClip = WavLoader.LoadClip(waitPath);
            if (_waitAudioClip != null)
            {
                if (_waitAudioSrc == null)
                {
                    _waitAudioSrc = gameObject.AddComponent<AudioSource>();
                    _waitAudioSrc.playOnAwake = false;
                    _waitAudioSrc.spatialBlend = 0f;
                    _waitAudioSrc.loop = false;
                }
                _waitAudioSrc.clip = _waitAudioClip;
                _waitAudioSrc.mute = muteAudio;
                _waitAudioSrc.time = 0f;
                _waitAudioSrc.Play();
                return;
            }
        }

        // Fallback if wait BGM file doesn't exist
        _audioSrc.time = 0f;
        _audioSrc.Play();
    }

    private void OnGUI()
    {
        if (!showHud || _recording) return;
        GUILayout.BeginArea(new Rect(14, 14, 380, 200), GUI.skin.box);
        GUILayout.Label($"SekaiRender — Gacha | {_status}");
        if (_director != null)
            GUILayout.Label($"Time: {GetEffectiveTimelineTime():F2}s / {_director.duration:F2}s   |   Audio: {(muteAudio ? "Muted" : "On")}");
        GUILayout.BeginHorizontal();
        string pauseLabel = _completed ? "Replay (Space)" : (_paused ? "Resume (Space)" : "Pause (Space)");
        if (GUILayout.Button(pauseLabel, GUILayout.Height(24))) TogglePause();
        if (GUILayout.Button(muteAudio ? "Unmute (M)" : "Mute (M)", GUILayout.Height(24))) ToggleMute();
        if (GUILayout.Button("Trigger (Enter)", GUILayout.Height(24))) TriggerLoop();
        if (GUILayout.Button("Replay (R)", GUILayout.Height(24))) SpawnAndPlay(currentMode);
        GUILayout.EndHorizontal();
        GUILayout.Label("[1] 2* Blue  [2] 3* Gold  [3] 4* Rainbow  [4] 3*->4* Flip");
        GUILayout.Label("[T] 1/10-pull  [H] Hide HUD");
        GUILayout.EndArea();
    }

    private string FindFfmpeg()
    {
        if (!string.IsNullOrEmpty(_ffmpegOverridePath) && File.Exists(_ffmpegOverridePath))
            return _ffmpegOverridePath;

        string env = Environment.GetEnvironmentVariable("FFMPEG_PATH");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        string exeName = Application.platform == RuntimePlatform.WindowsEditor || Application.platform == RuntimePlatform.WindowsPlayer
            ? "ffmpeg.exe"
            : "ffmpeg";

        foreach (string dir in pathEnv.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            string cand = Path.Combine(dir.Trim(), exeName);
            if (File.Exists(cand)) return cand;
        }
        return null;
    }
}
