using System;
using System.Globalization;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

#if UNITY_EDITOR
using UnityEditor;
#endif

public partial class MvViewer
{
    // =========================================================================
    // Deterministic MP4 Export (FFmpeg rawvideo + optional AAC song audio mux)
    // =========================================================================
    private void BeginRender()
    {
        int w = Mathf.Clamp(_cfg.width, 320, 3840);
        int h = Mathf.Clamp(_cfg.height, 180, 2160);
        int fps = Mathf.Clamp(_cfg.fps, 15, 60);
        int crf = Mathf.Clamp(_cfg.crf, 12, 35);

        _renderStartSec = DefaultStartSec();
        double maxDur = _cfg.maxDurationSec > 0.1f ? _cfg.maxDurationSec : (_timelineDuration - _renderStartSec);
        _renderEndSec = Math.Min(_timelineDuration, _renderStartSec + maxDur);
        if (_renderEndSec <= _renderStartSec + 0.05)
            _renderEndSec = _renderStartSec + Math.Max(1.0, _timelineDuration);

        _totalRenderFrames = Math.Max(1, (int)Math.Ceiling((_renderEndSec - _renderStartSec) * fps));
        _renderedFrames = 0;
        _renderFinished = false;

        Time.captureFramerate = fps;
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = -1;
        Application.runInBackground = true;

        _recorder = new FfmpegPipeRecorder();
        _recorder.AllocateTargets(w, h, fps);
        for (int i = 0; i < _players.Count; i++)
        {
            if (_players[i]?.cam != null)
            {
                _players[i].cam.targetTexture = _recorder.RenderTarget;
                // Manual cam.Render() runs in RenderEndHook; disabling automatic render avoids 2x GPU work per frame!
                _players[i].cam.enabled = false;
            }
        }

        string outPath = _cfg.outputMp4Path;
        Directory.CreateDirectory(Path.GetDirectoryName(outPath));

        string audioWav = (!_cfg.muteAudio && !string.IsNullOrEmpty(_cfg.audioWavPath) && File.Exists(_cfg.audioWavPath))
            ? _cfg.audioWavPath
            : null;
        double audioStart = Math.Max(0.0, _renderStartSec + _audioOffsetSec);
        string args = FfmpegPipeRecorder.BuildArgs(w, h, fps, crf, outPath, audioWav, audioStart, padAudio: true, ffmpegExe: _cfg.ffmpegPath, useNv12: _recorder.UsingNv12);

        Debug.Log($"[MvViewer] SETUP Starting FFmpeg ({w}x{h} @ {fps}fps, {_totalRenderFrames} frames, encoder={_recorder.ActiveEncoder}, nv12={_recorder.UsingNv12}, async={_recorder.UsingAsyncReadback}, audio={audioWav != null}): {outPath}");
        _recorder.StartProcess(_cfg.ffmpegPath, args, "MvFfmpegWriter");

        EvaluateAll(_renderStartSec);
        SyncActiveCameraPostEffect();
        for (int p = 0; p < _players.Count; p++)
        {
            var pl = _players[p];
            if (pl == null) continue;
            for (int c = 0; c < pl.characters.Count; c++)
            {
                if (pl.characters[c] != null)
                {
                    try { pl.characters[c].CalmDownSpringBone(); } catch { }
                }
            }
        }

        var hookGo = new GameObject("RenderEndHook");
        hookGo.transform.SetParent(_root.transform, false);
        hookGo.AddComponent<RenderEndHook>().Owner = this;
    }

    private void StepRenderEvaluate()
    {
        if (_renderFinished) return;

        if (_renderedFrames >= _totalRenderFrames)
        {
            FinishRender();
            return;
        }

        _pendingRenderTime = _renderStartSec + _renderedFrames / (double)Mathf.Clamp(_cfg.fps, 15, 60);
        EvaluateAll(_pendingRenderTime);
    }

    private bool CaptureCurrentRenderFrame(double t)
    {
        SyncActiveCameraPostEffect();
        Camera activeCam = _activePlayer != null ? _activePlayer.cam : null;
        if (activeCam == null || _recorder == null || _recorder.RenderTarget == null) return false;

        var prevTarget = activeCam.targetTexture;
        if (activeCam.enabled) activeCam.enabled = false;
        activeCam.targetTexture = _recorder.RenderTarget;
        activeCam.Render();
        if (_cutInTransAlpha > 0.001f)
            DrawTransitionOverlayToRT(_recorder.RenderTarget, _cutInTransColor, _cutInTransAlpha);
        bool ok = _recorder.CaptureRenderTarget();
        activeCam.targetTexture = prevTarget;
        if (!ok) return false;

        _renderedFrames++;

        if (_renderedFrames % 10 == 0 || _renderedFrames == _totalRenderFrames)
        {
            Debug.Log(string.Format(
                CultureInfo.InvariantCulture,
                "[MvViewer] PROGRESS {0}/{1} ({2:F2}s/{3:F2}s)",
                _renderedFrames, _totalRenderFrames, t, _renderEndSec
            ));
        }
        return true;
    }

    private void StepRenderCapture()
    {
        if (_renderFinished || _renderedFrames >= _totalRenderFrames) return;

        bool captured = CaptureCurrentRenderFrame(_pendingRenderTime);

        if (!captured || _renderedFrames >= _totalRenderFrames || (_recorder != null && _recorder.HasError))
        {
            FinishRender();
        }
    }

