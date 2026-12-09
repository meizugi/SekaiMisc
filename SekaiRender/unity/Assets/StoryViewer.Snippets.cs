using System;
using System.Collections.Generic;
using System.IO;
using Sekai;
using UnityEngine;
using Debug = UnityEngine.Debug;

public partial class StoryViewer
{
    private enum AmbientMode
    {
        Normal,
        Evening,
        Night,
        Flashback,
        Sepia
    }

    private ScenarioSceneData _scenario;
    private int _snippetCursor;
    private bool _waitingForTalkAdvance;
    private bool _waitingForTimer;
    private float _waitTimer;
    private float _pendingSnippetDelay;
    private bool _skipping;
    private float _endHoldTimer = -1f;

    // Talk & typewriter state
    private string _currentSpeaker = "";
    private string _currentBodyFull = "";
    private float _typewriterChars;
    private bool _typewriterDone = true;
    private float _talkElapsed;
    private float _talkAutoMinDuration;
    private bool _closeWindowAfterTalk;
    private ScenarioSnippetTalk.LipSyncMode _currentLipSyncMode = ScenarioSnippetTalk.LipSyncMode.Voice;
    private int _talkIndexCounter;
    private int _totalTalkCount;
    private readonly List<string> _talkLogEntries = new List<string>();

    // Screen fade & ambient / shake effects
    private Color _fadeColor = Color.black;
    private float _fadeAlpha = 1f;
    private float _fadeTargetAlpha = 0f;
    private float _fadeSpeed = 2.5f;
    private AmbientMode _ambientMode = AmbientMode.Normal;
    private float _screenShakeTimer;
    private float _screenShakeAmp = 0.08f;
    private float _windowShakeTimer;
    private float _telopTimer;
    private float _telopDuration = 2.6f;

    private void InitializeScenario()
    {
        _scenario = FindScenarioAsset();
        if (_scenario == null)
            throw new InvalidOperationException($"No ScenarioSceneData found for scenarioId={_cfg.scenarioId}");

        _totalTalkCount = _scenario.TalkData != null ? _scenario.TalkData.Length : 0;
        _layoutMode = _scenario.FirstCharacterLayoutMode;
        Debug.Log($"[StoryViewer] Loaded ScenarioSceneData id={_scenario.ScenarioId} snippets={(_scenario.Snippets?.Length ?? 0)} talks={_totalTalkCount} layouts={(_scenario.LayoutData?.Length ?? 0)} effects={(_scenario.SpecialEffectData?.Length ?? 0)} sounds={(_scenario.SoundData?.Length ?? 0)}");

        // Pre-warm all appearing Live2D characters (kept hidden until Apper / FirstLayout)
        if (_scenario.AppearCharacters != null)
        {
            foreach (var ac in _scenario.AppearCharacters)
            {
                if (!string.IsNullOrEmpty(ac.CostumeType))
                    GetOrCreateActor(ac.Character2dId, ac.CostumeType);
            }
        }

        // Initial background
        if (!string.IsNullOrEmpty(_scenario.FirstBackground))
            SetBackgroundByName(_scenario.FirstBackground, 0f);

        // Initial BGM
        if (!string.IsNullOrEmpty(_scenario.FirstBgm) && _scenario.FirstBgm != "bgm00000")
            PlayBgm(_scenario.FirstBgm, 1.0f, 0.5f);

        // Initial layout characters (if any)
        if (_scenario.FirstLayout != null)
        {
            foreach (var fl in _scenario.FirstLayout)
            {
                if (fl == null) continue;
                var actor = GetOrCreateActor(fl.Character2dId, fl.CostumeType);
                if (actor == null) continue;
                actor.CurrentSide = fl.PositionSide;
                actor.OffsetX = fl.OffsetX;
                Vector3 pos = SideToWorldPosition(fl.PositionSide, fl.OffsetX, 4f);
                actor.PosStart = actor.PosCurrent = actor.PosTarget = pos;
                actor.ScaleCurrent = actor.ScaleTarget = CurrentModeActorScale();
                actor.MoveElapsed = actor.MoveDuration = 0.001f;
                actor.Visible = true;
                actor.Alpha = actor.TargetAlpha = 1f;
                actor.Root.SetActive(true);
                PlayActorMotion(actor, fl.MotionName, fl.FacialName);
            }
        }

        // Fade in cleanly from black on episode start
        _fadeColor = Color.black;
        _fadeAlpha = 1f;
        _fadeTargetAlpha = 0f;
        _fadeSpeed = 1.6f;

        _snippetCursor = 0;
        _storyFinished = false;
        _storyTimeSec = 0.0;
        SetDialogueVisible(false);
        UpdateHudLabels();
    }

