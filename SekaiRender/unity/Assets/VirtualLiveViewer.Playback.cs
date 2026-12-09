using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Sekai;
using Sekai.Core;
using Sekai.Core.Graphics;
using Sekai.Core.Live;
using Sekai.Core.Setup3DUtility;
using Sekai.Live;
using Sekai.Scripts.Live.Common;
using Sekai.Timeline.Common;
using Sekai.VirtualLive;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.Rendering.Universal;
using UnityEngine.Timeline;

public partial class VirtualLiveViewer
{
    private sealed class McActorState
    {
        public int char3dId;
        public string displayName;
        public Transform moverRoot;
        public CharacterModel model;
        public Animator animator;
        public PlayableGraph graph;
        public AnimationLayerMixerPlayable layerMixer;
        public AnimationMixerPlayable motionMixer;
        public bool graphValid;
        public string activeMotionBundle;
        public float activeMotionStartT = -9999f;
        public bool playingMotionIn;
        public bool hasLoopClip;
        public AnimationClip clipIn;
        public AnimationClip clipLoop;
        public AnimationClipPlayable motionPlayable;
        public AnimationClipPlayable prevMotionPlayable;
        public float crossfadeElapsed = 1f;
        public float crossfadeDuration = 0.30f;
        public string activeFacialBundle;
        public SkinnedMeshRenderer faceSmr;
        public int mouthBlendIdx = -1;
        public bool spawned;
    }

    private readonly Dictionary<int, McActorState> _mcActors = new Dictionary<int, McActorState>();
    private readonly List<PlayableDirector> _directors = new List<PlayableDirector>();
    private readonly List<PlayableGraph> _connectIdleGraphs = new List<PlayableGraph>();
    private readonly List<Sekai.LivePerformance.EffectTrack> _activeEffectTracks = new List<Sekai.LivePerformance.EffectTrack>();
    private readonly List<CharacterModel> _musicChars = new List<CharacterModel>();
    private readonly Dictionary<string, Vector3> _standingPositions = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
    private bool _standingPositionsLoaded;
    private int _activeTalkIdx = -1;
    private int _activeBgmIdx = -1;
    private int _lastFiredSeIdx = -1;

