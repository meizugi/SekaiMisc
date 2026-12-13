using System;
using System.IO;
using UnityEngine;
using Debug = UnityEngine.Debug;

public partial class StoryViewer
{
    private FfmpegPipeRecorder _recorder;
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

        _recorder = new FfmpegPipeRecorder();
        _recorder.AllocateTargets(w, h, fps);
        _cam.targetTexture = _recorder.RenderTarget;
        // Manual _cam.Render() runs in OnLateRenderTick; disabling automatic render avoids 2x GPU work per frame!
        _cam.enabled = false;
        UpdateQuadToFrustum(_bgPrimaryGo.transform, _camCurrentOrtho);
        UpdateQuadToFrustum(_bgFadeGo.transform, _camCurrentOrtho);

        // Hide interactive Live HUD buttons during MP4 export
        if (_hudControlsRoot != null) _hudControlsRoot.SetActive(false);

        string outPath = _cfg.outputMp4Path;
        if (string.IsNullOrEmpty(outPath))
            throw new InvalidOperationException("outputMp4Path is required for render mode.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)));

        string args = FfmpegPipeRecorder.BuildArgs(w, h, fps, crf, outPath, ffmpegExe: _cfg.ffmpegPath, useNv12: _recorder.UsingNv12);
        Debug.Log($"[StoryViewer] SETUP Starting FFmpeg ({w}x{h} @ {fps}fps, crf={crf}, encoder={_recorder.ActiveEncoder}, nv12={_recorder.UsingNv12}, async={_recorder.UsingAsyncReadback}): {outPath}");
        _recorder.StartProcess(_cfg.ffmpegPath, args, "StoryFfmpegWriter");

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

        if (_recorder == null || _recorder.HasError)
        {
            Debug.LogError($"[StoryViewer] FFmpeg pipe error: {_recorder?.WriteError}");
            FinishRender(1);
            return;
        }

        // Update Live2D clipping masks and render each visible actor to its offscreen RenderTexture
        RenderLive2DMasksNow();
        RenderLive2DActorsToTextures();
        UpdateBackgroundBlurTexture();

        // Render camera + ScreenSpaceCamera UI Canvas directly into the recorder RenderTarget
        Canvas.ForceUpdateCanvases();
        _cam.targetTexture = _recorder.RenderTarget;
        _cam.Render();
        if (!_recorder.CaptureRenderTarget())
        {
            FinishRender(1);
            return;
        }

        _renderedFrames++;
        if (_renderedFrames % 10 == 0 || _storyFinished || _renderedFrames >= _maxRenderFrames)
        {
            int totSnips = _scenario?.Snippets?.Length ?? 0;
            Debug.Log(string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "[StoryViewer] PROGRESS frame={0} time={1:F2}s snippet={2}/{3}",
                _renderedFrames, _storyTimeSec, _snippetCursor, totSnips
            ));
        }

        if (_storyFinished || _renderedFrames >= _maxRenderFrames)
        {
            FinishRender(0);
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
        if (_recorder != null)
        {
            if (_cam != null)
            {
                if (_cam.targetTexture == _recorder.RenderTarget)
                    _cam.targetTexture = null;
                _cam.enabled = true;
            }
            _recorder.StopAndDispose("StoryViewer");
            _recorder = null;
        }
        if (_renderEndHook != null)
        {
            Destroy(_renderEndHook.gameObject);
            _renderEndHook = null;
        }
    }
}
