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
            if (_mainCam != null && _mainCam.targetTexture == _recorder.RenderTarget)
                _mainCam.targetTexture = null;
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
        string ffArgs = FfmpegPipeRecorder.BuildArgs(width, height, fps, crf, _recordOutMp4, audioWav, 0.0, padAudio: false);
        _recorder.StartProcess(ffmpegExe, ffArgs, "GachaFfmpegWriter");

        _frameEvaluated = false;
        _renderHookGo = new GameObject("GachaRenderEndHook");
        _renderHookGo.AddComponent<GachaRenderEndHook>().Owner = this;
        _recording = true;

        Debug.Log($"[MvViewer] SETUP Starting Gacha FFmpeg ({width}x{height} @ {fps}fps, {_totalRecordFrames} frames, audio={audioWav != null}): {_recordOutMp4}");
    }

    internal void OnLateRenderCapture()
    {
        if (!_recording || !_frameEvaluated || _recorder == null) return;
        _frameEvaluated = false;

        try { _charaUpdateMethod?.Invoke(_chara, null); } catch { }
        try { _charaHair?.OnUpdate(); } catch { }

        if (!enableDof && _postEffect != null)
        {
            _postEffect.SetFocalLength(0f);
            Shader.SetGlobalVector(ShaderPropertyID.CoCParams, Vector4.zero);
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
        if (_recordedFrames % Math.Max(1, _recordFps / 2) == 0 || _recordedFrames >= _totalRecordFrames)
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

    private void SyncLiveAudio(float timelineTime)
    {
        if (_audioSrc == null || _audioClip == null) return;
        _audioSrc.mute = muteAudio;

        if (!_triggered)
        {
            if (!_audioSrc.isPlaying)
            {
                _audioSrc.time = Mathf.Clamp(timelineTime, 0f, Math.Min(2.9f, _audioClip.length - 0.1f));
                _audioSrc.Play();
            }
            else if (_audioSrc.time >= 2.92f)
            {
                _audioSrc.time = 0f;
            }
            return;
        }

        if (!_audioSyncedPostTap && timelineTime >= 2.95f)
        {
            _audioSyncedPostTap = true;
            _audioSrc.time = Mathf.Clamp(timelineTime, 0f, _audioClip.length - 0.05f);
            if (!_audioSrc.isPlaying) _audioSrc.Play();
        }
        else if (_audioSyncedPostTap && _audioSrc.isPlaying && timelineTime < _audioClip.length - 0.1f)
        {
            if (Mathf.Abs(_audioSrc.time - timelineTime) > 0.25f)
                _audioSrc.time = Mathf.Clamp(timelineTime, 0f, _audioClip.length - 0.05f);
        }
    }

    private void TogglePause()
    {
        if (_director == null) return;
        double rawDur = _director.duration > 1.0 ? _director.duration : 19.3667;
        double endHold = Math.Min(rawDur - 0.06, GachaEndHoldSec);
        if (_triggered && _director.time >= endHold - 0.02)
        {
            SpawnAndPlay(currentMode);
            return;
        }
        _paused = !_paused;
        if (_paused)
        {
            _director.Pause();
            if (_audioSrc != null && _audioSrc.isPlaying) _audioSrc.Pause();
        }
        else
        {
            _director.Resume();
            if (_audioSrc != null) _audioSrc.UnPause();
        }
        _status = _paused ? "Paused" : "Playing";
    }

    private void ToggleMute()
    {
        muteAudio = !muteAudio;
        if (_audioSrc != null) _audioSrc.mute = muteAudio;
    }

    private void TriggerLoop()
    {
        if (_waitTimeline != null && !_triggered)
        {
            _waitTimeline.Trigger = true;
            _triggered = true;
            _audioSyncedPostTap = false;
            _status = "Triggered";
        }
    }

    private void PrepareAudioForLive(RarityMode mode)
    {
        string wavPath = _audioWavPath;
        if (!string.IsNullOrEmpty(wavPath))
        {
            string dir = Path.GetDirectoryName(wavPath);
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
            _audioSrc = gameObject.GetComponent<AudioSource>() ?? gameObject.AddComponent<AudioSource>();
            _audioSrc.playOnAwake = false;
            _audioSrc.spatialBlend = 0f;
            _audioSrc.loop = false;
        }
        _audioSrc.clip = _audioClip;
        _audioSrc.mute = muteAudio;
        _audioSrc.time = 0f;
        _audioSrc.Play();
    }

    private void OnGUI()
    {
        if (!showHud || _recording) return;
        GUILayout.BeginArea(new Rect(14, 14, 380, 200), GUI.skin.box);
        GUILayout.Label($"SekaiRender — Gacha | {_status}");
        if (_director != null)
            GUILayout.Label($"Time: {_director.time:F2}s / {_director.duration:F2}s   |   Audio: {(muteAudio ? "Muted" : "On")}");
        GUILayout.BeginHorizontal();
        if (GUILayout.Button(_paused ? "Resume (Space)" : "Pause (Space)", GUILayout.Height(24))) TogglePause();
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
