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

    private class ActiveSnippetTask
    {
        public ScenarioSnippet Snippet;
        public float DelayRemaining;
        public float DurationRemaining;
        public bool Started;
        public bool IsTalk;
    }

    private struct TalkLogEntry
    {
        public string Speaker;
        public string Body;
        public string VoiceId;
    }

    private ScenarioSceneData _scenario;
    private int _snippetCursor;
    private readonly List<ActiveSnippetTask> _activeSnippets = new List<ActiveSnippetTask>();
    private ActiveSnippetTask _activeTalkTask;
    private bool _waitingForTalkAdvance;
    private bool _skipping;
    private bool _fastForward;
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
    private readonly List<TalkLogEntry> _talkLogEntries = new List<TalkLogEntry>();

    // Screen fade / directional wipe / full-screen text / choices & ambient / shake effects
    private enum WipeMode
    {
        AlphaFade,
        FromLeft,
        FromRight,
        FromTop,
        FromBottom
    }

    private Color _fadeColor = Color.black;
    private float _fadeAlpha = 1f;
    private float _fadeTargetAlpha = 0f;
    private float _fadeSpeed = 2.5f;
    private WipeMode _fadeWipeMode = WipeMode.AlphaFade;
    private bool _fadeWipeOpening; // false = wiping IN to cover screen (Out), true = wiping OUT to reveal screen (In)
    private float _fadeWipeProgress = 1f;
    private AmbientMode _ambientMode = AmbientMode.Normal;
    private float _screenShakeTimer;
    private float _screenShakeAmp = 0.08f;
    private float _windowShakeTimer;
    private float _telopTimer;
    private float _telopDuration = 2.6f;
    private float _fullScreenTextTimer;
    private float _fullScreenTextDuration = 2.6f;
    private bool _waitingForSelectable;
    private float _selectableAutoTimer;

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

        // Initial background (use area fallbackBackground when ScenarioSceneData leaves FirstBackground empty, e.g. Area Conversations)
        string initBg = !string.IsNullOrEmpty(_scenario.FirstBackground)
            ? _scenario.FirstBackground
            : (_cfg != null ? _cfg.fallbackBackground : "");
        if (!string.IsNullOrEmpty(initBg))
            SetBackgroundByName(initBg, 0f);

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
                if (actor.ModelRoot != null) actor.ModelRoot.SetActive(true);
                PlayActorMotion(actor, fl.MotionName, fl.FacialName, forceSnap: true);
            }
        }

        // Fade in cleanly from black on episode start
        _fadeColor = Color.black;
        _fadeAlpha = 1f;
        _fadeTargetAlpha = 0f;
        _fadeSpeed = 1.6f;

        _snippetCursor = 0;
        _activeSnippets.Clear();
        _activeTalkTask = null;
        _waitingForTalkAdvance = false;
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

        // Pause story progression while official Log or Menu overlay is open in Live Mode
        bool pausedByOverlay = !_renderMode && (_logOpen || _menuDrawerOpen);
        if (pausedByOverlay)
        {
            UpdateAllActors(dt * 0.25f, dt * 0.25f);
            return;
        }

        float speedMul = _skipping ? 10.0f : (_fastForward ? 3.5f : 1.0f);
        float effDt = dt * speedMul;
        _storyTimeSec += dt;

        // Track active voice playback time deterministically
        if (!string.IsNullOrEmpty(_activeVoiceKey))
        {
            _activeVoiceElapsed += dt;
            if (_activeVoiceElapsed >= _activeVoiceDuration + 0.05f)
                _activeVoiceKey = null;
        }

        // Smooth BGM volume, fade & native CriWare loop points
        if (_bgmSource != null)
        {
            _bgmCurrentVolume = Mathf.MoveTowards(_bgmCurrentVolume, _bgmTargetVolume, _bgmFadeSpeed * dt);
            _bgmSource.volume = (_muted || _cfg.muteBgm) ? 0f : (_bgmCurrentVolume * _bgmBaseVolume);
            UpdateBgmLooping();
        }
        if (_voiceSource != null)
            _voiceSource.volume = (_muted || _cfg.muteVoices) ? 0f : 1f;
        if (_seSource != null)
            _seSource.volume = _muted ? 0f : 0.85f;

        // Smooth background blur transition
        if (Mathf.Abs(_bgBlurAmount - _bgBlurTarget) > 0.001f)
            _bgBlurAmount = Mathf.MoveTowards(_bgBlurAmount, _bgBlurTarget, _bgBlurSpeed * effDt);

        // Crossfade backgrounds
        if (_bgFadeAlpha > 0f)
        {
            _bgFadeAlpha = Mathf.Max(0f, _bgFadeAlpha - _bgFadeSpeed * effDt);
            var c = _bgFadeMat.color;
            c.a = _bgFadeAlpha;
            _bgFadeMat.color = c;
            if (_bgFadeAlpha <= 0.001f)
                _bgFadeGo.SetActive(false);
        }

        // Screen fade / directional wipe overlay
        if (_fadeWipeMode == WipeMode.AlphaFade)
        {
            if (Mathf.Abs(_fadeAlpha - _fadeTargetAlpha) > 0.001f)
                _fadeAlpha = Mathf.MoveTowards(_fadeAlpha, _fadeTargetAlpha, _fadeSpeed * effDt);
        }
        else if (_fadeWipeProgress < 1f)
        {
            _fadeWipeProgress = Mathf.Min(1f, _fadeWipeProgress + _fadeSpeed * effDt);
            if (_fadeWipeProgress >= 1f && _fadeWipeOpening)
            {
                _fadeWipeMode = WipeMode.AlphaFade;
                _fadeAlpha = 0f;
                _fadeTargetAlpha = 0f;
            }
        }
        UpdateFadeVisual();

        // Camera zoom / pan + screen shake
        _camCurrentOrtho = Mathf.Lerp(_camCurrentOrtho, _camTargetOrtho, Mathf.Min(1f, effDt * _camLerpSpeed));
        _camPanCurrent = Vector2.Lerp(_camPanCurrent, _camPanTarget, Mathf.Min(1f, effDt * _camLerpSpeed));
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

        // Telop banner timer (sync with _skipping so skip mode never leaves telop over next scene)
        if (_telopTimer > 0f)
        {
            _telopTimer = _skipping ? 0f : Mathf.Max(0f, _telopTimer - effDt);
            UpdateTelopVisual();
        }

        // Centered FullScreenText timer
        if (_fullScreenTextTimer > 0f)
        {
            _fullScreenTextTimer = Mathf.Max(0f, _fullScreenTextTimer - effDt);
            UpdateFullScreenTextVisual();
        }

        // SimpleSelectable auto-choice in render / skip / auto mode
        if (_waitingForSelectable && (_renderMode || _skipping))
        {
            _selectableAutoTimer -= effDt;
            if (_selectableAutoTimer <= 0f)
                SelectSimpleChoice(0);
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
            _talkElapsed += effDt;
            if (!_typewriterDone)
            {
                float speed = Mathf.Max(6f, _cfg.textSpeed);
                _typewriterChars += speed * effDt;
                int show = Mathf.Min(_currentBodyFull.Length, Mathf.FloorToInt(_typewriterChars));
                UpdateDialogueTextDisplay(show);
                if (show >= _currentBodyFull.Length)
                    _typewriterDone = true;
            }

            bool autoActive = _renderMode || _cfg.autoAdvance || _skipping || _fastForward;
            if (autoActive)
            {
                float targetHold = _skipping ? 0.14f : (_fastForward ? Mathf.Min(0.45f, _talkAutoMinDuration) : _talkAutoMinDuration);
                if (_typewriterDone && _talkElapsed >= targetHold)
                {
                    AdvanceFromTalk();
                }
            }
        }

        // 1. Advance all active/delayed parallel snippets (exact ScenarioPlayer.WaitOtherFinished + WaitDelaySnippet model)
        for (int i = _activeSnippets.Count - 1; i >= 0; i--)
        {
            var task = _activeSnippets[i];
            if (!task.Started)
            {
                task.DelayRemaining -= effDt;
                if (task.DelayRemaining <= 0f || _skipping)
                {
                    task.Started = true;
                    task.DurationRemaining = ExecuteSnippetAction(task.Snippet, out bool isTalk);
                    task.IsTalk = isTalk;
                    if (isTalk) _activeTalkTask = task;
                    if (!isTalk && task.DurationRemaining <= 0.0001f)
                        _activeSnippets.RemoveAt(i);
                }
            }
            else if (!task.IsTalk)
            {
                task.DurationRemaining -= effDt;
                if (task.DurationRemaining <= 0f || _skipping)
                    _activeSnippets.RemoveAt(i);
            }
        }

        // 2. Dispatch next snippets:
        //    ProgressType.WaitFinished waits BEFORE starting until _activeSnippets is empty.
        //    ProgressType.Now starts immediately IN PARALLEL (with its own independent Delay).
        int safety = 0;
        while (!_storyFinished && safety++ < 64)
        {
            if (_scenario == null || _scenario.Snippets == null || _snippetCursor >= _scenario.Snippets.Length)
            {
                if (_activeSnippets.Count == 0 && _endHoldTimer < 0f)
                {
                    SetDialogueVisible(false);
                    _speakingCharIds.Clear();
                    _fadeColor = Color.black;
                    _fadeTargetAlpha = 1f;
                    _fadeSpeed = 1.4f;
                    _endHoldTimer = 1.0f;
                }
                break;
            }

            if (_waitingForSelectable)
                break;

            var next = _scenario.Snippets[_snippetCursor];
            if (next == null)
            {
                _snippetCursor++;
                continue;
            }

            if (next.ProgressBehavior == ScenarioSnippet.ProgressType.WaitFinished && _activeSnippets.Count > 0)
                break;

            _snippetCursor++;
            var task = new ActiveSnippetTask
            {
                Snippet = next,
                DelayRemaining = _skipping ? 0f : Mathf.Max(0f, next.Delay),
                Started = false,
            };
            _activeSnippets.Add(task);

            if (task.DelayRemaining <= 0.0001f)
            {
                task.Started = true;
                task.DurationRemaining = ExecuteSnippetAction(next, out bool isTalk);
                task.IsTalk = isTalk;
                if (isTalk) _activeTalkTask = task;
                if (!isTalk && task.DurationRemaining <= 0.0001f)
                    _activeSnippets.Remove(task);
            }
        }

        // Brief fade-out tail after last snippet
        if (_endHoldTimer > 0f)
        {
            _endHoldTimer -= dt;
            if (_endHoldTimer <= 0f)
                _storyFinished = true;
        }

        // Update all Live2D models (animDt keeps fades/moves/motions locked in sync during Fast Forward & Skip)
        UpdateAllActors(dt, effDt);
        UpdateNextPromptPulse(dt);
    }

    private float ExecuteSnippetAction(ScenarioSnippet snip, out bool isTalk)
    {
        isTalk = false;
        if (snip == null) return 0f;

        switch (snip.Action)
        {
            case ScenarioSnippet.ActionType.Talk:
                ExecuteTalkSnippet(snip.ReferenceIndex);
                isTalk = true;
                return 0f;

            case ScenarioSnippet.ActionType.CharacerLayout:
                return ExecuteLayoutSnippet(snip.ReferenceIndex);

            case ScenarioSnippet.ActionType.CharacterMotion:
                ExecuteMotionSnippet(snip.ReferenceIndex);
                return 0f;

            case ScenarioSnippet.ActionType.CharacterLayoutMode:
                ExecuteLayoutModeSnippet(snip.ReferenceIndex);
                return 0f;

            case ScenarioSnippet.ActionType.SpecialEffect:
                return ExecuteSpecialEffectSnippet(snip.ReferenceIndex);

            case ScenarioSnippet.ActionType.Sound:
                ExecuteSoundSnippet(snip.ReferenceIndex);
                return 0f;

            default:
                return 0f;
        }
    }

    private void SkipPendingNonTalkWaits()
    {
        for (int i = _activeSnippets.Count - 1; i >= 0; i--)
        {
            var t = _activeSnippets[i];
            if (!t.IsTalk)
            {
                if (!t.Started)
                {
                    t.DelayRemaining = 0f;
                }
                else
                {
                    t.DurationRemaining = 0f;
                }
            }
        }
        if (_telopTimer > 0f)
        {
            _telopTimer = 0f;
            UpdateTelopVisual();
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
            ExecuteSpecialEffectSnippet(talk.EffectReferenceIdx);
        if (talk.RequirePlaySound)
            ExecuteSoundSnippet(talk.SoundReferenceIdx);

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

        string playerName = (_cfg != null && !string.IsNullOrEmpty(_cfg.playerName)) ? _cfg.playerName : "プレイヤー";
        string speaker = (talk.WindowDisplayName ?? "").Replace("{{playerName}}", playerName).Replace("{playerName}", playerName);
        string body = (talk.Body ?? "").Replace("\\n", "\n").Replace("{{playerName}}", playerName).Replace("{playerName}", playerName);
        if (_translations.TryGetValue(refIdx, out var tr))
        {
            if (!string.IsNullOrEmpty(tr.speaker)) speaker = tr.speaker.Replace("{{playerName}}", playerName).Replace("{playerName}", playerName);
            if (!string.IsNullOrEmpty(tr.body)) body = tr.body.Replace("\\n", "\n").Replace("{{playerName}}", playerName).Replace("{playerName}", playerName);
        }

        _currentSpeaker = speaker;
        _currentBodyFull = body;
        _currentLipSyncMode = talk.LipSync;
        _typewriterChars = 0f;
        _typewriterDone = string.IsNullOrEmpty(body);
        _talkElapsed = 0f;
        _closeWindowAfterTalk = talk.WhenFinishCloseWindow;

        float readTime = Mathf.Clamp(0.95f + body.Length * 0.065f, 1.45f, 6.5f);
        float pad = Mathf.Max(0.15f, _cfg.autoHoldPadSec);
        _talkAutoMinDuration = maxVoiceDur > 0.05f ? Mathf.Max(maxVoiceDur + pad, 1.1f) : readTime;

        string firstVoiceId = "";
        if (talk.Voices != null)
        {
            foreach (var tv in talk.Voices)
            {
                if (tv != null && !string.IsNullOrEmpty(tv.VoiceId))
                {
                    firstVoiceId = tv.VoiceId;
                    break;
                }
            }
        }
        _talkLogEntries.Add(new TalkLogEntry { Speaker = speaker, Body = body, VoiceId = firstVoiceId });

        SetDialogueVisible(true);
        SetSpeakerName(speaker);
        UpdateDialogueTextDisplay(0);
        UpdateHudLabels();
        _waitingForTalkAdvance = true;
    }

    private void AdvanceFromTalk()
    {
        _waitingForTalkAdvance = false;
        if (_activeTalkTask != null)
        {
            _activeSnippets.Remove(_activeTalkTask);
            _activeTalkTask = null;
        }
        // Cleanly complete any pending mid-talk delayed motions when advancing early
        for (int i = _activeSnippets.Count - 1; i >= 0; i--)
        {
            var t = _activeSnippets[i];
            if (t.Snippet != null && t.Snippet.Action == ScenarioSnippet.ActionType.CharacterMotion)
            {
                if (!t.Started)
                    ExecuteMotionSnippet(t.Snippet.ReferenceIndex);
                _activeSnippets.RemoveAt(i);
            }
        }
        _activeVoiceKey = null;
        if (_voiceSource != null && _voiceSource.isPlaying)
            _voiceSource.Stop();
        if (_closeWindowAfterTalk)
        {
            SetDialogueVisible(false);
            _speakingCharIds.Clear();
        }
    }

    private static float ResolveLayoutDuration(ScenarioSnippetCharacterLayout ld)
    {
        if (ld.MoveSpeed > 0.01f) return ld.MoveSpeed;
        switch (ld.MoveSpeedType)
        {
            case ScenarioSnippetCharacterLayout.LayoutMoveSpeedType.Slow: return 0.75f;
            case ScenarioSnippetCharacterLayout.LayoutMoveSpeedType.Fast: return 0.33f;
            default: return 0.50f;
        }
    }

    private float ExecuteLayoutSnippet(int refIdx)
    {
        if (_scenario.LayoutData == null || refIdx < 0 || refIdx >= _scenario.LayoutData.Length) return 0f;
        var ld = _scenario.LayoutData[refIdx];
        if (ld == null) return 0f;

        var actor = GetOrCreateActor(ld.Character2dId, ld.CostumeType);
        if (actor == null) return 0f;

        float moveDur = ResolveLayoutDuration(ld);

        switch (ld.Type)
        {
            case ScenarioSnippetCharacterLayout.ActionType.Apper:
            {
                var sideFrom = ld.SideFrom != ScenarioCharacterLayout.Side.None ? ld.SideFrom : ld.SideTo;
                var sideTo = ld.SideTo != ScenarioCharacterLayout.Side.None ? ld.SideTo : ld.SideFrom;
                Vector3 fromPos = SideToWorldPosition(sideFrom, ld.SideFromOffsetX, actor.PosTarget.z > 0.1f ? actor.PosTarget.z : 4f);
                Vector3 toPos = SideToWorldPosition(sideTo, ld.SideToOffsetX, actor.PosTarget.z > 0.1f ? actor.PosTarget.z : 4f);
                bool slides = (fromPos - toPos).sqrMagnitude > 0.001f;
                // Exact Project SEKAI ScenarioPlayer.AppearCharacter: FadeOpacity(1f, 0.1f), or 0.2f move if already visible
                float actionDur;
                if (actor.Visible && actor.Alpha > 0.5f && !slides)
                {
                    actionDur = 0.20f;
                    actor.PosStart = actor.PosCurrent;
                    actor.PosTarget = toPos;
                    actor.MoveElapsed = 0f;
                    actor.MoveDuration = (actor.PosCurrent - toPos).sqrMagnitude > 0.001f ? actionDur : 0.001f;
                }
                else
                {
                    actionDur = slides ? moveDur : 0.10f;
                    actor.PosStart = fromPos;
                    actor.PosCurrent = fromPos;
                    actor.PosTarget = toPos;
                    actor.MoveElapsed = 0f;
                    actor.MoveDuration = slides ? moveDur : 0.001f;
                }

                bool wasHidden = !actor.Visible || actor.Alpha <= 0.1f;
                actor.CurrentSide = sideTo;
                actor.OffsetX = ld.SideToOffsetX;
                actor.ScaleCurrent = actor.ScaleTarget = CurrentModeActorScale();
                actor.Visible = true;
                actor.TargetAlpha = 1f;
                actor.AlphaSpeed = 1f / 0.10f;
                actor.Root.SetActive(true);
                if (actor.ModelRoot != null) actor.ModelRoot.SetActive(true);
                ApplyDepthType(actor, ld.DepthType);
                PlayActorMotion(actor, ld.MotionName, ld.FacialName, forceSnap: wasHidden);
                return actionDur;
            }
            case ScenarioSnippetCharacterLayout.ActionType.Move:
            {
                Vector3 toPos = SideToWorldPosition(ld.SideTo, ld.SideToOffsetX, actor.PosTarget.z > 0.1f ? actor.PosTarget.z : 4f);
                actor.CurrentSide = ld.SideTo;
                actor.OffsetX = ld.SideToOffsetX;
                actor.PosStart = actor.PosCurrent;
                actor.PosTarget = toPos;
                actor.MoveElapsed = 0f;
                actor.MoveDuration = moveDur;
                actor.ScaleTarget = CurrentModeActorScale();
                ApplyDepthType(actor, ld.DepthType);
                PlayActorMotion(actor, ld.MotionName, ld.FacialName);
                return moveDur;
            }
            case ScenarioSnippetCharacterLayout.ActionType.Hide:
            {
                bool slides = ld.SideTo != ScenarioCharacterLayout.Side.None && ld.SideTo != actor.CurrentSide;
                // Exact Project SEKAI ScenarioPlayer.HideCharacter: FadeOpacity(0f, 0.1f)
                float fadeDur = slides ? moveDur : 0.10f;
                if (slides)
                {
                    actor.PosStart = actor.PosCurrent;
                    actor.PosTarget = SideToWorldPosition(ld.SideTo, ld.SideToOffsetX, actor.PosCurrent.z);
                    actor.MoveElapsed = 0f;
                    actor.MoveDuration = moveDur;
                }
                actor.Visible = false;
                actor.TargetAlpha = 0f;
                actor.AlphaSpeed = 1f / fadeDur;
                _speakingCharIds.Remove(actor.Character2dId);
                return fadeDur;
            }
            case ScenarioSnippetCharacterLayout.ActionType.ShakeX:
                actor.ShakeXTimer = 0.42f;
                return 0.35f;
            case ScenarioSnippetCharacterLayout.ActionType.ShakeY:
                actor.ShakeYTimer = 0.38f;
                return 0.32f;
            case ScenarioSnippetCharacterLayout.ActionType.Layer:
                ApplyDepthType(actor, ld.DepthType);
                return 0f;
            default:
                return 0f;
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

    private float ExecuteSpecialEffectSnippet(int refIdx)
    {
        if (_scenario.SpecialEffectData == null || refIdx < 0 || refIdx >= _scenario.SpecialEffectData.Length) return 0f;
        var ef = _scenario.SpecialEffectData[refIdx];
        if (ef == null) return 0f;
        float dur = ef.Duration > 0.01f ? ef.Duration : 0.6f;

        switch (ef.EffectType)
        {
            case ScenarioSnippetSpecialEffect.SpecialEffectType.BlackOut:
                _fadeWipeMode = WipeMode.AlphaFade;
                _fadeColor = Color.black;
                _fadeTargetAlpha = 1f;
                _fadeSpeed = 1f / dur;
                return dur;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.BlackIn:
                _fadeWipeMode = WipeMode.AlphaFade;
                _fadeColor = Color.black;
                _fadeTargetAlpha = 0f;
                _fadeSpeed = 1f / dur;
                return dur;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.LeftOut:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.RightOut:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.TopOut:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.BottomOut:
                _fadeColor = Color.black;
                _fadeAlpha = 1f;
                _fadeTargetAlpha = 1f;
                _fadeWipeMode = ef.EffectType == ScenarioSnippetSpecialEffect.SpecialEffectType.LeftOut ? WipeMode.FromLeft
                    : ef.EffectType == ScenarioSnippetSpecialEffect.SpecialEffectType.RightOut ? WipeMode.FromRight
                    : ef.EffectType == ScenarioSnippetSpecialEffect.SpecialEffectType.TopOut ? WipeMode.FromTop
                    : WipeMode.FromBottom;
                _fadeWipeOpening = false;
                _fadeWipeProgress = 0f;
                _fadeSpeed = 1f / dur;
                return dur;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.LeftIn:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.RightIn:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.TopIn:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.BottomIn:
                _fadeColor = Color.black;
                _fadeAlpha = 1f;
                _fadeTargetAlpha = 0f;
                _fadeWipeMode = ef.EffectType == ScenarioSnippetSpecialEffect.SpecialEffectType.LeftIn ? WipeMode.FromLeft
                    : ef.EffectType == ScenarioSnippetSpecialEffect.SpecialEffectType.RightIn ? WipeMode.FromRight
                    : ef.EffectType == ScenarioSnippetSpecialEffect.SpecialEffectType.TopIn ? WipeMode.FromTop
                    : WipeMode.FromBottom;
                _fadeWipeOpening = true;
                _fadeWipeProgress = 0f;
                _fadeSpeed = 1f / dur;
                return dur;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.WhiteOut:
                _fadeWipeMode = WipeMode.AlphaFade;
                _fadeColor = Color.white;
                _fadeTargetAlpha = 1f;
                _fadeSpeed = 1f / dur;
                return dur;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.WhiteIn:
                _fadeWipeMode = WipeMode.AlphaFade;
                _fadeColor = Color.white;
                _fadeTargetAlpha = 0f;
                _fadeSpeed = 1f / dur;
                return dur;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.SekaiOut:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.SekaiOut3anv:
                _fadeWipeMode = WipeMode.AlphaFade;
                _fadeColor = ef.EffectType == ScenarioSnippetSpecialEffect.SpecialEffectType.SekaiOut3anv
                    ? new Color(0.92f, 0.98f, 1.0f, 1f)
                    : Color.white;
                _fadeTargetAlpha = 1f;
                _fadeSpeed = 1f / dur;
                PlaySe("se_area_transition_sekai", 0.9f);
                return dur;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.SekaiIn:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.SekaiIn3anv:
                _fadeWipeMode = WipeMode.AlphaFade;
                _fadeColor = ef.EffectType == ScenarioSnippetSpecialEffect.SpecialEffectType.SekaiIn3anv
                    ? new Color(0.92f, 0.98f, 1.0f, 1f)
                    : Color.white;
                _fadeTargetAlpha = 0f;
                _fadeSpeed = 1f / dur;
                return dur;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.ChangeBackground:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.ChangeBackgroundStill:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.ChangeCardStill:
            {
                string bgKey = !string.IsNullOrEmpty(ef.StringValSub) ? ef.StringValSub : ef.StringVal;
                SetBackgroundByName(bgKey, ef.Duration > 0.01f ? ef.Duration : 0.35f);
                return ef.Duration > 0.05f ? ef.Duration : 0f;
            }

            case ScenarioSnippetSpecialEffect.SpecialEffectType.PlayScenarioEffect:
                PlayScenarioEffectByName(ef.StringVal);
                return 0f;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.StopScenarioEffect:
                StopScenarioEffectByName(ef.StringVal);
                return 0f;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.Telop:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.PlaceInfo:
            {
                // Official ScenarioTelopPlayer auto-mode timing: Show (0.333s) + 2.0s hold + Hide (0.333s).
                // Return the full duration so WaitFinished never dispatches the next scene until Hide completes.
                float holdDur = ef.Duration > 0.1f ? ef.Duration : 2.0f;
                return ShowTelopBanner(ef.StringVal, holdDur);
            }

            case ScenarioSnippetSpecialEffect.SpecialEffectType.FullScreenText:
            {
                float fsDur = ef.Duration > 0.1f ? ef.Duration : 2.8f;
                if (!string.IsNullOrEmpty(ef.StringValSub))
                {
                    float vDur = PlayVoice(ef.StringValSub, 1.0f);
                    if (vDur > fsDur) fsDur = vDur + 0.45f;
                }
                ShowFullScreenTextBanner(ef.StringVal, fsDur);
                return Mathf.Clamp(fsDur, 1.8f, 12.0f);
            }

            case ScenarioSnippetSpecialEffect.SpecialEffectType.SimpleSelectable:
            {
                ShowSimpleSelectableChoices(ef.StringVal);
                return 0f;
            }

            case ScenarioSnippetSpecialEffect.SpecialEffectType.ShakeScreen:
                _screenShakeTimer = ef.Duration > 0.05f ? ef.Duration : 0.45f;
                _screenShakeAmp = 0.07f;
                return Mathf.Min(_screenShakeTimer, 0.5f);

            case ScenarioSnippetSpecialEffect.SpecialEffectType.StopShakeScreen:
                _screenShakeTimer = 0f;
                return 0f;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.ShakeWindow:
                _windowShakeTimer = ef.Duration > 0.05f ? ef.Duration : 0.35f;
                return 0f;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.StopShakeWindow:
                _windowShakeTimer = 0f;
                return 0f;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.AmbientColorNormal:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.FlashbackOut:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.SepiaOut:
                _ambientMode = AmbientMode.Normal;
                if (_bgPrimaryMat != null) _bgPrimaryMat.color = GetAmbientBackgroundTint();
                return 0f;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.AmbientColorEvening:
                _ambientMode = AmbientMode.Evening;
                if (_bgPrimaryMat != null) _bgPrimaryMat.color = GetAmbientBackgroundTint();
                return 0f;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.AmbientColorNight:
                _ambientMode = AmbientMode.Night;
                if (_bgPrimaryMat != null) _bgPrimaryMat.color = GetAmbientBackgroundTint();
                return 0f;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.FlashbackIn:
                _ambientMode = AmbientMode.Flashback;
                if (_bgPrimaryMat != null) _bgPrimaryMat.color = GetAmbientBackgroundTint();
                return 0f;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.SepiaIn:
                _ambientMode = AmbientMode.Sepia;
                if (_bgPrimaryMat != null) _bgPrimaryMat.color = GetAmbientBackgroundTint();
                return 0f;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.AttachCharacterShader:
            {
                if (_actors.TryGetValue(ef.IntVal, out var targetActor))
                {
                    string st = (ef.StringVal ?? "").Trim().ToLowerInvariant();
                    var effType = Sekai.Live2D.ScenarioModelView.ModelEffectType.None;
                    if (st == "hologram") effType = Sekai.Live2D.ScenarioModelView.ModelEffectType.Hologram;
                    else if (st == "monitor" || st == "hologrammonitor") effType = Sekai.Live2D.ScenarioModelView.ModelEffectType.HologramMonitor;
                    else if (st == "blur") effType = Sekai.Live2D.ScenarioModelView.ModelEffectType.Blur;
                    ApplyActorShaderEffect(targetActor, effType);
                }
                return 0f;
            }

            case ScenarioSnippetSpecialEffect.SpecialEffectType.BlurIn:
                _bgBlurTarget = 1.0f;
                _bgBlurSpeed = 1f / Mathf.Max(0.1f, dur);
                return dur;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.BlurOut:
                _bgBlurTarget = 0.0f;
                _bgBlurSpeed = 1f / Mathf.Max(0.1f, dur);
                return dur;

            case ScenarioSnippetSpecialEffect.SpecialEffectType.BackGroundBlur:
            {
                float target = 0f;
                if (float.TryParse(ef.StringVal, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float bv))
                    target = Mathf.Clamp(bv, 0f, 3f);
                else if (ef.IntVal > 0)
                    target = Mathf.Clamp(ef.IntVal * 0.5f, 0f, 3f);
                _bgBlurTarget = target;
                _bgBlurSpeed = 1f / Mathf.Max(0.1f, dur);
                return 0f;
            }

            case ScenarioSnippetSpecialEffect.SpecialEffectType.CameraZoom:
            case ScenarioSnippetSpecialEffect.SpecialEffectType.DollyZoom:
            {
                float zoom = 1f;
                if (ef.EffectType == ScenarioSnippetSpecialEffect.SpecialEffectType.DollyZoom && !string.IsNullOrEmpty(ef.StringVal))
                {
                    var dp = new ScenarioSnippetSpecialEffect.DollyZoomParams(ef.StringVal);
                    if (dp.hasZoom && dp.zoom > 0.2f) zoom = dp.zoom;
                    if (dp.hasBlur)
                    {
                        _bgBlurTarget = Mathf.Clamp(dp.blur, 0f, 3f);
                        _bgBlurSpeed = 1f / Mathf.Max(0.15f, dur);
                    }
                }
                else if (float.TryParse(ef.StringVal, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float z) && z > 0.2f)
                {
                    zoom = z;
                }
                _camTargetOrtho = _camBaseOrtho / Mathf.Clamp(zoom, 0.5f, 2.2f);
                _camLerpSpeed = 1f / Mathf.Max(0.15f, dur);
                return Mathf.Min(dur, 0.8f);
            }

            case ScenarioSnippetSpecialEffect.SpecialEffectType.CameraMove:
            {
                Vector2 panTarget = Vector2.zero;
                if (!string.IsNullOrEmpty(ef.StringVal))
                {
                    string[] parts = ef.StringVal.Split(',');
                    float pxToWorld = (_camBaseOrtho * 2f * (16f / 9f)) / 1920f;
                    if (parts.Length >= 1 && float.TryParse(parts[0].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float px))
                        panTarget.x = Mathf.Clamp(px, -960f, 960f) * pxToWorld;
                    if (parts.Length >= 2 && float.TryParse(parts[1].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float py))
                        panTarget.y = Mathf.Clamp(py, -540f, 540f) * pxToWorld;
                }
                _camPanTarget = panTarget;
                _camLerpSpeed = 1f / Mathf.Max(0.15f, dur);
                return 0f;
            }

            default:
                return 0f;
        }
    }

    private void ExecuteSoundSnippet(int refIdx)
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
            if (sd.PlayMode == ScenarioSnippetSound.SoundPlayMode.Stop)
                StopSe();
            else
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
}