    private void DrawTransitionOverlayToRT(RenderTexture rt, Color col, float alpha)
    {
        if (alpha <= 0.001f) return;
        if (_transitionMat == null)
        {
            var shader = Shader.Find("Hidden/Internal-Colored");
            if (shader == null) return;
            _transitionMat = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            _transitionMat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            _transitionMat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            _transitionMat.SetInt("_Cull", (int)CullMode.Off);
            _transitionMat.SetInt("_ZWrite", 0);
            _transitionMat.SetInt("_ZTest", (int)CompareFunction.Always);
        }
        Color drawCol = new Color(col.r, col.g, col.b, Mathf.Clamp01(alpha));
        _transitionMat.SetColor("_Color", drawCol);
        RenderTexture.active = rt;
        GL.PushMatrix();
        GL.LoadOrtho();
        _transitionMat.SetPass(0);
        GL.Begin(GL.QUADS);
        GL.Color(Color.white);
        GL.Vertex3(0f, 0f, 0f);
        GL.Vertex3(0f, 1f, 0f);
        GL.Vertex3(1f, 1f, 0f);
        GL.Vertex3(1f, 0f, 0f);
        GL.End();
        GL.PopMatrix();
    }

    private void FinishRender()
    {
        if (_renderFinished) return;
        _renderFinished = true;
        int exitCode = StopRenderResources();
        Debug.Log($"[MvViewer] DONE frames={_renderedFrames}, ffmpegExit={exitCode}, out={_cfg.outputMp4Path}");
#if UNITY_EDITOR
        EditorApplication.Exit(exitCode == 0 ? 0 : 1);
#else
        Application.Quit(exitCode == 0 ? 0 : 1);
#endif
    }

    private int StopRenderResources()
    {
        if (_recorder != null)
        {
            for (int i = 0; i < _players.Count; i++)
            {
                var cam = _players[i]?.cam;
                if (cam != null)
                {
                    if (cam.targetTexture == _recorder.RenderTarget)
                        cam.targetTexture = null;
                    cam.enabled = (_players[i] == _activePlayer);
                }
            }
            int code = _recorder.StopAndDispose("MvViewer");
            _recorder = null;
            return code;
        }
        return 0;
    }

    // =========================================================================
    // Interactive On-Screen HUD & Cut-In Flash (Live Mode)
    // =========================================================================
    private void OnGUI()
    {
        if (!_ready || _renderMode) return;

        if (_cutInTransAlpha > 0.001f)
        {
            GUI.color = new Color(_cutInTransColor.r, _cutInTransColor.g, _cutInTransColor.b, Mathf.Clamp01(_cutInTransAlpha));
            GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), Texture2D.whiteTexture);
            GUI.color = Color.white;
        }

        if (!_showHud) return;

        if (_hudLabelStyle == null)
        {
            _hudLabelStyle = new GUIStyle(GUI.skin.label) { richText = true, fontSize = 13 };
            _hudLabelStyle.normal.textColor = Color.white;
            var jpFont = Resources.Load<Font>("font/fot-rodinntlgpro-db");
            if (jpFont != null) _hudLabelStyle.font = jpFont;
        }

        float barH = 66f;
        float margin = 16f;
        float barW = Screen.width - margin * 2f;
        float barY = Screen.height - barH - margin;

        GUI.color = new Color(0.05f, 0.07f, 0.11f, 0.84f);
        GUI.DrawTexture(new Rect(margin, barY, barW, barH), Texture2D.whiteTexture);
        GUI.color = Color.white;

        float x = margin + 12f;
        float y = barY + 8f;

        string cutTag = (_activePlayer != null && _activePlayer.isCutIn) ? $" [CUT-IN {_activePlayer.mvId}]" : "";
        string timeStr = $"{FormatTime(_currentTime)} / {FormatTime(_timelineDuration)}";
        GUI.Label(new Rect(x, y, 480f, 22f), $"<b>{_cfg.mvId} — {_cfg.title}{cutTag}</b>   |   {timeStr}   |   {_fpsSmooth:F0} fps", _hudLabelStyle);

        float bx = margin + barW - 360f;
        if (GUI.Button(new Rect(bx, y, 76f, 24f), _paused ? "Play" : "Pause")) TogglePause();
        if (GUI.Button(new Rect(bx + 82f, y, 48f, 24f), "-5s")) SeekTo(_currentTime - 5.0);
        if (GUI.Button(new Rect(bx + 134f, y, 48f, 24f), "+5s")) SeekTo(_currentTime + 5.0);
        if (GUI.Button(new Rect(bx + 188f, y, 76f, 24f), _cfg.muteAudio ? "Unmute" : "Mute"))
        {
            _cfg.muteAudio = !_cfg.muteAudio;
            if (_audioSource != null) _audioSource.mute = _cfg.muteAudio;
        }
        if (GUI.Button(new Rect(bx + 270f, y, 76f, 24f), "Hide [H]")) _showHud = false;

        float sliderVal = (float)_currentTime;
        float newVal = GUI.HorizontalSlider(new Rect(x, barY + 38f, barW - 24f, 20f), sliderVal, 0f, (float)Math.Max(0.1, _timelineDuration));
        if (Math.Abs(newVal - sliderVal) > 0.05f)
        {
            SeekTo(newVal);
        }
    }

    private GUIStyle _hudLabelStyle;

    private static string FormatTime(double sec)
    {
        int s = Math.Max(0, (int)sec);
        return $"{s / 60}:{s % 60:00}";
    }
}
