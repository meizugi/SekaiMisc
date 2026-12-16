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
    private void BindAllTimelines(MvPlayerContext ctx)
    {
        int totalBound = 0;
        int totalFallback = 0;
        int totalUnbound = 0;
        foreach (var dir in ctx.directors)
        {
            var tl = dir.playableAsset as TimelineAsset;
            if (tl == null) continue;
            bool isEffectDir = dir.name.StartsWith("Effect", StringComparison.OrdinalIgnoreCase);
            foreach (var output in tl.outputs)
            {
                if (ctx.bindings.TryGetValue(output.streamName, out var target) && target != null)
                {
                    bool isFallback = !isEffectDir && target == ctx.timelineFallbackRoot;
                    UnityEngine.Object resolved = ResolveBindingTarget(target, output.outputTargetType);
                    dir.SetGenericBinding(output.sourceObject, resolved);
                    totalBound++;
                    if (isFallback)
                    {
                        totalFallback++;
                        if (_loggedUnbound.Add(ctx.mvId + ":" + output.streamName))
                            Debug.Log($"[MvViewer] Fallback-bound track ({ctx.mvId}): '{output.streamName}' ({output.outputTargetType?.Name ?? "Object"}) in {dir.name}");
                    }
                }
                else
                {
                    totalUnbound++;
                    if (_loggedUnbound.Add(ctx.mvId + ":" + output.streamName))
                        Debug.LogWarning($"[MvViewer] Unbound track ({ctx.mvId}): '{output.streamName}' in {dir.name}");
                }
            }
            dir.time = 0.0;
            dir.Evaluate();
        }
        Debug.Log($"[MvViewer] SETUP Bound {totalBound} tracks across {ctx.directors.Count} timelines for {ctx.mvId} (fallback={totalFallback}, unbound={totalUnbound})");
    }

    private static UnityEngine.Object ResolveBindingTarget(UnityEngine.Object target, Type requiredType)
    {
        if (target == null || requiredType == null || requiredType.IsInstanceOfType(target))
            return target;

        if (target is GameObject go)
        {
            if (typeof(Component).IsAssignableFrom(requiredType))
            {
                var comp = go.GetComponent(requiredType);
                if (comp != null) return comp;
            }
        }
        else if (target is Component comp)
        {
            if (requiredType == typeof(GameObject))
                return comp.gameObject;
            if (typeof(Component).IsAssignableFrom(requiredType))
            {
                var other = comp.GetComponent(requiredType);
                if (other != null) return other;
            }
        }
        return target;
    }

    private void SetupAudio()
    {
        if (string.IsNullOrEmpty(_cfg.audioWavPath) || !File.Exists(_cfg.audioWavPath))
            return;

        _audioClip = WavLoader.LoadClip(_cfg.audioWavPath);
        if (_audioClip == null) return;

        double diff = _audioClip.length - _timelineDuration;
        _audioOffsetSec = (_cfg.fillerSec > 0.5f && Math.Abs(diff - _cfg.fillerSec) < 2.5) ? _cfg.fillerSec : 0.0;
        double audioTimelineEnd = _audioClip.length - _audioOffsetSec;
        if (audioTimelineEnd > 10.0 && _timelineDuration > audioTimelineEnd + 1.5)
        {
            _timelineDuration = audioTimelineEnd + 0.5;
        }
        Debug.Log($"[MvViewer] TIMING start={DefaultStartSec():F2}s ({_autoStartReason}) end={_timelineDuration:F2}s audioLen={_audioClip.length:F2}s audioOffset={_audioOffsetSec:F2}s filler={_cfg.fillerSec:F2}s");

        _audioSource = _root.AddComponent<AudioSource>();
        _audioSource.clip = _audioClip;
        _audioSource.playOnAwake = false;
        _audioSource.loop = false;
        _audioSource.spatialBlend = 0f;
        _audioSource.mute = _cfg.muteAudio;
    }

    private bool IsPostEffectOpaqueFade(PostEffectV2 pe)
    {
        if (pe == null) return false;
        try
        {
            float f1 = _peFadeOutField != null ? (float)_peFadeOutField.GetValue(pe) : 0.5f;
            float f2 = _peFadeOutLerpField != null ? (float)_peFadeOutLerpField.GetValue(pe) : 0.5f;
            float f3 = _peFadeOutBeforePropField != null ? (float)_peFadeOutBeforePropField.GetValue(pe) : 0.5f;
            float f4 = _peFadeOutBeforePropLerpField != null ? (float)_peFadeOutBeforePropLerpField.GetValue(pe) : 0.5f;
            return Mathf.Abs(f1 * 2f - 1f) >= 0.96f
                || Mathf.Abs(f2 * 2f - 1f) >= 0.96f
                || Mathf.Abs(f3 * 2f - 1f) >= 0.96f
                || Mathf.Abs(f4 * 2f - 1f) >= 0.96f;
        }
        catch
        {
            return false;
        }
    }

    private double DetectFirstAudioSoundTimelineSec()
    {
        if (_audioClip == null || _audioClip.samples <= 0 || _audioClip.frequency <= 0)
            return -1.0;

        int freq = _audioClip.frequency;
        int ch = Math.Max(1, _audioClip.channels);
        double maxScanSec = Math.Min(22.0, Math.Max(0.0, _audioClip.length - 2.0));
        int totalFrames = Math.Min(_audioClip.samples, (int)(maxScanSec * freq));
        if (totalFrames <= 0) return -1.0;

        int winFrames = Math.Max(1, freq / 50); // 20ms RMS window
        int bufFrames = Math.Min(totalFrames, freq * 2);
        float[] buf = new float[bufFrames * ch];
        int offset = 0;

        while (offset < totalFrames)
        {
            int count = Math.Min(bufFrames, totalFrames - offset);
            if (buf.Length != count * ch) buf = new float[count * ch];
            if (!_audioClip.GetData(buf, offset)) break;

            for (int f = 0; f < count; f += winFrames)
            {
                int endF = Math.Min(count, f + winFrames);
                double sumSq = 0.0;
                int n = 0;
                for (int i = f; i < endF; i++)
                {
                    int baseIdx = i * ch;
                    for (int c = 0; c < ch; c++)
                    {
                        float s = buf[baseIdx + c];
                        sumSq += s * s;
                        n++;
                    }
                }
                double rms = n > 0 ? Math.Sqrt(sumSq / n) : 0.0;
                if (rms > 0.008)
                {
                    double audioSec = (offset + f) / (double)freq;
                    return Math.Max(0.0, audioSec - _audioOffsetSec);
                }
            }
            offset += count;
        }
        return -1.0;
    }

    private double DetectAutoIntroStartSec()
    {
        double maxProbe = Math.Min(Math.Max(_cfg.fillerSec + 4.0, 12.0), Math.Max(0.0, _timelineDuration - 5.0));
        if (maxProbe <= 0.5)
        {
            _autoStartReason = "too_short";
            return 0.0;
        }

        // Signal 1: Exact first non-silent audio onset from decoded PCM WAV (eliminates long silent pauses!)
        double audioOnset = DetectFirstAudioSoundTimelineSec();

        // Signal 2: Fine-grained (0.05s) CameraTimeline PostEffectV2 fade-out lift probe
        double fadeLift = -1.0;
        if (_mainPlayer != null && _mainPlayer.postEffect != null && _peFadeOutField != null)
        {
            PlayableDirector camDir = null;
            for (int i = 0; i < _mainPlayer.directors.Count; i++)
            {
                var d = _mainPlayer.directors[i];
                if (d != null && d.name.IndexOf("Camera", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    camDir = d;
                    break;
                }
            }
            if (camDir != null && camDir.playableAsset != null)
            {
                camDir.time = 0.0;
                camDir.Evaluate();
                bool startsOpaque = IsPostEffectOpaqueFade(_mainPlayer.postEffect);
                if (startsOpaque)
                {
                    for (double probe = 0.05; probe <= maxProbe + 0.01; probe += 0.05)
                    {
                        camDir.time = probe;
                        camDir.Evaluate();
                        if (!IsPostEffectOpaqueFade(_mainPlayer.postEffect))
                        {
                            fadeLift = Math.Max(0.0, probe - 0.05);
                            break;
                        }
                    }
                }
                _mainPlayer.postEffect.Reset();
                camDir.time = 0.0;
                camDir.Evaluate();
            }
        }

        // Combine audio onset and visual fade lift:
        // - Never start during solid black fade (fadeLift).
        // - Give a crisp 0.35s lead-in before first audio beat, or up to 1.0s if visuals open just before audio.
        if (audioOnset >= 0.6)
        {
            double target = Math.Max(0.0, audioOnset - 0.35);
            if (fadeLift >= 0.0)
            {
                if (fadeLift > target)
                {
                    // Fade lifts after target (e.g. black intro) -> start right as fade lifts (but never clip music)
                    target = Math.Min(fadeLift, Math.Max(0.0, audioOnset - 0.10));
                }
                else if (audioOnset - fadeLift <= 1.25)
                {
                    // Visuals open right before music -> keep clean fade-in
                    target = fadeLift;
                }
            }
            _autoStartReason = fadeLift >= 0.0 ? $"audio({audioOnset:F2}s)+fade({fadeLift:F2}s)" : $"audio_rms({audioOnset:F2}s)";
            return target;
        }

        if (fadeLift >= 0.25)
        {
            _autoStartReason = $"auto_fade({fadeLift:F2}s)";
            return fadeLift;
        }

        // Signal 3: Earliest Light / MainCamera clip start if audio unavailable
        if (_mainPlayer != null)
        {
            double minLight = double.MaxValue;
            double minMainCam = double.MaxValue;
            for (int i = 0; i < _mainPlayer.directors.Count; i++)
            {
                var d = _mainPlayer.directors[i];
                var tl = d != null ? d.playableAsset as TimelineAsset : null;
                if (tl == null) continue;
                bool isLight = d.name.IndexOf("Light", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isCam = d.name.IndexOf("Camera", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!isLight && !isCam) continue;
                foreach (var tr in tl.GetOutputTracks())
                {
                    if (tr == null) continue;
                    bool trackIsMainCam = isCam && string.Equals(tr.name, "MainCamera", StringComparison.OrdinalIgnoreCase);
                    if (!isLight && !trackIsMainCam) continue;
                    foreach (var clip in tr.GetClips())
                    {
                        if (clip == null || clip.duration <= 0.0) continue;
                        if (isLight && clip.start < minLight) minLight = clip.start;
                        if (trackIsMainCam && clip.start < minMainCam) minMainCam = clip.start;
                    }
                }
            }
            if (minLight < double.MaxValue && minLight >= 0.5 && minLight < maxProbe)
            {
                double startPick = (minMainCam < minLight && minMainCam >= 0.5) ? minMainCam : minLight;
                _autoStartReason = "auto_clips";
                return startPick;
            }
        }

        _autoStartReason = "no_preroll";
        return 0.0;
    }

    private double DefaultStartSec()
    {
        if (_cfg.startSec > 0.01f)
        {
            _autoStartReason = "explicit";
            return Math.Max(0.0, Math.Min(_timelineDuration - 1.0, _cfg.startSec));
        }
        if (!_cfg.trimSilentIntro)
        {
            _autoStartReason = "raw_0s";
            return 0.0;
        }
        if (_autoStartSec < 0.0)
            _autoStartSec = DetectAutoIntroStartSec();
        return _autoStartSec;
    }

    private void StartAudioAt(double timelineSec)
    {
        if (_audioSource == null || _audioClip == null) return;
        double aTime = timelineSec + _audioOffsetSec;
        if (aTime >= 0.0 && aTime < _audioClip.length - 0.05)
        {
            int targetSample = Mathf.Clamp((int)Math.Round(aTime * _audioClip.frequency), 0, Math.Max(0, _audioClip.samples - 1));
            if (!_paused && !_renderMode)
            {
                if (!_audioSource.isPlaying)
                    _audioSource.Play();
                _audioSource.timeSamples = targetSample;
            }
            else
            {
                _audioSource.timeSamples = targetSample;
            }
        }
        else
        {
            _audioSource.Stop();
        }
    }

    private void Update()
    {
        if (!_ready || _renderMode) return;

        _fpsSmooth = Mathf.Lerp(_fpsSmooth, 1f / Math.Max(0.0001f, Time.unscaledDeltaTime), 0.1f);

        if (Input.GetKeyDown(KeyCode.Space)) TogglePause();
        if (Input.GetKeyDown(KeyCode.H)) _showHud = !_showHud;
        if (Input.GetKeyDown(KeyCode.M))
        {
            _cfg.muteAudio = !_cfg.muteAudio;
            if (_audioSource != null) _audioSource.mute = _cfg.muteAudio;
        }
        if (Input.GetKeyDown(KeyCode.R)) SeekTo(DefaultStartSec());
        if (Input.GetKeyDown(KeyCode.LeftArrow)) SeekTo(_currentTime - 5.0);
        if (Input.GetKeyDown(KeyCode.RightArrow)) SeekTo(_currentTime + 5.0);
#if !UNITY_EDITOR
        if (Input.GetKeyDown(KeyCode.Escape)) Application.Quit(0);
#endif

        if (!_paused)
        {
            double dt = Math.Min(0.1, Math.Max(0.0, (double)Time.unscaledDeltaTime));
            _currentTime += dt;

            if (_audioSource != null && _audioSource.isPlaying && _audioClip != null && _audioClip.frequency > 0)
            {
                double audioTime = ((double)_audioSource.timeSamples / _audioClip.frequency) - _audioOffsetSec;
                double drift = audioTime - _currentTime;
                if (Math.Abs(drift) > 0.12)
                {
                    _currentTime = Math.Max(0.0, audioTime);
                }
                else if (Math.Abs(drift) > 0.025)
                {
                    // Gentle monotonic PLL correction outside a single WASAPI DSP buffer block (~21ms).
                    double corr = drift * Math.Min(1.0, dt * 4.0);
                    _currentTime = Math.Max(0.0, _currentTime + Math.Max(corr, -dt * 0.25));
                }
            }

            if (_currentTime >= _timelineDuration)
            {
                _currentTime = DefaultStartSec();
                StartAudioAt(_currentTime);
            }
        }
    }

    private void LateUpdate()
    {
        if (!_ready) return;

        if (_renderMode)
        {
            StepRenderEvaluate();
            return;
        }

        EvaluateAll(_currentTime);
        SyncActiveCameraPostEffect();
    }

    internal void OnLateRenderTick()
    {
        if (!_ready || !_renderMode) return;
        StepRenderCapture();
    }

    private void ActivatePlayer(MvPlayerContext next)
    {
        for (int i = 0; i < _players.Count; i++)
        {
            var p = _players[i];
            if (p != null && p != next)
                p.SetVisualActive(false);
        }
        if (next != null)
        {
            next.SetVisualActive(true);
            RenderConfig.lookAtTargetCamera = next.cam;
            if (_renderMode && _recorder != null && _recorder.RenderTarget != null && next.cam != null)
                next.cam.targetTexture = _recorder.RenderTarget;

            try
            {
                if (PlanarReflectionPass.Instance != null)
                {
                    PlanarReflectionPass.Instance.EnablePlanarReflection = next.enablePlanarReflection;
                    PlanarReflectionPass.Instance.SetShaderEnableKeyword(next.enablePlanarReflection);
                    if (next.enablePlanarReflection)
                        PlanarReflectionPass.Instance.EnableObjectTransparentSorting = next.enablePlanarReflectionSorting;
                }
            }
            catch { }

            try
            {
                if (EffectDistortionManager.Instance != null)
                    EffectDistortionManager.Instance.EnableUseEffectDistortion = next.enableEffectDistortion;
            }
            catch { }

            try
            {
                int slotCnt = next.slots != null ? next.slots.Length : 0;
                SekaiCharacterReflectionOffSettings.SetMemberNum(slotCnt);
                SekaiCharacterReflectionOffSettings.ClearCharacterReflection();
            }
            catch { }

            try { SekaiMusicItemSettings.ClearTransparentMusicItem(); } catch { }
            try
            {
                SekaiGlobalFlipBookProjector.SetFlipBookActive(next.enableWaterCaustics);
                if (next.enableWaterCaustics && next.waterCaustics != null)
                    next.waterCaustics.Setup();
            }
            catch { }
        }
        _activePlayer = next;
    }

    private CutInSegment FindActiveCutInSegment(double t)
    {
        CutInSegment hit = null;
        double latestStart = double.MinValue;
        for (int i = 0; i < _cutInSegments.Count; i++)
        {
            var seg = _cutInSegments[i];
            if (t >= seg.start && t <= seg.end && seg.start >= latestStart)
            {
                latestStart = seg.start;
                hit = seg;
            }
        }
        return hit;
    }

    private void UpdateCutInTransition(double t)
    {
        _cutInTransAlpha = 0f;
        _cutInTransColor = Color.white;
        for (int i = 0; i < _cutInSegments.Count; i++)
        {
            var seg = _cutInSegments[i];
            float a = 0f;
            Color col = Color.white;

            if (seg.entryIn > 0f && t >= seg.start - seg.entryIn && t < seg.start)
            {
                a = Mathf.Clamp01((float)((t - (seg.start - seg.entryIn)) / seg.entryIn));
                col = seg.entryColor;
            }
            else if (seg.entryOut > 0f && t >= seg.start && t <= seg.start + seg.entryOut)
            {
                a = Mathf.Clamp01((float)(1.0 - (t - seg.start) / seg.entryOut));
                col = seg.entryColor;
            }

            if (seg.exitIn > 0f && t >= seg.end - seg.exitIn && t <= seg.end)
            {
                float ea = Mathf.Clamp01((float)((t - (seg.end - seg.exitIn)) / seg.exitIn));
                if (ea > a)
                {
                    a = ea;
                    col = seg.exitColor;
                }
            }
            else if (seg.exitOut > 0f && t > seg.end && t <= seg.end + seg.exitOut)
            {
                float ea = Mathf.Clamp01((float)(1.0 - (t - seg.end) / seg.exitOut));
                if (ea > a)
                {
                    a = ea;
                    col = seg.exitColor;
                }
            }

            if (a > _cutInTransAlpha)
            {
                _cutInTransAlpha = a;
                _cutInTransColor = col;
            }
        }
    }

    private void EvaluateAll(double t)
    {
        CutInSegment activeSeg = _cutInSegments.Count > 0 ? FindActiveCutInSegment(t) : null;
        MvPlayerContext targetPlayer = activeSeg != null && activeSeg.player != null ? activeSeg.player : _mainPlayer;

        if (targetPlayer != _activePlayer)
        {
            ActivatePlayer(targetPlayer);
        }
        UpdateCutInTransition(t);

        if (_activePlayer != null)
        {
            _activePlayer.isWarming = false;
            EvaluatePlayerContext(_activePlayer, t, isOffscreen: false);
        }

        // Off-screen SpringBone simulation 2.0s ahead of Cut-In entry/exit (matching CutInClip.OFF_SCREEN_SIMULATE_DURATION)
        if (_cutInSegments.Count > 0)
        {
            for (int i = 0; i < _cutInSegments.Count; i++)
            {
                var seg = _cutInSegments[i];
                if (seg.player == null || seg.player == _activePlayer) continue;
                bool shouldWarm = t >= seg.start - 2.0 && t < seg.start;
                if (shouldWarm)
                {
                    if (!seg.player.isWarming)
                    {
                        seg.player.isWarming = true;
                        seg.player.SetVisualActive(false, suppressing: true);
                        for (int c = 0; c < seg.player.characters.Count; c++)
                        {
                            if (seg.player.characters[c] != null)
                            {
                                try { seg.player.characters[c].CalmDownSpringBone(); } catch { }
                            }
                        }
                    }
                    EvaluatePlayerContext(seg.player, t, isOffscreen: true);
                }
                else
                {
                    seg.player.isWarming = false;
                }
            }

            if (_activePlayer != _mainPlayer && activeSeg != null)
            {
                bool shouldWarmMain = t >= activeSeg.end - 2.0 && t <= activeSeg.end;
                if (shouldWarmMain)
                {
                    if (!_mainPlayer.isWarming)
                    {
                        _mainPlayer.isWarming = true;
                        _mainPlayer.SetVisualActive(false, suppressing: true);
                        for (int c = 0; c < _mainPlayer.characters.Count; c++)
                        {
                            if (_mainPlayer.characters[c] != null)
                            {
                                try { _mainPlayer.characters[c].CalmDownSpringBone(); } catch { }
                            }
                        }
                    }
                    EvaluatePlayerContext(_mainPlayer, t, isOffscreen: true);
                }
                else
                {
                    _mainPlayer.isWarming = false;
                }
            }
            else if (_mainPlayer == _activePlayer)
            {
                _mainPlayer.isWarming = false;
            }
        }
    }

    private void EvaluatePlayerContext(MvPlayerContext ctx, double t, bool isOffscreen)
    {
        for (int i = 0; i < ctx.directors.Count; i++)
        {
            var dir = ctx.directors[i];
            if (dir != null && dir.playableAsset != null)
            {
                dir.time = t;
                dir.Evaluate();
            }
        }

        if (!_cfg.enableDof && ctx.postEffect != null)
        {
            ctx.postEffect.SetFocalLength(0f);
        }

        if (_cfg.enableSpringBones && !_paused)
        {
            for (int i = 0; i < ctx.springManagers.Count; i++)
            {
                var sm = ctx.springManagers[i];
                if (sm != null && (isOffscreen || sm.gameObject.activeInHierarchy))
                {
                    try { sm.UpdateDynamics(); } catch { }
                }
            }
        }

        if (isOffscreen) return;

        for (int i = 0; i < ctx.musicItems.Count; i++)
        {
            var mim = ctx.musicItems[i];
            if (mim != null && mim.gameObject.activeInHierarchy)
            {
                try { _musicItemLateUpdateMethod?.Invoke(mim, null); } catch { }
            }
        }

        for (int i = 0; i < ctx.characters.Count; i++)
        {
            var cm = ctx.characters[i];
            if (cm != null && cm.gameObject.activeInHierarchy)
            {
                try { _charaUpdateMethod?.Invoke(cm, null); } catch { }
            }
        }

        for (int i = 0; i < ctx.hairs.Count; i++)
        {
            var h = ctx.hairs[i];
            if (h != null && h.gameObject.activeInHierarchy)
            {
                try { h.OnUpdate(); } catch { }
            }
        }
    }

    private void SyncActiveCameraPostEffect()
    {
        var p = _activePlayer;
        if (p == null) return;
        if (_renderMode && _recorder != null && _recorder.RenderTarget != null && p.cam != null && p.cam.targetTexture != _recorder.RenderTarget)
            p.cam.targetTexture = _recorder.RenderTarget;
        if (p.camAdjustment != null) { try { _camAdjLateUpdateMethod?.Invoke(p.camAdjustment, null); } catch { } }
        for (int i = 0; i < p.copyTransforms.Count; i++)
        {
            var ct = p.copyTransforms[i];
            if (ct != null && ct.enabled && ct.gameObject.activeInHierarchy)
            {
                try { _copyTransformLateUpdateMethod?.Invoke(ct, null); } catch { }
            }
        }
        if (_updatableMgrInstanceField != null && _updatableMgrUpdateMethod != null)
        {
            try
            {
                var mgr = _updatableMgrInstanceField.GetValue(null) as UnityEngine.Object;
                if (mgr != null) _updatableMgrUpdateMethod.Invoke(mgr, null);
            }
            catch { }
        }
        if (p.subCam != null)
        {
            try
            {
                var lmm = Sekai.Rendering.Utility.System.SingletonMonoBehaviour<LiveMonitorManager>.Instance;
                if (lmm != null)
                {
                    lmm.SetTime((float)(_renderMode ? _pendingRenderTime : _currentTime));
                    bool needSub = lmm.IsRequestSubCameraRendering() || lmm.isForceUseAnotherCutSubCamera;
                    if (p.subCam.gameObject.activeSelf != needSub)
                        p.subCam.gameObject.SetActive(needSub);
                    if (_renderMode && needSub && p.subCam.gameObject.activeInHierarchy)
                    {
                        if (p.subCamAdjustment != null) { try { _camAdjLateUpdateMethod?.Invoke(p.subCamAdjustment, null); } catch { } }
                        try { _subCamLateUpdateMethod?.Invoke(p.subCam, null); } catch { }
                        if (p.subCam.CurrentCamera != null && p.subCam.CurrentCamera.targetTexture != null)
                            p.subCam.CurrentCamera.Render();
                    }
                    lmm.Refresh();
                }
            }
            catch { }
        }
        if (p.enableWaterCaustics && p.waterCaustics != null)
        {
            try
            {
                SekaiGlobalFlipBookProjector.SetTime((float)(_renderMode ? _pendingRenderTime : _currentTime));
                p.waterCaustics.Setup();
            }
            catch { }
        }
        if (p.postEffect != null)
        {
            if (!_cfg.enableDof)
                p.postEffect.SetFocalLength(0f);
            try { _postEffectLateUpdateMethod?.Invoke(p.postEffect, null); } catch { }
            if (_cfg.enableDof)
            {
                try { _applySekaiDofMethod?.Invoke(p.postEffect, null); } catch { }
            }
            else
            {
                Shader.SetGlobalVector(ShaderPropertyID.CoCParams, Vector4.zero);
            }
        }
        if (p.meshFlare != null)
        {
            try { _meshFlareUpdateMethod?.Invoke(p.meshFlare, null); } catch { }
        }
    }

    private void TogglePause()
    {
        _paused = !_paused;
        if (_audioSource != null)
        {
            if (_paused) _audioSource.Pause();
            else StartAudioAt(_currentTime);
        }
    }

    private void SeekTo(double newTime)
    {
        _currentTime = Math.Max(0.0, Math.Min(_timelineDuration - 0.01, newTime));
        EvaluateAll(_currentTime);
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
        if (!_paused) StartAudioAt(_currentTime);
        else if (_audioSource != null && _audioClip != null)
        {
            double aTime = _currentTime + _audioOffsetSec;
            if (aTime >= 0.0 && aTime < _audioClip.length - 0.05)
                _audioSource.timeSamples = Mathf.Clamp((int)Math.Round(aTime * _audioClip.frequency), 0, Math.Max(0, _audioClip.samples - 1));
        }
    }
}
