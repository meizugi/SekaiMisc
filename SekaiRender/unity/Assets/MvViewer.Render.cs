using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Sekai;
using Sekai.Core;
using Sekai.Core.Graphics;
using Sekai.Core.Live;
using Sekai.Core.Rendering;
using Sekai.Core.Setup3DUtility;
using Sekai.Live;
using Sekai.Live.Model;
using Sekai.Rendering;
using Sekai.Scripts.Live.Common;
using Sekai.Timeline.Common;
using TMPro;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Timeline;
using UTJ;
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

        _recordRT = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
        _recordRT.Create();
        _readTex = new Texture2D(w, h, TextureFormat.RGB24, false);
        if (_activePlayer != null && _activePlayer.cam != null)
            _activePlayer.cam.targetTexture = _recordRT;

        string outPath = _cfg.outputMp4Path;
        Directory.CreateDirectory(Path.GetDirectoryName(outPath));

        bool muxAudio = !_cfg.muteAudio && !string.IsNullOrEmpty(_cfg.audioWavPath) && File.Exists(_cfg.audioWavPath);
        double audioStart = Math.Max(0.0, _renderStartSec + _audioOffsetSec);

        string args;
        if (muxAudio)
        {
            args = string.Format(
                CultureInfo.InvariantCulture,
                "-y -f rawvideo -pix_fmt rgb24 -s {0}x{1} -r {2} -i - -ss {3:F3} -i \"{4}\" -vf vflip -af apad -map 0:v:0 -map 1:a:0 -c:v libx264 -preset fast -crf {5} -pix_fmt yuv420p -c:a aac -b:a 192k -movflags +faststart -shortest \"{6}\"",
                w, h, fps, audioStart, _cfg.audioWavPath, crf, outPath
            );
        }
        else
        {
            args = string.Format(
                CultureInfo.InvariantCulture,
                "-y -f rawvideo -pix_fmt rgb24 -s {0}x{1} -r {2} -i - -vf vflip -c:v libx264 -preset fast -crf {3} -pix_fmt yuv420p -movflags +faststart \"{4}\"",
                w, h, fps, crf, outPath
            );
        }

        Debug.Log($"[MvViewer] SETUP Starting FFmpeg ({w}x{h} @ {fps}fps, {_totalRenderFrames} frames, audio={muxAudio}): {outPath}");
        string ffmpegExe = !string.IsNullOrEmpty(_cfg.ffmpegPath) ? _cfg.ffmpegPath : "ffmpeg";
        var psi = new ProcessStartInfo(ffmpegExe, args)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        _ffmpeg = Process.Start(psi);
        _ffmpeg.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data) && (e.Data.Contains("Error") || e.Data.Contains("error")))
                Debug.LogWarning("[ffmpeg] " + e.Data);
        };
        _ffmpeg.BeginErrorReadLine();
        _ffmpegIn = _ffmpeg.StandardInput.BaseStream;
        _ffmpegWriteError = null;
        _ffmpegQueue = new BlockingCollection<byte[]>(8);
        _ffmpegWriterThread = new Thread(FfmpegWriterLoop)
        {
            IsBackground = true,
            Name = "MvFfmpegWriter",
        };
        _ffmpegWriterThread.Start();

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

    private void FfmpegWriterLoop()
    {
        try
        {
            foreach (byte[] frame in _ffmpegQueue.GetConsumingEnumerable())
            {
                if (_ffmpegIn == null) break;
                _ffmpegIn.Write(frame, 0, frame.Length);
            }
        }
        catch (Exception ex)
        {
            _ffmpegWriteError = ex;
        }
    }

    private bool CaptureCurrentRenderFrame(double t)
    {
        SyncActiveCameraPostEffect();
        Camera activeCam = _activePlayer != null ? _activePlayer.cam : null;
        if (activeCam == null) return false;

        var prevTarget = activeCam.targetTexture;
        var prevActive = RenderTexture.active;
        activeCam.targetTexture = _recordRT;
        activeCam.Render();
        if (_cutInTransAlpha > 0.001f)
            DrawTransitionOverlayToRT(_recordRT, _cutInTransColor, _cutInTransAlpha);
        RenderTexture.active = _recordRT;
        _readTex.ReadPixels(new Rect(0, 0, _recordRT.width, _recordRT.height), 0, 0, false);
        RenderTexture.active = prevActive;
        activeCam.targetTexture = prevTarget;

        byte[] raw = _readTex.GetRawTextureData();
        if (_ffmpegWriteError != null) return false;
        if (_ffmpegQueue != null)
            _ffmpegQueue.Add(raw);
        else
            _ffmpegIn.Write(raw, 0, raw.Length);

        _renderedFrames++;

        if (_renderedFrames % 30 == 0 || _renderedFrames == _totalRenderFrames)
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

        CaptureCurrentRenderFrame(_pendingRenderTime);

        if (_renderedFrames >= _totalRenderFrames || _ffmpegWriteError != null)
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
        int code = 0;
        if (_ffmpegQueue != null)
        {
            try { _ffmpegQueue.CompleteAdding(); } catch { }
        }
        if (_ffmpegWriterThread != null)
        {
            try { _ffmpegWriterThread.Join(30000); } catch { }
            _ffmpegWriterThread = null;
        }
        if (_ffmpegQueue != null)
        {
            try { _ffmpegQueue.Dispose(); } catch { }
            _ffmpegQueue = null;
        }
        if (_ffmpegWriteError != null)
        {
            Debug.LogError("[MvViewer] FFmpeg pipe write failed: " + _ffmpegWriteError.Message);
            code = 1;
        }
        try { _ffmpegIn?.Flush(); _ffmpegIn?.Close(); } catch { }
        _ffmpegIn = null;
        if (_ffmpeg != null)
        {
            try
            {
                if (!_ffmpeg.WaitForExit(60000)) _ffmpeg.Kill();
                if (_ffmpeg.ExitCode != 0) code = _ffmpeg.ExitCode;
            }
            catch { code = 1; }
            _ffmpeg.Dispose();
            _ffmpeg = null;
        }
        if (_recordRT != null)
        {
            for (int i = 0; i < _players.Count; i++)
            {
                var cam = _players[i]?.cam;
                if (cam != null && cam.targetTexture == _recordRT) cam.targetTexture = null;
            }
            _recordRT.Release();
            Destroy(_recordRT);
            _recordRT = null;
        }
        if (_readTex != null)
        {
            Destroy(_readTex);
            _readTex = null;
        }
        return code;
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
        GUI.Label(new Rect(x, y, 480f, 22f), $"<b>{_cfg.mvId} — {_cfg.title}{cutTag}</b>   |   {timeStr}   |   {_fpsSmooth:F0} fps");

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

    private static string FormatTime(double sec)
    {
        int s = Math.Max(0, (int)sec);
        return $"{s / 60}:{s % 60:00}";
    }
}
