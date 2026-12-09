using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using UnityEngine;
using Debug = UnityEngine.Debug;

public partial class StoryViewer
{
    private RenderTexture _recordRT;
    private Texture2D _readTex;
    private Process _ffmpeg;
    private Stream _ffmpegIn;
    private BlockingCollection<byte[]> _ffmpegQueue;
    private Thread _ffmpegWriterThread;
    private volatile Exception _ffmpegWriteError;
    private StoryRenderEndHook _renderEndHook;

    private int _renderedFrames;
    private int _maxRenderFrames;
    private bool _renderFinished;
    private bool _framePendingCapture;

    private void BeginRender()
    {
        int w = Mathf.Clamp(_cfg.width, 320, 3840);
        int h = Mathf.Clamp(_cfg.height, 180, 2160);
        int fps = Mathf.Clamp(_cfg.fps, 15, 60);
        int crf = Mathf.Clamp(_cfg.crf, 12, 35);

        _renderedFrames = 0;
        _maxRenderFrames = _cfg.maxDurationSec > 0.1f ? Mathf.CeilToInt(_cfg.maxDurationSec * fps) : (fps * 3600);
        _renderFinished = false;
        _framePendingCapture = false;

        Time.captureFramerate = fps;
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = -1;
        Application.runInBackground = true;

        _recordRT = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
        _recordRT.Create();
        _readTex = new Texture2D(w, h, TextureFormat.RGB24, false);
        _cam.targetTexture = _recordRT;
        UpdateQuadToFrustum(_bgPrimaryGo.transform, _camCurrentOrtho);
        UpdateQuadToFrustum(_bgFadeGo.transform, _camCurrentOrtho);

        // Hide interactive Live HUD buttons during MP4 export
        if (_hudControlsRoot != null) _hudControlsRoot.SetActive(false);

        string outPath = _cfg.outputMp4Path;
        if (string.IsNullOrEmpty(outPath))
            throw new InvalidOperationException("outputMp4Path is required for render mode.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)));

        string args = string.Format(
            CultureInfo.InvariantCulture,
            "-y -f rawvideo -pix_fmt rgb24 -s {0}x{1} -r {2} -i - -vf vflip -c:v libx264 -preset fast -crf {3} -pix_fmt yuv420p -movflags +faststart \"{4}\"",
            w, h, fps, crf, outPath
        );

        Debug.Log($"[StoryViewer] SETUP Starting FFmpeg ({w}x{h} @ {fps}fps, crf={crf}): {outPath}");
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
            Name = "StoryFfmpegWriter",
        };
        _ffmpegWriterThread.Start();

        var hookGo = new GameObject("StoryRenderEndHook");
        _renderEndHook = hookGo.AddComponent<StoryRenderEndHook>();
        _renderEndHook.Owner = this;

        // Prime initial frame
        StepStory(1f / fps);
        _framePendingCapture = true;
    }

    private void StepRenderFrame()
    {
        if (_renderFinished) return;
        int fps = Mathf.Clamp(_cfg.fps, 15, 60);
        StepStory(1f / fps);
        _framePendingCapture = true;
    }

    public void OnLateRenderTick()
    {
        if (!_renderMode || _renderFinished || !_framePendingCapture) return;
        _framePendingCapture = false;

        if (_ffmpegWriteError != null)
        {
            Debug.LogError($"[StoryViewer] FFmpeg pipe error: {_ffmpegWriteError}");
            FinishRender(1);
            return;
        }

        // Optional visual probe: show official ScenarioMenu or TalkLogWindowDialog on final frames
        if (!string.IsNullOrEmpty(_cfg.debugShowOverlay) && _renderedFrames >= _maxRenderFrames - 5)
        {
            if (_hudControlsRoot != null) _hudControlsRoot.SetActive(true);
            if (_cfg.debugShowOverlay == "menu" && !_menuDrawerOpen)
                ToggleMenuDrawer();
            else if (_cfg.debugShowOverlay == "log" && !_logOpen)
                ToggleLogModal();
        }

        // Update Live2D clipping masks deterministically before rendering the frame
        RenderLive2DMasksNow();

        // Render camera + ScreenSpaceCamera UI Canvas directly into _recordRT
        Canvas.ForceUpdateCanvases();
        _cam.targetTexture = _recordRT;
        _cam.Render();

        var prev = RenderTexture.active;
        RenderTexture.active = _recordRT;
        _readTex.ReadPixels(new Rect(0, 0, _recordRT.width, _recordRT.height), 0, 0, false);
        RenderTexture.active = prev;

        byte[] raw = _readTex.GetRawTextureData();
        byte[] copy = new byte[raw.Length];
        Buffer.BlockCopy(raw, 0, copy, 0, raw.Length);
        _ffmpegQueue.Add(copy);

        _renderedFrames++;
        if (_renderedFrames % 60 == 0)
        {
            Debug.Log($"[StoryViewer] RENDER frame={_renderedFrames} time={_storyTimeSec:F1}s snippet={_snippetCursor}/{(_scenario?.Snippets?.Length ?? 0)}");
        }

        if (_storyFinished || _renderedFrames >= _maxRenderFrames)
        {
            FinishRender(0);
        }
    }

    private void FfmpegWriterLoop()
    {
        try
        {
            foreach (var buf in _ffmpegQueue.GetConsumingEnumerable())
            {
                _ffmpegIn.Write(buf, 0, buf.Length);
            }
            _ffmpegIn.Flush();
        }
        catch (Exception ex)
        {
            _ffmpegWriteError = ex;
        }
    }

    private void FinishRender(int exitCode)
    {
        if (_renderFinished) return;
        _renderFinished = true;

        // Close any open BGM timeline span
        if (_activeBgmEvent != null && _activeBgmEvent.endSec <= 0.001)
            _activeBgmEvent.endSec = _storyTimeSec;

        WriteAudioTimelineManifest();
        StopRenderResources();

        Debug.Log($"[StoryViewer] RENDER COMPLETE frames={_renderedFrames} duration={_storyTimeSec:F2}s audioEvents={_audioEvents.Count} exitCode={exitCode}");
        QuitWithCode(exitCode);
    }

    private void WriteAudioTimelineManifest()
    {
        if (string.IsNullOrEmpty(_cfg.audioEventsJsonPath)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_cfg.audioEventsJsonPath)));
            var manifest = new AudioTimelineManifest
            {
                scenarioId = _cfg.scenarioId,
                durationSec = _storyTimeSec,
                events = _audioEvents.ToArray(),
            };
            File.WriteAllText(_cfg.audioEventsJsonPath, JsonUtility.ToJson(manifest, true));
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[StoryViewer] Failed to write audio events JSON: {ex.Message}");
        }
    }

    private void StopRenderResources()
    {
        try { _ffmpegQueue?.CompleteAdding(); } catch { }
        try { _ffmpegWriterThread?.Join(15000); } catch { }
        try { _ffmpegIn?.Close(); } catch { }
        if (_ffmpeg != null)
        {
            try
            {
                if (!_ffmpeg.HasExited) _ffmpeg.WaitForExit(15000);
            }
            catch { }
            try { _ffmpeg.Dispose(); } catch { }
            _ffmpeg = null;
        }
        if (_cam != null && _cam.targetTexture == _recordRT)
            _cam.targetTexture = null;
        if (_recordRT != null) { _recordRT.Release(); Destroy(_recordRT); _recordRT = null; }
        if (_readTex != null) { Destroy(_readTex); _readTex = null; }
        if (_renderEndHook != null) { Destroy(_renderEndHook.gameObject); _renderEndHook = null; }
    }
}