    private void EnsureStandingPositionsLoaded()
    {
        if (_standingPositionsLoaded) return;
        _standingPositionsLoaded = true;
        try
        {
            var buildData = Resources.Load<VirtualLivePerformerBundleBuildData>("VirtualLive/Config/VirtualLivePerformerBundleBuildData");
            if (buildData != null)
            {
                try { buildData.Initialize(); } catch { }
                if (buildData.PerformerStandingPositionDatas != null)
                {
                    foreach (var p in buildData.PerformerStandingPositionDatas)
                    {
                        if (!string.IsNullOrEmpty(p.PositionKey))
                            _standingPositions[p.PositionKey] = p.Position;
                    }
                }
                if (buildData.StandingPositionList != null)
                {
                    foreach (var p in buildData.StandingPositionList)
                    {
                        if (!string.IsNullOrEmpty(p.PositionKey) && !_standingPositions.ContainsKey(p.PositionKey))
                            _standingPositions[p.PositionKey] = p.Position;
                    }
                }
                Debug.Log($"[VirtualLiveViewer] Loaded {_standingPositions.Count} MC standing positions from Resources.");
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[VirtualLiveViewer] Standing positions load warning: {ex.Message}");
        }
    }

    private void CleanupChapter()
    {
        DisposeChapterAudioClips();
        _activeSpeaker = "";
        _activeSerif = "";
        _fadeColor = new Color(0f, 0f, 0f, 0f);
        _activeTalkIdx = -1;
        _activeBgmIdx = -1;
        _lastFiredSeIdx = -1;

        foreach (var act in _mcActors.Values)
        {
            if (act.graphValid)
            {
                try { act.graph.Destroy(); } catch { }
                act.graphValid = false;
            }
            if (act.model != null)
            {
                try { act.model.DisposeSpringManagers(); } catch { }
            }
        }
        _mcActors.Clear();

        for (int i = 0; i < _musicChars.Count; i++)
        {
            if (_musicChars[i] != null)
            {
                try { _musicChars[i].DisposeSpringManagers(); } catch { }
            }
        }
        _musicChars.Clear();

        for (int i = 0; i < _activeEffectTracks.Count; i++)
        {
            if (_activeEffectTracks[i] != null)
            {
                try { _activeEffectTracks[i].DestroyEffects(); } catch { }
            }
        }
        _activeEffectTracks.Clear();

        for (int i = 0; i < _connectIdleGraphs.Count; i++)
        {
            if (_connectIdleGraphs[i].IsValid())
            {
                try { _connectIdleGraphs[i].Destroy(); } catch { }
            }
        }
        _connectIdleGraphs.Clear();

        for (int i = 0; i < _directors.Count; i++)
        {
            if (_directors[i] != null)
            {
                try { _directors[i].Stop(); } catch { }
            }
        }
        _directors.Clear();
        _springManagers.Clear();
        _hairs.Clear();
        _rimLights.Clear();
        _charAmbientLights.Clear();
        _stagePointLights.Clear();
        _spawnedStageObjects.Clear();
        _stageDecoObjs.Clear();
        _musicItems.Clear();
        _copyTransforms.Clear();
        _musicExtensionObj = null;

        for (int i = 0; i < _clonedMaterials.Count; i++)
        {
            if (_clonedMaterials[i] != null) Destroy(_clonedMaterials[i]);
        }
        _clonedMaterials.Clear();

        _mainStageObj = null;
        _directorCam = null;
        _directorPostEffect = null;
        _useDirectorCam = false;

        if (_chapterRoot != null)
        {
            Destroy(_chapterRoot);
            _chapterRoot = null;
        }
        _stageRoot = null;
        _charRoot = null;
        _lightRoot = null;
    }

    private void LoadChapter(int index)
    {
        CleanupChapter();
        _chapterIndex = Mathf.Clamp(index, 0, _cfg.chapters.Length - 1);
        _chapter = _cfg.chapters[_chapterIndex];
        _time = 0f;
        _duration = Mathf.Max(5f, _chapter.duration);
        _paused = false;

        _chapterRoot = new GameObject($"Chapter_{_chapterIndex}_{_chapter.kind}");
        _chapterRoot.transform.SetParent(_worldRoot.transform, false);

        int charCount = _chapter.characters != null ? _chapter.characters.Length : 0;
        SetupLightingRig(_chapterRoot.transform, charCount);

        // Standard Virtual Live stages (BOTH mc and music!) rotate 180 deg so stage front faces -Z audience pit.
        // Connect Live stages already face the audience pit.
        bool isConnect = _chapter.kind == "connect_music";
        SpawnStageForChapter(_chapter, rotate180: !isConnect);

        _charRoot = new GameObject("CharactersRoot");
        _charRoot.transform.SetParent(_chapterRoot.transform, false);
        // Music timelines author characters in MV root space (rotated 180 deg in VL); MC events author world coords directly
        if (_chapter.kind == "music")
            _charRoot.transform.localEulerAngles = new Vector3(0f, 180f, 0f);

        if (_chapter.kind == "mc")
            SetupMcChapter(_chapter);
        else
            SetupTimelineChapter(_chapter);

        ApplyCameraPreset(_activePreset >= 0 ? _activePreset : 0);
        Debug.Log($"[VirtualLiveViewer] Loaded chapter {_chapterIndex + 1}/{_cfg.chapters.Length}: '{_chapter.title}' ({_chapter.kind}, dur={_duration:F1}s)");
    }

    // =========================================================================
    // MC Chapter (Unified Classic MasterOfCeremonyData + Modern MCTimeline)
    // =========================================================================
    private void SetupMcChapter(VlChapterConfig ch)
    {
        EnsureStandingPositionsLoaded();

        // Resolve MCTimeline symbolic targetPosition / direction keys using official standing position table
        if (ch.events != null && _standingPositions.Count > 0)
        {
            for (int i = 0; i < ch.events.Length; i++)
            {
                var ev = ch.events[i];
                if (!string.IsNullOrEmpty(ev.targetPosition) && _standingPositions.TryGetValue(ev.targetPosition, out var sp))
                {
                    ev.x = sp.x;
                    ev.y = sp.y;
                    ev.z = sp.z;
                }
                if (!string.IsNullOrEmpty(ev.direction) && _standingPositions.TryGetValue(ev.direction, out var dp))
                {
                    ev.hasDirectionPos = true;
                    ev.dirX = dp.x;
                    ev.dirZ = dp.z;
                }
            }
        }

        if (ch.characters != null)
        {
            for (int i = 0; i < ch.characters.Length; i++)
            {
                var c = ch.characters[i];
                var moverGo = new GameObject($"McActor_{c.character3dId}");
                moverGo.transform.SetParent(_charRoot.transform, false);
                var cm = BuildCharacterV2(c, moverGo.transform, i);
                if (cm == null)
                {
                    Destroy(moverGo);
                    continue;
                }
                cm.transform.localPosition = Vector3.zero;
                cm.transform.localRotation = Quaternion.identity;

                var state = new McActorState
                {
                    char3dId = c.character3dId,
                    displayName = string.IsNullOrEmpty(c.name) ? $"Char {c.characterId}" : c.name,
                    moverRoot = moverGo.transform,
                    model = cm,
                    animator = cm.GetComponentInChildren<Animator>(true),
                    spawned = false,
                };
                if (state.animator != null) state.animator.applyRootMotion = false;
                FindMouthBlendShape(cm.gameObject, out state.faceSmr, out state.mouthBlendIdx);
                moverGo.SetActive(false);
                _mcActors[c.character3dId] = state;
            }
        }

        UpdateMcPlayback(0f, 0f, isSeek: true);
    }

    private static void FindMouthBlendShape(GameObject root, out SkinnedMeshRenderer faceSmr, out int idx)
    {
        faceSmr = null;
        idx = -1;
        var smrs = root.GetComponentsInChildren<SkinnedMeshRenderer>(true);
        string[] candidates = { "mth_a", "mouth_a", "a", "A", "MouthOpen", "mouth_open" };
        for (int i = 0; i < smrs.Length; i++)
        {
            var mesh = smrs[i].sharedMesh;
            if (mesh == null || mesh.blendShapeCount == 0) continue;
            for (int c = 0; c < candidates.Length; c++)
            {
                int found = mesh.GetBlendShapeIndex(candidates[c]);
                if (found >= 0)
                {
                    faceSmr = smrs[i];
                    idx = found;
                    return;
                }
            }
            for (int b = 0; b < mesh.blendShapeCount; b++)
            {
                string bn = mesh.GetBlendShapeName(b).ToLowerInvariant();
                if (bn.Contains("mth_a") || bn.Contains("mouth_a") || bn.EndsWith(".a") || bn.EndsWith("_a"))
                {
                    faceSmr = smrs[i];
                    idx = b;
                    return;
                }
            }
        }
    }

    private static void ResetFaceBlendShapes(McActorState act)
    {
        if (act.faceSmr == null || act.faceSmr.sharedMesh == null) return;
        int n = act.faceSmr.sharedMesh.blendShapeCount;
        for (int i = 0; i < n; i++)
            act.faceSmr.SetBlendShapeWeight(i, 0f);
    }

    private void LoadMotionClipsFromBundle(string bundlePath, out AnimationClip clipIn, out AnimationClip clipLoop, out bool hasLoopClip)
    {
        clipIn = null;
        clipLoop = null;
        hasLoopClip = false;
        var ab = GetLoadedBundle(bundlePath);
        if (ab == null) return;

        var clips = ab.LoadAllAssets<AnimationClip>();
        if (clips == null || clips.Length == 0) return;
        for (int i = 0; i < clips.Length; i++)
        {
            string n = clips[i].name.ToLowerInvariant();
            if (n.Contains("motion_in")) clipIn = clips[i];
            else if (n.Contains("motion_loop")) clipLoop = clips[i];
        }
        hasLoopClip = clipLoop != null;
        if (clipLoop == null) clipLoop = clipIn ?? clips[0];
    }

    private AnimationClip LoadFirstClipFromBundle(string bundlePath)
    {
        if (string.IsNullOrEmpty(bundlePath)) return null;
        if (_clipCache.TryGetValue(bundlePath, out var cached)) return cached;
        var ab = GetLoadedBundle(bundlePath);
        if (ab == null) return null;
        var clips = ab.LoadAllAssets<AnimationClip>();
        var clip = (clips != null && clips.Length > 0) ? clips[0] : null;
        if (clip != null) _clipCache[bundlePath] = clip;
        return clip;
    }

    private void ApplyMcActorMotion(McActorState act, string motionBundle, float motionStartT, string facialBundle, float localElapsed, float dt, bool isSeek)
    {
        if (act.animator == null) return;

        if (!act.graphValid)
        {
            act.animator.applyRootMotion = false;
            act.animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            act.graph = PlayableGraph.Create($"MC_{act.char3dId}");
            act.graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            act.layerMixer = AnimationLayerMixerPlayable.Create(act.graph, 2);
            // Layer 0 uses a 2-slot AnimationMixerPlayable for smooth 0.30s crossfades (matching PerformerModel.ChangeMotion)
            act.motionMixer = AnimationMixerPlayable.Create(act.graph, 2);
            act.graph.Connect(act.motionMixer, 0, act.layerMixer, 0);
            // CRITICAL: Layer 1 (facial) MUST be additive so it never resets Layer 0 body bones to A-pose!
            act.layerMixer.SetLayerAdditive(1, true);
            var output = AnimationPlayableOutput.Create(act.graph, "Anim", act.animator);
            output.SetSourcePlayable(act.layerMixer);
            act.layerMixer.SetInputWeight(0, 1f);
            act.layerMixer.SetInputWeight(1, 0f);
            act.graph.Play();
            act.graphValid = true;
        }

        // Load clip pair if bundle OR trigger timestamp changed
        bool bundleChanged = !string.IsNullOrEmpty(motionBundle) &&
            (!string.Equals(act.activeMotionBundle, motionBundle, StringComparison.OrdinalIgnoreCase) ||
             Mathf.Abs(act.activeMotionStartT - motionStartT) > 0.01f);

        if (bundleChanged)
        {
            act.activeMotionBundle = motionBundle;
            act.activeMotionStartT = motionStartT;
            LoadMotionClipsFromBundle(motionBundle, out act.clipIn, out act.clipLoop, out act.hasLoopClip);
        }

        // Deterministically pick clipIn vs clipLoop and exact time from localElapsed (supports forward & backward scrub!).
        // If a gesture bundle has NO native motion_loop clip (e.g. KAITO m_cool_nob_01, m_normal_nod_01),
        // clamp at the end of motion_in so the actor holds their ending pose cleanly instead of warping back to 0.00s!
        if (!string.IsNullOrEmpty(act.activeMotionBundle) && (act.clipIn != null || act.clipLoop != null))
        {
            float inLen = act.clipIn != null ? Mathf.Max(0.01f, act.clipIn.length) : 0f;
            bool shouldPlayIn = !act.hasLoopClip || (act.clipIn != null && localElapsed < inLen);
            AnimationClip targetClip = shouldPlayIn ? (act.clipIn ?? act.clipLoop) : act.clipLoop;
            float clipTime = shouldPlayIn
                ? Mathf.Clamp(localElapsed, 0f, Mathf.Max(0f, (targetClip != null ? targetClip.length : inLen) - 0.001f))
                : (targetClip != null && targetClip.length > 0.01f ? Mathf.Repeat(Mathf.Max(0f, localElapsed - inLen), targetClip.length) : 0f);

            if (bundleChanged || shouldPlayIn != act.playingMotionIn || !act.motionPlayable.IsValid())
            {
                bool doCrossfade = !isSeek && bundleChanged && act.motionPlayable.IsValid();
                act.playingMotionIn = shouldPlayIn;

                if (doCrossfade)
                {
                    // Move previous active clip to port 1 so we crossfade smoothly over 0.30s instead of popping
                    DisconnectMixerPort(act.motionMixer, 1);
                    var prev = act.motionPlayable;
                    act.motionMixer.DisconnectInput(0);
                    act.graph.Connect(prev, 0, act.motionMixer, 1);
                    act.prevMotionPlayable = prev;
                    act.crossfadeElapsed = 0f;
                    act.crossfadeDuration = 0.30f;
                }
                else
                {
                    DisconnectMixerPort(act.motionMixer, 0);
                    DisconnectMixerPort(act.motionMixer, 1);
                    act.prevMotionPlayable = default;
                    act.crossfadeElapsed = 1f;
                }

                var cp = AnimationClipPlayable.Create(act.graph, targetClip);
                cp.SetApplyFootIK(false);
                cp.SetTime(clipTime);
                act.graph.Connect(cp, 0, act.motionMixer, 0);
                act.motionPlayable = cp;
            }
            else
            {
                act.motionPlayable.SetTime(clipTime);
            }

            // Advance crossfade weights smoothly
            if (act.prevMotionPlayable.IsValid() && act.crossfadeElapsed < act.crossfadeDuration)
            {
                float stepDt = Mathf.Max(0f, dt);
                act.prevMotionPlayable.SetTime(act.prevMotionPlayable.GetTime() + stepDt);
                act.crossfadeElapsed += stepDt;
                float wNew = Mathf.Clamp01(act.crossfadeElapsed / Mathf.Max(0.05f, act.crossfadeDuration));
                act.motionMixer.SetInputWeight(0, wNew);
                act.motionMixer.SetInputWeight(1, 1f - wNew);
                if (wNew >= 1f)
                {
                    DisconnectMixerPort(act.motionMixer, 1);
                    act.prevMotionPlayable = default;
                }
            }
            else
            {
                act.motionMixer.SetInputWeight(0, 1f);
                act.motionMixer.SetInputWeight(1, 0f);
            }
        }

        if (!string.IsNullOrEmpty(facialBundle) && !string.Equals(act.activeFacialBundle, facialBundle, StringComparison.OrdinalIgnoreCase))
        {
            act.activeFacialBundle = facialBundle;
            ResetFaceBlendShapes(act);
            var fclip = LoadFirstClipFromBundle(facialBundle);
            if (fclip != null)
            {
                DisconnectLayer(act.layerMixer, 1);
                var fp = AnimationClipPlayable.Create(act.graph, fclip);
                fp.SetApplyFootIK(false);
                fp.SetTime(0f);
                act.graph.Connect(fp, 0, act.layerMixer, 1);
                act.layerMixer.SetInputWeight(1, 1f);
            }
        }
    }

    private static void DisconnectMixerPort(AnimationMixerPlayable mixer, int port)
    {
        if (!mixer.IsValid()) return;
        var prev = mixer.GetInput(port);
        if (prev.IsValid())
        {
            mixer.DisconnectInput(port);
            prev.Destroy();
        }
    }

    private static void DisconnectLayer(AnimationLayerMixerPlayable mixer, int port)
    {
        var prev = mixer.GetInput(port);
        if (prev.IsValid())
        {
            mixer.DisconnectInput(port);
            prev.Destroy();
        }
    }

    private void UpdateMcPlayback(float t, float dt, bool isSeek)
    {
        var events = _chapter.events;
        if (events == null) return;

        // 1. Deterministically compute every character's transform, visibility, motion, and facial state at time t
        foreach (var kv in _mcActors)
        {
            int cid = kv.Key;
            var act = kv.Value;

            bool visible = false;
            Vector3 pos = new Vector3(0f, 0f, -2f);
            float rotY = -180f;
            string motionBundle = "";
            float motionStartT = 0f;
            string facialBundle = "";

            for (int i = 0; i < events.Length; i++)
            {
                var ev = events[i];
                if (ev.char3dId != cid || ev.time > t) continue;

                switch (ev.kind)
                {
                    case "spawn":
                        visible = true;
                        pos = new Vector3(ev.x, ev.y, ev.z);
                        rotY = ev.hasDirectionPos
                            ? Mathf.Rad2Deg * Mathf.Atan2(ev.dirX - pos.x, ev.dirZ - pos.z)
                            : ev.rotY;
                        if (!string.IsNullOrEmpty(ev.motionBundle)) { motionBundle = ev.motionBundle; motionStartT = ev.time; }
                        if (!string.IsNullOrEmpty(ev.facialBundle)) facialBundle = ev.facialBundle;
                        break;
                    case "unspawn":
                        visible = false;
                        break;
                    case "move":
                    {
                        float totalDur = Mathf.Max(0.05f, ev.duration);
                        float elapsed = Mathf.Max(0f, t - ev.time);
                        // Match Sekai CharacterMoveBehaviour: final 0.3s turns smoothly to targetRot after arrival
                        float walkDur = totalDur > 0.45f ? (totalDur - 0.3f) : totalDur;
                        float uWalk = Mathf.Clamp01(elapsed / Mathf.Max(0.05f, walkDur));
                        Vector3 startPos = pos;
                        Vector3 dst = new Vector3(ev.x, ev.y, ev.z);
                        pos = Vector3.Lerp(startPos, dst, uWalk);

                        Vector3 delta = dst - startPos;
                        float distSq = delta.x * delta.x + delta.z * delta.z;
                        float walkRot = distSq > 0.0025f
                            ? Mathf.Rad2Deg * Mathf.Atan2(delta.x, delta.z)
                            : rotY;
                        float targetRot = ev.hasDirectionPos
                            ? Mathf.Rad2Deg * Mathf.Atan2(ev.dirX - dst.x, ev.dirZ - dst.z)
                            : ev.rotY;

                        if (elapsed < walkDur)
                        {
                            float uTurnStart = Mathf.Clamp01(elapsed / 0.3f);
                            rotY = Mathf.LerpAngle(rotY, walkRot, uTurnStart);
                        }
                        else
                        {
                            float uTurnEnd = Mathf.Clamp01((elapsed - walkDur) / 0.3f);
                            rotY = Mathf.LerpAngle(walkRot, targetRot, uTurnEnd);
                        }

                        if (uWalk < 1f && !string.IsNullOrEmpty(ev.moveBundle))
                        {
                            motionBundle = ev.moveBundle;
                            motionStartT = ev.time;
                        }
                        else if (!string.IsNullOrEmpty(ev.motionBundle))
                        {
                            motionBundle = ev.motionBundle;
                            motionStartT = ev.time + walkDur;
                        }
                        if (!string.IsNullOrEmpty(ev.facialBundle)) facialBundle = ev.facialBundle;
                        break;
                    }
                    case "rotate":
                    {
                        float dur = Mathf.Max(0.05f, ev.duration);
                        float u = Mathf.Clamp01((t - ev.time) / dur);
                        float targetRot = ev.hasDirectionPos
                            ? Mathf.Rad2Deg * Mathf.Atan2(ev.dirX - pos.x, ev.dirZ - pos.z)
                            : ev.rotY;
                        rotY = Mathf.LerpAngle(rotY, targetRot, u);
                        if (!string.IsNullOrEmpty(ev.motionBundle)) { motionBundle = ev.motionBundle; motionStartT = ev.time; }
                        if (!string.IsNullOrEmpty(ev.facialBundle)) facialBundle = ev.facialBundle;
                        break;
                    }
                    case "motion":
                        if (Mathf.Abs(ev.rotY) < 1000f) rotY = ev.rotY;
                        if (!string.IsNullOrEmpty(ev.motionBundle)) { motionBundle = ev.motionBundle; motionStartT = ev.time; }
                        if (!string.IsNullOrEmpty(ev.facialBundle)) facialBundle = ev.facialBundle;
                        break;
                    case "talk":
                        if (!string.IsNullOrEmpty(ev.motionBundle)) { motionBundle = ev.motionBundle; motionStartT = ev.time; }
                        if (!string.IsNullOrEmpty(ev.facialBundle)) facialBundle = ev.facialBundle;
                        break;
                }
            }

            act.spawned = visible;
            GameObject rootGo = act.moverRoot != null ? act.moverRoot.gameObject : act.model.gameObject;
            if (rootGo.activeSelf != visible)
                rootGo.SetActive(visible);

            if (visible)
            {
                Transform targetTr = act.moverRoot != null ? act.moverRoot : act.model.transform;
                targetTr.localPosition = pos;
                targetTr.localRotation = Quaternion.Euler(0f, rotY, 0f);

                float localElapsed = Mathf.Max(0f, t - motionStartT);
                ApplyMcActorMotion(act, motionBundle, motionStartT, facialBundle, localElapsed, dt, isSeek);
                if (act.graphValid)
                    act.graph.Evaluate(0f);

                // CRITICAL: Walk clips (e.g. w_normal_walk_01) carry m_HasGenericRootTransform=true
                // which would yank the Animator GameObject to (0,0,+Z) during evaluation. Keep child anchored!
                if (act.moverRoot != null)
                {
                    act.model.transform.localPosition = Vector3.zero;
                    act.model.transform.localRotation = Quaternion.identity;
                }
            }
        }

        // 2. Active talk subtitle + synced voice audio + lip-sync (pick latest overlapping talk)
        int foundTalk = -1;
        for (int i = 0; i < events.Length; i++)
        {
            var ev = events[i];
            if (ev.kind != "talk") continue;
            if (t >= ev.time && t < ev.time + Mathf.Max(0.4f, ev.duration))
                foundTalk = i;
        }

        if (foundTalk != _activeTalkIdx || isSeek)
        {
            _activeTalkIdx = foundTalk;
            if (foundTalk >= 0)
            {
                var tev = events[foundTalk];
                _activeSerif = tev.serif ?? "";
                _activeSpeaker = _mcActors.TryGetValue(tev.char3dId, out var spk) ? spk.displayName : "";

                var clip = LoadWavCached(tev.wavPath);
                if (clip != null && _voiceSource != null)
                {
                    float offset = t - tev.time;
                    _voiceSource.Stop();
                    _voiceSource.clip = clip;
                    if (offset >= 0f && offset < clip.length - 0.03f)
                    {
                        _voiceSource.time = offset;
                        if (!_paused) _voiceSource.Play();
                    }
                }
            }
            else
            {
                _activeSerif = "";
                _activeSpeaker = "";
                if (_voiceSource != null && _voiceSource.isPlaying) _voiceSource.Stop();
            }
        }

        // Apply voice RMS lip-sync only onto the active speaker (don't clobber non-speakers' open-mouth facial clips)
        int speakingChar3d = foundTalk >= 0 ? events[foundTalk].char3dId : -1;
        if (speakingChar3d >= 0 && _mcActors.TryGetValue(speakingChar3d, out var spkAct) &&
            spkAct.faceSmr != null && spkAct.mouthBlendIdx >= 0)
        {
            spkAct.faceSmr.SetBlendShapeWeight(spkAct.mouthBlendIdx, !_paused ? _voiceRms * 85f : 0f);
        }

        // 3. BGM + SE + Screen Fade (proper ScreenFadeEvent RGBA + MCTimeline FadeClip ramp in/out)
        int foundBgm = -1;
        Color curFade = new Color(0f, 0f, 0f, 0f);
        for (int i = 0; i < events.Length; i++)
        {
            var ev = events[i];
            if (ev.time > t) continue;
            if (ev.kind == "bgm")
                foundBgm = ev.stop ? -1 : i;
            else if (ev.kind == "se" && !isSeek && i > _lastFiredSeIdx && t - ev.time < 0.35f)
            {
                _lastFiredSeIdx = i;
                var seClip = LoadWavCached(ev.wavPath);
                if (seClip != null && _seSource != null && !_paused)
                    _seSource.PlayOneShot(seClip, _muted ? 0f : _volume * 0.75f);
            }
            else if (ev.kind == "fade")
            {
                Color targetCol = new Color(ev.colorR, ev.colorG, ev.colorB, ev.colorA);
                if (string.Equals(ev.fadeStyle, "clip", StringComparison.OrdinalIgnoreCase))
                {
                    float endT = ev.time + Mathf.Max(0.1f, ev.duration);
                    if (t <= endT)
                    {
                        float tr = Mathf.Max(0.05f, Mathf.Min(ev.fadeTransition > 0f ? ev.fadeTransition : 0.5f, ev.duration * 0.5f));
                        float aIn = Mathf.Clamp01((t - ev.time) / tr);
                        float aOut = Mathf.Clamp01((endT - t) / tr);
                        float a = Mathf.Min(aIn, aOut) * targetCol.a;
                        curFade = new Color(targetCol.r, targetCol.g, targetCol.b, a);
                    }
                }
                else
                {
                    float dur = Mathf.Max(0.05f, ev.duration);
                    float u = Mathf.Clamp01((t - ev.time) / dur);
                    curFade = Color.Lerp(curFade, targetCol, u);
                }
            }
        }
        _fadeColor = curFade;

        if (isSeek)
        {
            _lastFiredSeIdx = -1;
            for (int i = 0; i < events.Length; i++)
                if (events[i].kind == "se" && events[i].time <= t) _lastFiredSeIdx = i;
        }

        if (foundBgm != _activeBgmIdx)
        {
            _activeBgmIdx = foundBgm;
            if (foundBgm >= 0 && _bgmSource != null)
            {
                var bclip = LoadWavCached(events[foundBgm].wavPath);
                if (bclip != null)
                {
                    _bgmSource.Stop();
                    _bgmSource.clip = bclip;
                    _bgmSource.loop = true;
                    if (!_paused) _bgmSource.Play();
                }
            }
            else if (_bgmSource != null)
            {
                _bgmSource.Stop();
            }
        }
    }

    // =========================================================================
    // Music & Connect Live Chapter (PlayableDirector + 6-Bundle TimelineAssets)
    // =========================================================================
    private void SetupTimelineChapter(VlChapterConfig ch)
    {
        bool isConnect = ch.kind == "connect_music";

        // Spawn characters with exact per-slot formation index.
        // CRITICAL: For standard VL music, characters MUST start at (0,0,0) with identity rotation
        // matching MusicVideoManager.BindObjects so root-bone choreography aligns 1:1 with MusicItem instruments!
        if (ch.characters != null)
        {
            int n = ch.characters.Length;
            for (int i = 0; i < n; i++)
            {
                var cm = BuildCharacterV2(ch.characters[i], _charRoot.transform, i);
                if (cm == null) continue;
                cm.gameObject.name = TimelineTrackNames.GetCharacterTrackName(i, false);
                if (isConnect)
                {
                    float spacing = 1.55f;
                    float x = (i - (n - 1) * 0.5f) * spacing;
                    cm.transform.localPosition = new Vector3(x, 0f, 0f);
                    cm.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
                }
                else
                {
                    cm.transform.localPosition = Vector3.zero;
                    cm.transform.localRotation = Quaternion.identity;
                }
                _musicChars.Add(cm);
            }
        }

        // Instantiate official MainCamera_MV prefab for [C] Stage Director Cam (falls back to clean camera)
        GameObject dirCamRoot = null;
        var mvCamPrefab = Resources.Load<GameObject>("Core/Common/Camera/MainCamera_MV");
        if (mvCamPrefab != null)
        {
            dirCamRoot = Instantiate(mvCamPrefab, _charRoot.transform, false);
            dirCamRoot.name = "MainCamera_MV";
            _directorCam = dirCamRoot.GetComponentInChildren<Camera>(true);
            _directorPostEffect = dirCamRoot.GetComponentInChildren<PostEffectV2>(true);
        }
        if (_directorCam == null)
        {
            dirCamRoot = new GameObject("VLDirectorCamera");
            dirCamRoot.transform.SetParent(_charRoot.transform, false);
            _directorCam = dirCamRoot.AddComponent<Camera>();
            _directorCam.fieldOfView = 45f;
            _directorCam.nearClipPlane = 0.05f;
            _directorCam.farClipPlane = 500f;
        }
        _directorCam.clearFlags = CameraClearFlags.SolidColor;
        _directorCam.backgroundColor = new Color(0.03f, 0.04f, 0.08f, 1f);
        _directorCam.cullingMask = ~0;
        var dUrp = _directorCam.GetComponent<UniversalAdditionalCameraData>() ?? _directorCam.gameObject.AddComponent<UniversalAdditionalCameraData>();
        dUrp.renderPostProcessing = false;
        dUrp.antialiasing = AntialiasingMode.None;
        if (_directorPostEffect != null)
        {
            try
            {
                dUrp.SetRenderer(5);
                _directorPostEffect.Setup(default, RenderingQuality.High);
                _directorPostEffect.Reset();
                _directorPostEffect.SetAntiAliasing(AntialiasingMode.None);
                _directorPostEffect.enabled = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[VirtualLiveViewer] DirectorCam PostEffectV2.Setup warning: {ex.Message}");
                try { dUrp.SetRenderer(0); } catch { }
            }
        }
        _directorCam.enabled = false;

        // Build EXACT Timeline binding dictionary (ZERO off-by-one shift, ZERO gender clobbering!)
        var bindings = new Dictionary<string, UnityEngine.Object>(StringComparer.OrdinalIgnoreCase);
        if (_mainStageObj != null)
        {
            bindings["Stage"] = _mainStageObj;
            foreach (var cg in _mainStageObj.GetComponentsInChildren<ControlGroupBase>(true))
                bindings[cg.name] = cg;
        }
        for (int i = 0; i < _stageDecoObjs.Count; i++)
        {
            bindings[$"StageDecoration{i}"] = _stageDecoObjs[i];
            if (i == 0) bindings["StageDecoration"] = _stageDecoObjs[i];
            foreach (var cg in _stageDecoObjs[i].GetComponentsInChildren<ControlGroupBase>(true))
                bindings[cg.name] = cg;
        }
        if (_musicExtensionObj != null)
        {
            bindings["MusicExtension"] = _musicExtensionObj;
            foreach (var cg in _musicExtensionObj.GetComponentsInChildren<ControlGroupBase>(true))
                bindings[cg.name] = cg;
        }
        int spawnedItems = 0;
        for (int i = 0; i < _musicChars.Count; i++)
        {
            var cm = _musicChars[i];
            var cfg = (ch.characters != null && i < ch.characters.Length) ? ch.characters[i] : null;
            bool isMale = cfg != null && cfg.isMale;
            string baseKey = TimelineTrackNames.GetCharacterTrackName(i, false); // Character0, Character1...
            bindings[baseKey] = cm.gameObject;
            bindings[baseKey + "_MV"] = cm.gameObject;
            bindings[baseKey + (isMale ? "_Male" : "_Female")] = cm.gameObject;
            bindings[baseKey + (isMale ? "_Male_MV" : "_Female_MV")] = cm.gameObject;
            bindings[$"Water Eye Track {i}"] = cm;
            bindings[$"Spring Bone Control Track {i}"] = cm;

            // Spawn MusicItemModel instruments/props (guitars, bass, drums, mics, etc.) matching MusicVideoManager.BindObjects
            if (cfg != null && cfg.musicItems != null && cfg.musicItems.Length > 0)
            {
                float heightMeters = Mathf.Max(1.0f, cfg.heightCm) * 0.01f;
                for (int m = 0; m < cfg.musicItems.Length; m++)
                {
                    var mi = cfg.musicItems[m];
                    if (mi == null || mi.id <= 0) continue;
                    string itemDir = $"{OnDemandRoot}live_pv/model/music_item/{mi.id:D4}";
                    var itemPrefab = LoadAsset<GameObject>(itemDir + "/item.prefab") ?? FindFirstAssetInFolder<GameObject>(itemDir);
                    if (itemPrefab == null)
                    {
                        Debug.LogWarning($"[VirtualLiveViewer] Missing MusicItem prefab id={mi.id:D4} at {itemDir}");
                        continue;
                    }
                    string itemKey = $"MusicItem{i}_{m}";
                    var itemGo = Instantiate(itemPrefab, _charRoot.transform, false);
                    itemGo.name = itemKey;
                    var itemCloned = new HashSet<Material>();
                    CloneCharacterMaterials(itemGo, itemCloned);
                    RebindObjectMaterials(itemGo);

                    var mim = itemGo.GetComponent<MusicItemModel>() ?? itemGo.AddComponent<MusicItemModel>();
                    try { mim.FormationId = i; } catch { }
                    try { mim.Setup(heightMeters, cm.HeelOffset); } catch (Exception ex) { Debug.LogWarning($"[VirtualLiveViewer] MusicItem.Setup({itemKey}): {ex.Message}"); }
                    try { mim.SetUseNonDefaultShader(mi.useNonDefaultShader); } catch { }
                    SetLayerRecursive(itemGo, LayerID.LiveMV);
                    try { _musicItemStartMethod?.Invoke(mim, null); } catch { }

                    _musicItems.Add(mim);
                    spawnedItems++;
                    bindings[itemKey] = itemGo;
                    bindings[itemKey + "_MV"] = itemGo;
                    bindings[itemKey + "_Opacity"] = mim;
                    bindings[itemKey + "_UvScroll"] = mim;
                    bindings[TimelineTrackNames.GetMusicItemScaleOverrideTrackName(i, m)] = mim;
                }
            }
        }
        if (spawnedItems > 0)
            Debug.Log($"[VirtualLiveViewer] Spawned {spawnedItems} MusicItem(s) for '{ch.title}'.");
        RegisterCopyTransforms(_charRoot.transform, _chapterRoot.transform);

        if (_sekaiGlobalSettings != null)
        {
            bindings["GlobalSettings"] = _sekaiGlobalSettings.gameObject;
            bindings["SekaiGlobalSettings"] = _sekaiGlobalSettings.gameObject;
        }
        if (_ambientLight != null)
        {
            bindings["AmbientLight"] = _ambientLight.gameObject;
            bindings["StageAmbientLight"] = _ambientLight.gameObject;
        }
        if (_dirLight != null) bindings["DirectionalLight"] = _dirLight.gameObject;
        if (_spotLight != null) bindings["GlobalSpotLight"] = _spotLight;
        if (_shadowLight != null)
        {
            bindings["SekaiGlobalCharacterShadowLight"] = _shadowLight.gameObject;
            bindings["SekaiGlobalCharacterShadowLight_VL"] = _shadowLight.gameObject;
        }
        if (_flareLight != null) bindings["FlareLight"] = _flareLight.gameObject;

        for (int i = 0; i < _charAmbientLights.Count; i++)
        {
            var go = _charAmbientLights[i].gameObject;
            bindings[TimelineTrackNames.GetCharacterAmbientLightName(i, false)] = go;
            bindings[$"CharacterAmbientLight{i}"] = go;
        }
        for (int i = 0; i < _rimLights.Count; i++)
        {
            var go = _rimLights[i].gameObject;
            bindings[TimelineTrackNames.GetCharacterRimLightName(i, false)] = go;
            if (i == 0) bindings["CharacterRimLight"] = go;
        }
        for (int i = 0; i < _stagePointLights.Count; i++)
            bindings[$"StagePointLight{i}"] = _stagePointLights[i];

        bindings["MainCamera"] = dirCamRoot;
        bindings["Camera"] = dirCamRoot;
        if (_directorPostEffect != null)
        {
            string[] peTracks = {
                "Sekai Dof Track", "Legacy Bloom Track", "Light Overlay Track", "Incident Light Track",
                "Saturation Track", "Fade Out Track", "Vignette Track", "Lut Track"
            };
            for (int i = 0; i < peTracks.Length; i++)
                bindings[peTracks[i]] = _directorPostEffect;
        }

        // Collect all timeline bundles (all 6 base 3DMV/VL bundles + optional V2 VL override OR Connect Live timeline)
        var tlBundleList = new List<string>();
        if (ch.timelineBundles != null && ch.timelineBundles.Length > 0)
            tlBundleList.AddRange(ch.timelineBundles);
        else if (!string.IsNullOrEmpty(ch.timelineBundle))
            tlBundleList.Add(ch.timelineBundle);

        // Check if any VL timeline override bundle already embeds its own character_timeline (LiveState.cs:133)
        bool vlHasCharTimeline = false;
        for (int bIdx = 0; bIdx < tlBundleList.Count; bIdx++)
        {
            string normPath = tlBundleList[bIdx].Replace('\\', '/').ToLowerInvariant();
            if (!normPath.Contains("virtual_live/timeline/")) continue;
            var tlAb = GetLoadedBundle(tlBundleList[bIdx]);
            if (tlAb == null) continue;
            var tls = tlAb.LoadAllAssets<TimelineAsset>();
            for (int t = 0; t < tls.Length; t++)
            {
                if (tls[t] != null && tls[t].name.Equals("character_timeline", StringComparison.OrdinalIgnoreCase))
                {
                    vlHasCharTimeline = true;
                    break;
                }
            }
        }

        bool hasCameraTrack = false;
        double maxTimelineDur = 0.0;
        double charTimelineDur = 0.0;

        for (int bIdx = 0; bIdx < tlBundleList.Count; bIdx++)
        {
            string normPath = tlBundleList[bIdx].Replace('\\', '/').ToLowerInvariant();
            if (vlHasCharTimeline && normPath.EndsWith("/character", StringComparison.Ordinal))
                continue;

            var tlAb = GetLoadedBundle(tlBundleList[bIdx]);
            if (tlAb == null) continue;
            var timelines = tlAb.LoadAllAssets<TimelineAsset>();
            for (int tIdx = 0; tIdx < timelines.Length; tIdx++)
            {
                var tl = timelines[tIdx];
                if (tl == null) continue;
                var dirGo = new GameObject($"Director_{bIdx}_{tl.name}");
                dirGo.transform.SetParent(_chapterRoot.transform, false);
                var pd = dirGo.AddComponent<PlayableDirector>();
                pd.playOnAwake = false;
                pd.timeUpdateMode = DirectorUpdateMode.Manual;
                pd.playableAsset = tl;

                bool isEffectTl = tl.name.IndexOf("effect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  normPath.EndsWith("/effect", StringComparison.Ordinal);
                bool isCharTl = tl.name.IndexOf("character", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                normPath.EndsWith("/character", StringComparison.Ordinal);

                foreach (var output in tl.outputs)
                {
                    var track = output.sourceObject as TrackAsset;
                    if (track == null) continue;
                    string tname = track.name ?? "";
                    if (tname.Equals("MainCamera", StringComparison.OrdinalIgnoreCase) || tname.Equals("Camera", StringComparison.OrdinalIgnoreCase))
                        hasCameraTrack = true;

                    // Pre-rebind embedded particle/effect/mesh prefabs BEFORE RebuildGraph instantiates them
                    if (track is Sekai.LivePerformance.EffectTrack effTrack)
                    {
                        foreach (var clip in effTrack.GetClips())
                        {
                            var ec = clip.asset as Sekai.LivePerformance.EffectClip;
                            if (ec != null && ec.template != null && ec.template.prefab != null)
                                RebindObjectMaterials(ec.template.prefab);
                        }
                    }
                    else if (track is LiveEffectTrack liveEffTrack)
                    {
                        foreach (var clip in liveEffTrack.GetClips())
                        {
                            var lec = clip.asset as LiveEffectClip;
                            if (lec != null && lec.template != null && lec.template.prefab != null)
                                RebindObjectMaterials(lec.template.prefab);
                        }
                    }
                    else if (track is Sekai.LivePerformance.MeshTrack meshTrack)
                    {
                        foreach (var clip in meshTrack.GetClips())
                        {
                            var mc = clip.asset as Sekai.LivePerformance.MeshClip;
                            if (mc != null && mc.template != null && mc.template.prefab != null)
                                RebindObjectMaterials(mc.template.prefab);
                        }
                    }

                    if (bindings.TryGetValue(tname, out var target) && target != null)
                    {
                        var bindObj = ResolveTrackBindingObject(output.outputTargetType, target);
                        if (bindObj != null)
                            pd.SetGenericBinding(track, bindObj);
                    }
                    else if (_directorPostEffect != null && output.outputTargetType != null &&
                             output.outputTargetType.IsAssignableFrom(_directorPostEffect.GetType()))
                    {
                        pd.SetGenericBinding(track, _directorPostEffect);
                    }
                }

                if (isEffectTl)
                {
                    try
                    {
                        var effMgr = dirGo.AddComponent<LiveEffectTimelineManager>();
                        effMgr.IsSwitchExecutable = false;
                        effMgr.Setup(false, -1);
                    }
                    catch { }
                }

                try
                {
                    pd.RebuildGraph();

                    // Bind clip targets/parents BEFORE Play() so MeshBehaviour.targetScale is Vector3.one
                    // even if a MeshClip starts at t=0.0 (matching MusicVideoManager.BindClipObjects)
                    foreach (var output in tl.outputs)
                    {
                        if (output.sourceObject is Sekai.LivePerformance.EffectTrack effTrack)
                        {
                            _activeEffectTracks.Add(effTrack);
                            foreach (var clip in effTrack.GetClips())
                            {
                                var ec = clip.asset as Sekai.LivePerformance.EffectClip;
                                if (ec == null) continue;
                                var eb = ec.Behaviour;
                                if (eb != null)
                                {
                                    Transform effParent = (!isConnect && _stageRoot != null) ? _stageRoot.transform : _chapterRoot.transform;
                                    if (eb.characterID >= 0 && eb.characterID < _musicChars.Count && _musicChars[eb.characterID] != null && _musicChars[eb.characterID].PositionNote != null)
                                        effParent = _musicChars[eb.characterID].PositionNote;
                                    try { eb.SetParent(effParent); } catch { }
                                }
                                if (ec.EffectObject != null)
                                {
                                    RebindObjectMaterials(ec.EffectObject);
                                    SetLayerRecursive(ec.EffectObject, LayerID.LiveMV);
                                }
                            }
                        }
                        else if (output.sourceObject is Sekai.LivePerformance.MeshTrack meshTrack)
                        {
                            foreach (var clip in meshTrack.GetClips())
                            {
                                var mc = clip.asset as Sekai.LivePerformance.MeshClip;
                                if (mc == null || mc.Behaviour == null) continue;
                                var mb = mc.Behaviour;
                                Transform meshTarget = (!isConnect && _stageRoot != null) ? _stageRoot.transform : _chapterRoot.transform;
                                if (mb.characterID >= 0 && mb.characterID < _musicChars.Count && _musicChars[mb.characterID] != null && _musicChars[mb.characterID].PositionNote != null)
                                    meshTarget = _musicChars[mb.characterID].PositionNote;
                                try { mb.SetTarget(meshTarget, Vector3.one); } catch { }
                                if (_meshBehaviourGoField != null)
                                {
                                    var meshGo = _meshBehaviourGoField.GetValue(mb) as GameObject;
                                    if (meshGo != null)
                                    {
                                        RebindObjectMaterials(meshGo);
                                        SetLayerRecursive(meshGo, LayerID.LiveMV);
                                    }
                                }
                            }
                        }
                    }

                    // CRITICAL: Play() on a DirectorUpdateMode.Manual director fires OnGraphStart()
                    // on AmbientLightMixerBehaviour & FogMixerBehaviour while keeping time 100% manual!
                    pd.Play();
                    pd.time = 0.0;
                    pd.Evaluate();
                    _directors.Add(pd);
                    if (tl.duration > maxTimelineDur) maxTimelineDur = tl.duration;
                    if (isCharTl && tl.duration > charTimelineDur) charTimelineDur = tl.duration;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[VirtualLiveViewer] Director '{tl.name}' init warning: {ex.Message}");
                }
            }
        }

        // For Connect Live chapters whose mocap was live-streamed (no character AnimationTrack in timeline),
        // play a natural wait/idle clip instead of leaving characters frozen in T-pose.
        if (isConnect && _musicChars.Count > 0)
        {
            bool anyCharAnimTrack = false;
            for (int d = 0; d < _directors.Count && !anyCharAnimTrack; d++)
            {
                var tlA = _directors[d] != null ? _directors[d].playableAsset as TimelineAsset : null;
                if (tlA == null) continue;
                foreach (var o in tlA.outputs)
                {
                    string sn = o.streamName ?? "";
                    if (sn.StartsWith("Character", StringComparison.OrdinalIgnoreCase) &&
                        !sn.Contains("AmbientLight") && !sn.Contains("RimLight") && !sn.Contains("Monitor"))
                    {
                        anyCharAnimTrack = true;
                        break;
                    }
                }
            }
            if (!anyCharAnimTrack)
            {
                AnimationClip waitMale = null, waitFemale = null;
                foreach (var kv in _loadedBundles)
                {
                    string kl = kv.Key.Replace('\\', '/').ToLowerInvariant();
                    if (kl.EndsWith("/m_apose_wait_01", StringComparison.Ordinal) || kl.EndsWith("/m_normal_wait_01", StringComparison.Ordinal))
                    {
                        LoadMotionClipsFromBundle(kv.Key, out var ci, out var cl, out _);
                        waitMale = cl ?? ci;
                    }
                    else if (kl.EndsWith("/w_normal_wait_01", StringComparison.Ordinal))
                    {
                        LoadMotionClipsFromBundle(kv.Key, out var ci, out var cl, out _);
                        waitFemale = cl ?? ci;
                    }
                }
                for (int i = 0; i < _musicChars.Count; i++)
                {
                    var cm = _musicChars[i];
                    var cfg = (ch.characters != null && i < ch.characters.Length) ? ch.characters[i] : null;
                    var anim = cm != null ? cm.GetComponentInChildren<Animator>(true) : null;
                    var idleClip = (cfg != null && cfg.isMale) ? (waitMale ?? waitFemale) : (waitFemale ?? waitMale);
                    if (anim != null && idleClip != null)
                    {
                        var g = PlayableGraph.Create($"ConnectIdle_{i}");
                        g.SetTimeUpdateMode(DirectorUpdateMode.GameTime);
                        var cp = AnimationClipPlayable.Create(g, idleClip);
                        cp.SetApplyFootIK(false);
                        var output = AnimationPlayableOutput.Create(g, "Idle", anim);
                        output.SetSourcePlayable(cp);
                        g.Play();
                        _connectIdleGraphs.Add(g);
                    }
                }
            }
        }

        // Sweep any embedded/runtime materials instantiated by timelines or particle prefabs (e.g. 0133_001)
        RebindAllLoadedMaterials();

        if (!hasCameraTrack && dirCamRoot != null)
        {
            Destroy(dirCamRoot);
            _directorCam = null;
            _directorPostEffect = null;
        }

        var mainClip = LoadWavCached(ch.audioPath);
        if (mainClip != null && _musicSource != null)
        {
            _musicSource.clip = mainClip;
            _musicSource.time = 0f;
            _musicSource.Play();
            if (mainClip.length > 1f) _duration = mainClip.length;
        }
        else if (charTimelineDur > 1.0)
            _duration = (float)charTimelineDur;
        else if (maxTimelineDur > 1.0)
            _duration = (float)maxTimelineDur;

        var audClip = LoadWavCached(ch.audienceAudioPath);
        if (audClip != null && _audienceSource != null)
        {
            _audienceSource.clip = audClip;
            _audienceSource.time = 0f;
            _audienceSource.Play();
        }
    }

    private static UnityEngine.Object ResolveTrackBindingObject(Type targetType, UnityEngine.Object candidate)
    {
        if (candidate == null) return null;
        if (targetType == null || targetType.IsInstanceOfType(candidate)) return candidate;
        var go = candidate as GameObject ?? (candidate as Component)?.gameObject;
        if (go == null) return null;
        if (targetType == typeof(GameObject)) return go;
        if (typeof(Component).IsAssignableFrom(targetType))
        {
            var comp = go.GetComponent(targetType) ?? go.GetComponentInChildren(targetType, true);
            if (comp != null) return comp;
            if (targetType == typeof(Animator)) return go.AddComponent<Animator>();
        }
        return null;
    }

    private void UpdateTimelinePlayback(float t, float dt, bool isSeek)
    {
        if (!isSeek && !_paused && _musicSource != null && _musicSource.clip != null && _musicSource.isPlaying)
        {
            float audioT = _musicSource.time;
            if (Mathf.Abs(audioT - _time) > 0.12f)
                _time = audioT;
            t = _time;
        }
        else if (isSeek)
        {
            if (_musicSource != null && _musicSource.clip != null)
            {
                _musicSource.time = Mathf.Clamp(t, 0f, Mathf.Max(0f, _musicSource.clip.length - 0.05f));
                if (!_paused && !_musicSource.isPlaying) _musicSource.Play();
            }
            if (_audienceSource != null && _audienceSource.clip != null)
            {
                _audienceSource.time = Mathf.Clamp(t, 0f, Mathf.Max(0f, _audienceSource.clip.length - 0.05f));
                if (!_paused && !_audienceSource.isPlaying) _audienceSource.Play();
            }
        }

        for (int i = 0; i < _connectIdleGraphs.Count; i++)
        {
            if (_connectIdleGraphs[i].IsValid())
            {
                try { _connectIdleGraphs[i].Destroy(); } catch { }
            }
        }
        _connectIdleGraphs.Clear();

        for (int i = 0; i < _directors.Count; i++)
        {
            var pd = _directors[i];
            if (pd == null) continue;
            try
            {
                pd.time = t;
                pd.Evaluate();
            }
            catch { }
        }
    }
}