    private ScenarioSceneData FindScenarioAsset()
    {
        ScenarioSceneData fallback = null;
        foreach (var ab in _loadedBundles)
        {
            if (ab == null) continue;
            var list = ab.LoadAllAssets<ScenarioSceneData>();
            if (list == null || list.Length == 0) continue;
            foreach (var s in list)
            {
                if (s == null) continue;
                if (fallback == null) fallback = s;
                if (!string.IsNullOrEmpty(_cfg.scenarioId) &&
                    (string.Equals(s.ScenarioId, _cfg.scenarioId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(s.name, _cfg.scenarioId, StringComparison.OrdinalIgnoreCase)))
                {
                    return s;
                }
            }
        }
        return fallback;
    }

    private void StepStory(float dt)
    {
        if (dt <= 0f) return;
        _storyTimeSec += dt;

        // Track active voice playback time deterministically
        if (!string.IsNullOrEmpty(_activeVoiceKey))
        {
            _activeVoiceElapsed += dt;
            if (_activeVoiceElapsed >= _activeVoiceDuration + 0.05f)
                _activeVoiceKey = null;
        }

        // Smooth BGM volume & fade
        if (_bgmSource != null)
        {
            _bgmCurrentVolume = Mathf.MoveTowards(_bgmCurrentVolume, _bgmTargetVolume, _bgmFadeSpeed * dt);
            _bgmSource.volume = (_muted || _cfg.muteBgm) ? 0f : (_bgmCurrentVolume * _bgmBaseVolume);
        }
        if (_voiceSource != null)
            _voiceSource.volume = (_muted || _cfg.muteVoices) ? 0f : 1f;
        if (_seSource != null)
            _seSource.volume = _muted ? 0f : 0.85f;

        // Crossfade backgrounds
        if (_bgFadeAlpha > 0f)
        {
            _bgFadeAlpha = Mathf.Max(0f, _bgFadeAlpha - _bgFadeSpeed * dt);
            var c = _bgFadeMat.color;
            c.a = _bgFadeAlpha;
            _bgFadeMat.color = c;
            if (_bgFadeAlpha <= 0.001f)
                _bgFadeGo.SetActive(false);
        }

        // Screen fade overlay
        if (Mathf.Abs(_fadeAlpha - _fadeTargetAlpha) > 0.001f)
            _fadeAlpha = Mathf.MoveTowards(_fadeAlpha, _fadeTargetAlpha, _fadeSpeed * dt);
        UpdateFadeVisual();

        // Camera zoom / pan + screen shake
        _camCurrentOrtho = Mathf.Lerp(_camCurrentOrtho, _camTargetOrtho, Mathf.Min(1f, dt * _camLerpSpeed));
        _camPanCurrent = Vector2.Lerp(_camPanCurrent, _camPanTarget, Mathf.Min(1f, dt * _camLerpSpeed));
        Vector3 camShake = Vector3.zero;
        if (_screenShakeTimer > 0f)
        {
            _screenShakeTimer = Mathf.Max(0f, _screenShakeTimer - dt);
            float decay = Mathf.Clamp01(_screenShakeTimer * 2.5f);
            camShake = new Vector3(
                Mathf.Sin((float)_storyTimeSec * 55f) * _screenShakeAmp * decay,
                Mathf.Cos((float)_storyTimeSec * 47f) * _screenShakeAmp * 0.7f * decay,
                0f
            );
        }
        if (_cam != null)
        {
            _cam.orthographicSize = _camCurrentOrtho;
            _cam.transform.position = _camBasePos + new Vector3(_camPanCurrent.x, _camPanCurrent.y, 0f) + camShake;
        }

        // Telop banner timer
        if (_telopTimer > 0f)
        {
            _telopTimer = Mathf.Max(0f, _telopTimer - dt);
            UpdateTelopVisual();
        }

        // Window shake
        if (_windowShakeTimer > 0f)
        {
            _windowShakeTimer = Mathf.Max(0f, _windowShakeTimer - dt);
            UpdateWindowShakeVisual();
        }

        // Typewriter reveal & auto-advance during Talk snippets
        if (_waitingForTalkAdvance)
        {
            _talkElapsed += dt;
            if (!_typewriterDone)
            {
                float speed = Mathf.Max(15f, _cfg.textSpeed);
                _typewriterChars += speed * dt;
                int show = Mathf.Min(_currentBodyFull.Length, Mathf.FloorToInt(_typewriterChars));
                UpdateDialogueTextDisplay(show);
                if (show >= _currentBodyFull.Length)
                    _typewriterDone = true;
            }

            bool autoActive = _renderMode || _cfg.autoAdvance || _skipping;
            if (autoActive)
            {
                float targetHold = _skipping ? 0.14f : _talkAutoMinDuration;
                if (_typewriterDone && _talkElapsed >= targetHold)
                {
                    AdvanceFromTalk();
                }
            }
        }
        else if (_waitingForTimer)
        {
            _waitTimer -= dt;
            if (_waitTimer <= 0f || _skipping)
                _waitingForTimer = false;
        }
        else if (_pendingSnippetDelay > 0f)
        {
            _pendingSnippetDelay -= dt;
            if (_skipping) _pendingSnippetDelay = 0f;
        }

        // Step snippet queue whenever not blocked
        int safety = 0;
        while (!_storyFinished && !_waitingForTalkAdvance && !_waitingForTimer && _pendingSnippetDelay <= 0f && safety++ < 64)
        {
            StepNextSnippet();
        }

        // Brief fade-out tail after last snippet
        if (_endHoldTimer > 0f)
        {
            _endHoldTimer -= dt;
            if (_endHoldTimer <= 0f)
                _storyFinished = true;
        }

        // Update all Live2D models (PlayableGraph, blinking, breathing, lip-sync, mesh update)
        UpdateAllActors(dt);
        UpdateNextPromptPulse(dt);
    }

    private void StepNextSnippet()
    {
        if (_scenario == null || _scenario.Snippets == null || _snippetCursor >= _scenario.Snippets.Length)
        {
            if (_endHoldTimer < 0f)
            {
                SetDialogueVisible(false);
                _speakingCharIds.Clear();
                _fadeColor = Color.black;
                _fadeTargetAlpha = 1f;
                _fadeSpeed = 1.4f;
                _endHoldTimer = 1.0f;
            }
            return;
        }

        var snip = _scenario.Snippets[_snippetCursor++];
        if (snip == null) return;

        if (snip.Delay > 0.01f && !_skipping)
        {
            // Keep snippet execution clean while respecting scripted delay
            _pendingSnippetDelay = Mathf.Min(snip.Delay, 2.5f);
        }

        bool waitFinished = snip.ProgressBehavior == ScenarioSnippet.ProgressType.WaitFinished;

        switch (snip.Action)
        {
            case ScenarioSnippet.ActionType.Talk:
                ExecuteTalkSnippet(snip.ReferenceIndex);
                break;

            case ScenarioSnippet.ActionType.CharacerLayout:
                ExecuteLayoutSnippet(snip.ReferenceIndex, waitFinished);
                break;

            case ScenarioSnippet.ActionType.CharacterMotion:
                ExecuteMotionSnippet(snip.ReferenceIndex);
                break;

            case ScenarioSnippet.ActionType.CharacterLayoutMode:
                ExecuteLayoutModeSnippet(snip.ReferenceIndex);
                break;

            case ScenarioSnippet.ActionType.SpecialEffect:
                ExecuteSpecialEffectSnippet(snip.ReferenceIndex, waitFinished);
                break;

            case ScenarioSnippet.ActionType.Sound:
                ExecuteSoundSnippet(snip.ReferenceIndex, waitFinished);
                break;

            default:
                break;
        }
    }

    private void ExecuteTalkSnippet(int refIdx)
    {
        if (_scenario.TalkData == null || refIdx < 0 || refIdx >= _scenario.TalkData.Length) return;
        var talk = _scenario.TalkData[refIdx];
        if (talk == null) return;

        _talkIndexCounter++;
        _speakingCharIds.Clear();
        if (talk.TalkCharacters != null)
        {
            foreach (var tc in talk.TalkCharacters)
            {
                if (tc != null && tc.Character2dId > 0)
                    _speakingCharIds.Add(tc.Character2dId);
            }
        }

        // Optional attached effect / sound
        if (talk.RequirePlayEffect)
            ExecuteSpecialEffectSnippet(talk.EffectReferenceIdx, false);
        if (talk.RequirePlaySound)
            ExecuteSoundSnippet(talk.SoundReferenceIdx, false);

        // Trigger talk motions & facial expressions
        if (talk.Motions != null)
        {
            foreach (var tm in talk.Motions)
            {
                if (tm == null) continue;
                var actor = GetOrCreateActor(tm.Character2dId, null);
                if (actor != null)
                    PlayActorMotion(actor, tm.MotionName, tm.FacialName);
            }
        }

        // Trigger voices & measure exact voice duration for lip-sync + auto-advance pacing
        float maxVoiceDur = 0f;
        _activeVoiceKey = null;
        _activeVoiceElapsed = 0f;
        _activeVoiceDuration = 0f;
        if (talk.Voices != null)
        {
            foreach (var tv in talk.Voices)
            {
                if (tv == null || string.IsNullOrEmpty(tv.VoiceId)) continue;
                float dur = PlayVoice(tv.VoiceId, tv.Volume > 0.01f ? tv.Volume : 1.0f);
                if (dur > maxVoiceDur)
                {
                    maxVoiceDur = dur;
                    _activeVoiceKey = tv.VoiceId;
                    _activeVoiceElapsed = 0f;
                    _activeVoiceDuration = dur;
                }
            }
        }

        string speaker = talk.WindowDisplayName ?? "";
        string body = (talk.Body ?? "").Replace("\\n", "\n");
        if (_translations.TryGetValue(refIdx, out var tr))
        {
            if (!string.IsNullOrEmpty(tr.speaker)) speaker = tr.speaker;
            if (!string.IsNullOrEmpty(tr.body)) body = tr.body.Replace("\\n", "\n");
        }

        _currentSpeaker = speaker;
        _currentBodyFull = body;
        _currentLipSyncMode = talk.LipSync;
        _typewriterChars = 0f;
        _typewriterDone = string.IsNullOrEmpty(body);
        _talkElapsed = 0f;
        _closeWindowAfterTalk = talk.WhenFinishCloseWindow;

        float readTime = Mathf.Clamp(0.95f + body.Length * 0.055f, 1.35f, 6.0f);
        float pad = Mathf.Max(0.15f, _cfg.autoHoldPadSec);
        _talkAutoMinDuration = maxVoiceDur > 0.05f ? Mathf.Max(maxVoiceDur + pad, 1.1f) : readTime;

        _talkLogEntries.Add(string.IsNullOrEmpty(speaker) ? body : $"【{speaker}】\n{body}");

        SetDialogueVisible(true);
        SetSpeakerName(speaker);
        UpdateDialogueTextDisplay(0);
        UpdateHudLabels();
        _waitingForTalkAdvance = true;
    }

    private void AdvanceFromTalk()
    {
        _waitingForTalkAdvance = false;
        _activeVoiceKey = null;
        if (_voiceSource != null && _voiceSource.isPlaying)
            _voiceSource.Stop();
        if (_closeWindowAfterTalk)
        {
            SetDialogueVisible(false);
            _speakingCharIds.Clear();
        }
    }

    private void ExecuteLayoutSnippet(int refIdx, bool waitFinished)
    {
        if (_scenario.LayoutData == null || refIdx < 0 || refIdx >= _scenario.LayoutData.Length) return;
        var ld = _scenario.LayoutData[refIdx];
        if (ld == null) return;

        var actor = GetOrCreateActor(ld.Character2dId, ld.CostumeType);
        if (actor == null) return;

        float dur = Mathf.Max(0.15f, ld.MoveSpeed);

        switch (ld.Type)
        {
            case ScenarioSnippetCharacterLayout.ActionType.Apper:
            {
                Vector3 fromPos = SideToWorldPosition(
                    ld.SideFrom != ScenarioCharacterLayout.Side.None ? ld.SideFrom : ld.SideTo,
                    ld.SideFromOffsetX,
                    actor.PosTarget.z > 0.1f ? actor.PosTarget.z : 4f
                );
                Vector3 toPos = SideToWorldPosition(
                    ld.SideTo != ScenarioCharacterLayout.Side.None ? ld.SideTo : ld.SideFrom,
                    ld.SideToOffsetX,
                    actor.PosTarget.z > 0.1f ? actor.PosTarget.z : 4f
                );
                actor.CurrentSide = ld.SideTo != ScenarioCharacterLayout.Side.None ? ld.SideTo : ld.SideFrom;
                actor.OffsetX = ld.SideToOffsetX;
                actor.PosStart = fromPos;
                actor.PosCurrent = fromPos;
                actor.PosTarget = toPos;
                actor.MoveElapsed = 0f;
                actor.MoveDuration = (fromPos - toPos).sqrMagnitude > 0.001f ? dur : 0.001f;
                actor.ScaleCurrent = actor.ScaleTarget = CurrentModeActorScale();
                actor.Visible = true;
                actor.TargetAlpha = 1f;
                actor.AlphaSpeed = 3.5f;
                actor.Root.SetActive(true);
                ApplyDepthType(actor, ld.DepthType);
                PlayActorMotion(actor, ld.MotionName, ld.FacialName);
                if (waitFinished) { _waitingForTimer = true; _waitTimer = Mathf.Min(dur, 0.45f); }
                break;
            }
            case ScenarioSnippetCharacterLayout.ActionType.Move:
            {
                Vector3 toPos = SideToWorldPosition(ld.SideTo, ld.SideToOffsetX, actor.PosTarget.z > 0.1f ? actor.PosTarget.z : 4f);
                actor.CurrentSide = ld.SideTo;
                actor.OffsetX = ld.SideToOffsetX;
                actor.PosStart = actor.PosCurrent;
                actor.PosTarget = toPos;
                actor.MoveElapsed = 0f;
                actor.MoveDuration = dur;
                actor.ScaleTarget = CurrentModeActorScale();
                ApplyDepthType(actor, ld.DepthType);
                PlayActorMotion(actor, ld.MotionName, ld.FacialName);
                if (waitFinished) { _waitingForTimer = true; _waitTimer = dur; }
                break;
            }
            case ScenarioSnippetCharacterLayout.ActionType.Hide:
            {
                if (ld.SideTo != ScenarioCharacterLayout.Side.None && ld.SideTo != actor.CurrentSide)
                {
                    actor.PosStart = actor.PosCurrent;
                    actor.PosTarget = SideToWorldPosition(ld.SideTo, ld.SideToOffsetX, actor.PosCurrent.z);
                    actor.MoveElapsed = 0f;
                    actor.MoveDuration = dur;
                }
                actor.Visible = false;
                actor.TargetAlpha = 0f;
                actor.AlphaSpeed = 3.5f;
                _speakingCharIds.Remove(actor.Character2dId);
                if (waitFinished) { _waitingForTimer = true; _waitTimer = Mathf.Min(dur, 0.35f); }
                break;
            }
            case ScenarioSnippetCharacterLayout.ActionType.ShakeX:
                actor.ShakeXTimer = 0.42f;
                if (waitFinished) { _waitingForTimer = true; _waitTimer = 0.35f; }
                break;
            case ScenarioSnippetCharacterLayout.ActionType.ShakeY:
                actor.ShakeYTimer = 0.38f;
                if (waitFinished) { _waitingForTimer = true; _waitTimer = 0.32f; }
                break;
            case ScenarioSnippetCharacterLayout.ActionType.Layer:
                ApplyDepthType(actor, ld.DepthType);
                break;
        }
    }

    private void ApplyDepthType(StoryActor actor, ScenarioSnippetCharacterLayout.LayoutDepthType depth)
    {
        switch (depth)
        {
            case ScenarioSnippetCharacterLayout.LayoutDepthType.Front:
                BringActorToFront(actor);
                break;
            case ScenarioSnippetCharacterLayout.LayoutDepthType.Back:
                SendActorToBack(actor);
                break;
        }
    }

    private void ExecuteMotionSnippet(int refIdx)
    {
        if (_scenario.LayoutData == null || refIdx < 0 || refIdx >= _scenario.LayoutData.Length) return;
        var ld = _scenario.LayoutData[refIdx];
        if (ld == null) return;
        var actor = GetOrCreateActor(ld.Character2dId, ld.CostumeType);
        if (actor != null)
            PlayActorMotion(actor, ld.MotionName, ld.FacialName);
    }

    private void ExecuteLayoutModeSnippet(int refIdx)
    {
        if (_scenario.ScenarioSnippetCharacterLayoutModes == null ||
            refIdx < 0 || refIdx >= _scenario.ScenarioSnippetCharacterLayoutModes.Length) return;
        var lm = _scenario.ScenarioSnippetCharacterLayoutModes[refIdx];
        if (lm == null) return;
        _layoutMode = lm.CharacterLayoutMode;
        foreach (var kv in _actors)
        {
            var a = kv.Value;
            if (a != null && a.Visible)
            {
                a.PosStart = a.PosCurrent;
                a.PosTarget = SideToWorldPosition(a.CurrentSide, a.OffsetX, a.PosTarget.z);
                a.MoveElapsed = 0f;
                a.MoveDuration = 0.35f;
                a.ScaleTarget = CurrentModeActorScale();
            }
        }
    }

    private void ExecuteSpecialEffectSnippet(int refIdx, bool waitFinished)
    {
        if (_scenario.SpecialEffectData == null || refIdx < 0 || refIdx >= _scenario.SpecialEffectData.Length) return;
        var ef = _scenario.SpecialEffectData[refIdx];
        if (ef == null) return;
        float dur = ef.Duration > 0.01f ? ef.Duration : 0.6f;

        switch (ef.EffectType)
        {
            case ScenarioSnippetSpecialEffect.SpecialEffectType.BlackOut:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.LeftOut:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.RightOut:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.TopOut:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.BottomOut:
                _fadeColor = Color.black;
                _fadeTargetAlpha = 1f;
                _fadeSpeed = 1f / dur;
                if (waitFinished) { _waitingForTimer = true; _waitTimer = dur; }
                break;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.BlackIn:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.LeftIn:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.RightIn:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.TopIn:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.BottomIn:
                _fadeColor = Color.black;
                _fadeTargetAlpha = 0f;
                _fadeSpeed = 1f / dur;
                if (waitFinished) { _waitingForTimer = true; _waitTimer = dur; }
                break;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.WhiteOut:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.SekaiOut:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.SekaiOut3anv:
                _fadeColor = Color.white;
                _fadeTargetAlpha = 1f;
                _fadeSpeed = 1f / dur;
                if (waitFinished) { _waitingForTimer = true; _waitTimer = dur; }
                break;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.WhiteIn:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.SekaiIn:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.SekaiIn3anv:
                _fadeColor = Color.white;
                _fadeTargetAlpha = 0f;
                _fadeSpeed = 1f / dur;
                if (waitFinished) { _waitingForTimer = true; _waitTimer = dur; }
                break;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.ChangeBackground:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.ChangeBackgroundStill:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.ChangeCardStill:
            {
                string bgKey = !string.IsNullOrEmpty(ef.StringValSub) ? ef.StringValSub : ef.StringVal;
                SetBackgroundByName(bgKey, ef.Duration > 0.01f ? ef.Duration : 0.35f);
                if (waitFinished && ef.Duration > 0.05f) { _waitingForTimer = true; _waitTimer = ef.Duration; }
                break;
            }

            case ScenarioSnippetSpecialEffect.SpecialEffectType.Telop:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.PlaceInfo:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.FullScreenText:
            {
                float telopDur = ef.Duration > 0.1f ? ef.Duration : 2.4f;
                ShowTelopBanner(ef.StringVal, telopDur);
                if (waitFinished)
                {
                    _waitingForTimer = true;
                    _waitTimer = Mathf.Clamp(telopDur * 0.85f, 1.8f, 3.2f);
                }
                break;
            }

            case ScenarioSnippetSpecialEffect.SpecialEffectType.ShakeScreen:
                _screenShakeTimer = ef.Duration > 0.05f ? ef.Duration : 0.45f;
                _screenShakeAmp = 0.07f;
                if (waitFinished) { _waitingForTimer = true; _waitTimer = Mathf.Min(_screenShakeTimer, 0.5f); }
                break;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.StopShakeScreen:
                _screenShakeTimer = 0f;
                break;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.ShakeWindow:
                _windowShakeTimer = ef.Duration > 0.05f ? ef.Duration : 0.35f;
                break;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.StopShakeWindow:
                _windowShakeTimer = 0f;
                break;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.AmbientColorNormal:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.FlashbackOut:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.SepiaOut:
                _ambientMode = AmbientMode.Normal;
                if (_bgPrimaryMat != null) _bgPrimaryMat.color = GetAmbientBackgroundTint();
                break;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.AmbientColorEvening:
                _ambientMode = AmbientMode.Evening;
                if (_bgPrimaryMat != null) _bgPrimaryMat.color = GetAmbientBackgroundTint();
                break;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.AmbientColorNight:
                _ambientMode = AmbientMode.Night;
                if (_bgPrimaryMat != null) _bgPrimaryMat.color = GetAmbientBackgroundTint();
                break;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.FlashbackIn:
                _ambientMode = AmbientMode.Flashback;
                if (_bgPrimaryMat != null) _bgPrimaryMat.color = GetAmbientBackgroundTint();
                break;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.SepiaIn:
                _ambientMode = AmbientMode.Sepia;
                if (_bgPrimaryMat != null) _bgPrimaryMat.color = GetAmbientBackgroundTint();
                break;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.AttachCharacterShader:
            {
                if (_actors.TryGetValue(ef.IntVal, out var holoActor))
                {
                    holoActor.IsHologram = string.Equals(ef.StringVal, ScenarioSnippetSpecialEffect.CHARACTER_SHADER_TYPE_HOLOGRAM, StringComparison.OrdinalIgnoreCase);
                }
                break;
            }

            case ScenarioSnippetSpecialEffect.SpecialEffectType.CameraZoom:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.DollyZoom:
            {
                float zoom = 1f;
                if (ef.EffectType == ScenarioSnippetSpecialEffect.SpecialEffectType.DollyZoom && !string.IsNullOrEmpty(ef.StringVal))
                {
                    var dp = new ScenarioSnippetSpecialEffect.DollyZoomParams(ef.StringVal);
                    if (dp.hasZoom && dp.zoom > 0.2f) zoom = dp.zoom;
                }
                else if (float.TryParse(ef.StringVal, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float z) && z > 0.2f)
                {
                    zoom = z;
                }
                _camTargetOrtho = _camBaseOrtho / Mathf.Clamp(zoom, 0.5f, 2.2f);
                _camLerpSpeed = 1f / Mathf.Max(0.15f, dur);
                if (waitFinished) { _waitingForTimer = true; _waitTimer = Mathf.Min(dur, 0.8f); }
                break;
            }

            case ScenarioSnippetSpecialEffect.SpecialEffectType.CameraMove:
                _camPanTarget = Vector2.zero;
                _camLerpSpeed = 1f / Mathf.Max(0.15f, dur);
                break;
        }
    }

    private void ExecuteSoundSnippet(int refIdx, bool waitFinished)
    {
        if (_scenario.SoundData == null || refIdx < 0 || refIdx >= _scenario.SoundData.Length) return;
        var sd = _scenario.SoundData[refIdx];
        if (sd == null) return;

        float vol = sd.Volume > 0.001f ? sd.Volume : 1.0f;
        float dur = sd.Duration > 0.01f ? sd.Duration : 0.6f;

        if (!string.IsNullOrEmpty(sd.Bgm))
        {
            if (sd.PlayMode == ScenarioSnippetSound.SoundPlayMode.Stop || sd.Bgm == "bgm00000")
            {
                StopBgm(dur);
            }
            else if (sd.PlayMode == ScenarioSnippetSound.SoundPlayMode.BgmVolume)
            {
                _bgmTargetVolume = Mathf.Clamp01(vol);
                _bgmFadeSpeed = 1f / Mathf.Max(0.1f, dur);
            }
            else
            {
                PlayBgm(sd.Bgm, vol, dur);
            }
        }

        if (!string.IsNullOrEmpty(sd.Se))
        {
            PlaySe(sd.Se, vol);
        }
    }

    private Color GetAmbientBackgroundTint()
    {
        switch (_ambientMode)
        {
            case AmbientMode.Evening: return new Color(1.0f, 0.82f, 0.68f, 1f);
            case AmbientMode.Night: return new Color(0.68f, 0.76f, 0.96f, 1f);
            case AmbientMode.Flashback: return new Color(0.88f, 0.90f, 0.96f, 1f);
            case AmbientMode.Sepia: return new Color(0.95f, 0.85f, 0.70f, 1f);
            default: return Color.white;
        }
    }

    private Color GetAmbientCharacterTint()
    {
        // Exact Project SEKAI ScenarioModelView.modelColorEvening / modelColorNight values
        switch (_ambientMode)
        {
            case AmbientMode.Evening: return new Color(0.99f, 0.90f, 0.80f, 1f);
            case AmbientMode.Night: return new Color(0.83f, 0.86f, 0.91f, 1f);
            case AmbientMode.Sepia: return new Color(0.95f, 0.88f, 0.76f, 1f);
            default: return Color.white;
        }
    }

    // =========================================================================
    // Pure PCM WAV Audio Loader & Voice RMS Envelope Lip-Sync
    // =========================================================================
    private void PlayBgm(string bgmKey, float volume, float fadeSec)
    {
        if (_activeBgmEvent != null && _activeBgmEvent.endSec <= 0.001)
            _activeBgmEvent.endSec = _storyTimeSec;

        if (!_audioPaths.TryGetValue(bgmKey, out string wavPath) || !File.Exists(wavPath))
            return;

        _activeBgmEvent = new AudioTimelineEvent
        {
            kind = "bgm",
            key = bgmKey,
            path = wavPath,
            startSec = _storyTimeSec,
            endSec = 0.0,
            volume = volume * _bgmBaseVolume,
            loop = true,
        };
        _audioEvents.Add(_activeBgmEvent);

        if (!_renderMode && _bgmSource != null)
        {
            var clip = GetOrLoadWavClip(bgmKey, wavPath, computeEnvelope: false);
            if (clip != null)
            {
                _bgmSource.clip = clip;
                _bgmCurrentVolume = 0f;
                _bgmTargetVolume = Mathf.Clamp01(volume);
                _bgmFadeSpeed = 1f / Mathf.Max(0.15f, fadeSec);
                _bgmSource.Play();
            }
        }
    }

    private void StopBgm(float fadeSec)
    {
        if (_activeBgmEvent != null && _activeBgmEvent.endSec <= 0.001)
        {
            _activeBgmEvent.endSec = _storyTimeSec;
            _activeBgmEvent = null;
        }
        _bgmTargetVolume = 0f;
        _bgmFadeSpeed = 1f / Mathf.Max(0.15f, fadeSec);
    }

    private void PlaySe(string seKey, float volume)
    {
        if (!_audioPaths.TryGetValue(seKey, out string wavPath) || !File.Exists(wavPath))
            return;

        _audioEvents.Add(new AudioTimelineEvent
        {
            kind = "se",
            key = seKey,
            path = wavPath,
            startSec = _storyTimeSec,
            endSec = 0.0,
            volume = volume * 0.85f,
            loop = false,
        });

        if (!_renderMode && _seSource != null && !_muted)
        {
            var clip = GetOrLoadWavClip(seKey, wavPath, computeEnvelope: false);
            if (clip != null)
                _seSource.PlayOneShot(clip, Mathf.Clamp01(volume));
        }
    }

    private float PlayVoice(string voiceId, float volume)
    {
        if (!_audioPaths.TryGetValue(voiceId, out string wavPath) || !File.Exists(wavPath))
            return 0f;

        var clip = GetOrLoadWavClip(voiceId, wavPath, computeEnvelope: true);
        if (clip == null) return 0f;

        _audioEvents.Add(new AudioTimelineEvent
        {
            kind = "voice",
            key = voiceId,
            path = wavPath,
            startSec = _storyTimeSec,
            endSec = _storyTimeSec + clip.length,
            volume = volume,
            loop = false,
        });

        if (!_renderMode && _voiceSource != null)
        {
            _voiceSource.Stop();
            _voiceSource.clip = clip;
            _voiceSource.volume = (_muted || _cfg.muteVoices) ? 0f : Mathf.Clamp01(volume);
            _voiceSource.Play();
        }
        return clip.length;
    }

    private float SampleActiveVoiceMouthOpening()
    {
        if (_currentLipSyncMode == ScenarioSnippetTalk.LipSyncMode.Close)
            return 0f;

        if (!string.IsNullOrEmpty(_activeVoiceKey) && _voiceEnvelopeCache.TryGetValue(_activeVoiceKey, out var env) && env.Length > 0)
        {
            // 60 buckets per second RMS envelope
            int idx = Mathf.FloorToInt(_activeVoiceElapsed * 60f);
            if (idx >= 0 && idx < env.Length)
                return Mathf.Clamp01(env[idx] * 3.6f);
            return 0f;
        }

        // Fallback text-driven syllable lip-sync while typewriter is revealing characters
        if (_waitingForTalkAdvance && !_typewriterDone)
        {
            return 0.15f + 0.55f * Mathf.Abs(Mathf.Sin((float)_storyTimeSec * 21f));
        }
        return 0f;
    }

    private AudioClip GetOrLoadWavClip(string cacheKey, string wavPath, bool computeEnvelope)
    {
        if (_audioClipCache.TryGetValue(cacheKey, out var cached))
            return cached;

        try
        {
            byte[] data = File.ReadAllBytes(wavPath);
            if (data.Length < 44 || data[0] != 'R' || data[1] != 'I' || data[2] != 'F' || data[3] != 'F')
                return null;

            int channels = 1;
            int sampleRate = 44100;
            int bitsPerSample = 16;
            int dataOffset = -1;
            int dataSize = 0;

            int pos = 12;
            while (pos + 8 <= data.Length)
            {
                string chunkId = System.Text.Encoding.ASCII.GetString(data, pos, 4);
                int chunkSize = BitConverter.ToInt32(data, pos + 4);
                pos += 8;
                if (chunkId == "fmt " && pos + 16 <= data.Length)
                {
                    channels = BitConverter.ToInt16(data, pos + 2);
                    sampleRate = BitConverter.ToInt32(data, pos + 4);
                    bitsPerSample = BitConverter.ToInt16(data, pos + 14);
                }
                else if (chunkId == "data")
                {
                    dataOffset = pos;
                    dataSize = Math.Min(chunkSize, data.Length - pos);
                    break;
                }
                pos += chunkSize + (chunkSize & 1);
            }

            if (dataOffset < 0 || dataSize <= 0 || channels <= 0 || sampleRate <= 0)
                return null;

            int bytesPerSample = Math.Max(1, bitsPerSample / 8);
            int totalSamples = dataSize / bytesPerSample;
            int frameCount = totalSamples / channels;
            if (frameCount <= 0) return null;

            float[] samples = new float[totalSamples];
            if (bitsPerSample == 16)
            {
                for (int i = 0; i < totalSamples; i++)
                {
                    short s = BitConverter.ToInt16(data, dataOffset + i * 2);
                    samples[i] = s / 32768f;
                }
            }
            else if (bitsPerSample == 24)
            {
                for (int i = 0; i < totalSamples; i++)
                {
                    int o = dataOffset + i * 3;
                    int v = data[o] | (data[o + 1] << 8) | (data[o + 2] << 16);
                    if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                    samples[i] = v / 8388608f;
                }
            }
            else
            {
                return null;
            }

            if (computeEnvelope)
            {
                int bucketFrames = Math.Max(1, sampleRate / 60);
                int buckets = Math.Max(1, (frameCount + bucketFrames - 1) / bucketFrames);
                float[] env = new float[buckets];
                for (int b = 0; b < buckets; b++)
                {
                    int fStart = b * bucketFrames;
                    int fEnd = Math.Min(frameCount, fStart + bucketFrames);
                    double sumSq = 0.0;
                    int count = 0;
                    for (int f = fStart; f < fEnd; f++)
                    {
                        float s = samples[f * channels];
                        sumSq += s * s;
                        count++;
                    }
                    env[b] = count > 0 ? (float)Math.Sqrt(sumSq / count) : 0f;
                }
                _voiceEnvelopeCache[cacheKey] = env;
            }

            AudioClip clip = AudioClip.Create(cacheKey, frameCount, channels, sampleRate, false);
            clip.SetData(samples, 0);
            _audioClipCache[cacheKey] = clip;
            return clip;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[StoryViewer] WAV load failed ({wavPath}): {ex.Message}");
            return null;
        }
    }
}
