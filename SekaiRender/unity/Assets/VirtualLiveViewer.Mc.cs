using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Sekai;
using Sekai.Constants;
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
        public int characterId;
        public int formationId;
        public string displayName;
        public Transform moverRoot;
        public CharacterModel model;
        public Animator animator;
        public Transform headBone;
        public Transform neckBone;
        public float curLookYaw;
        public float curLookPitch;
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
        public AnimationClip clipOut;
        public AnimationClip prevClip;
        public bool prevClipLoops;
        public AnimationClipPlayable motionPlayable;
        public AnimationClipPlayable prevMotionPlayable;
        public float crossfadeElapsed = 1f;
        public float crossfadeDuration = 0.50f;
        public string activeFacialBundle;
        public SkinnedMeshRenderer faceSmr;
        public int mouthBlendIdx = -1;
        public bool spawned;
    }

    private sealed class McStagePropState
    {
        public GameObject go;
        public float spawnTime;
    }

    private readonly Dictionary<int, McActorState> _mcActors = new Dictionary<int, McActorState>();
    private readonly List<McStagePropState> _mcStageProps = new List<McStagePropState>();
    private readonly List<PlayableDirector> _directors = new List<PlayableDirector>();
    private readonly List<TrackAsset> _mutedDuplicateTracks = new List<TrackAsset>();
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
        _mcStageProps.Clear();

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

        for (int i = 0; i < _mutedDuplicateTracks.Count; i++)
        {
            if (_mutedDuplicateTracks[i] != null)
                _mutedDuplicateTracks[i].muted = false;
        }
        _mutedDuplicateTracks.Clear();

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
        _renderCharAmbientLights.Clear();
        _renderStageAmbientLight = null;
        _renderGlobalSettings = null;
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

        // All Virtual Live & Connect Live stages author stage front at -Z facing +Z audience stands,
        // so rotating 180 deg puts the stage directly in front of our -Z audience Pit camera.
        SpawnStageForChapter(_chapter, rotate180: true);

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
                    if (ev.kind == "lookat")
                    {
                        ev.x = dp.x;
                        ev.y = dp.y > 0.01f ? dp.y : 1.35f;
                        ev.z = dp.z;
                    }
                    else
                    {
                        ev.hasDirectionPos = true;
                        ev.dirX = dp.x;
                        ev.dirZ = dp.z;
                    }
                }
            }
        }

        // Pre-instantiate MC stage props (instruments on stands, drums, keyboards, pianos) under _stageRoot (rotated 180 deg, matching Sekai StageManager.SpawnStageObject)
        if (ch.events != null && _stageRoot != null)
        {
            for (int i = 0; i < ch.events.Length; i++)
            {
                var ev = ch.events[i];
                if (ev.kind != "stage_object" || string.IsNullOrEmpty(ev.objectBundle)) continue;
                var propGo = InstantiateFirstPrefabFromBundle(ev.objectBundle, _stageRoot.transform);
                if (propGo == null) continue;
                propGo.name = $"McStageProp_{i}_{ev.objectKey}";
                propGo.transform.localPosition = new Vector3(ev.x, ev.y, ev.z);
                propGo.transform.localEulerAngles = new Vector3(0f, ev.rotY, 0f);
                float sc = ev.objectScale > 0.01f ? ev.objectScale : 1f;
                propGo.transform.localScale = new Vector3(sc, sc, sc);
                propGo.SetActive(false);
                _spawnedStageObjects.Add(propGo);
                _mcStageProps.Add(new McStagePropState { go = propGo, spawnTime = ev.time });
            }
            if (_mcStageProps.Count > 0)
                Debug.Log($"[VirtualLiveViewer] Prepared {_mcStageProps.Count} MC stage object(s).");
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

                var anim = cm.GetComponentInChildren<Animator>(true);
                Transform headBone = null;
                Transform neckBone = null;
                if (anim != null && anim.isHuman)
                {
                    try { headBone = anim.GetBoneTransform(HumanBodyBones.Head); } catch { }
                    try { neckBone = anim.GetBoneTransform(HumanBodyBones.Neck); } catch { }
                }
                if (headBone == null) headBone = FindTransformByName(cm.transform, "Head");
                if (neckBone == null) neckBone = FindTransformByName(cm.transform, "Neck");

                var state = new McActorState
                {
                    char3dId = c.character3dId,
                    characterId = c.characterId,
                    formationId = i,
                    displayName = string.IsNullOrEmpty(c.name) ? $"Char {c.characterId}" : c.name,
                    moverRoot = moverGo.transform,
                    model = cm,
                    animator = anim,
                    headBone = headBone,
                    neckBone = neckBone,
                    spawned = false,
                };
                if (state.animator != null) state.animator.applyRootMotion = false;
                FindMouthBlendShape(cm.gameObject, out state.faceSmr, out state.mouthBlendIdx);
                moverGo.SetActive(false);
                _mcActors[c.character3dId] = state;
            }
        }

        // In MC mode no music MeshTrack is animating concert spotlight cones / additive lens-flare quads,
        // so hide idle stage beam/flare renderers (while keeping all opaque lamp housings & trusses intact).
        HideIdleMcStageLightBeams(_mainStageObj);
        for (int i = 0; i < _stageDecoObjs.Count; i++)
            HideIdleMcStageLightBeams(_stageDecoObjs[i]);

        UpdateMcPlayback(0f, 0f, isSeek: true);
    }

    private static void HideIdleMcStageLightBeams(GameObject root)
    {
        if (root == null) return;
        var rends = root.GetComponentsInChildren<Renderer>(true);
        for (int i = 0; i < rends.Length; i++)
        {
            var r = rends[i];
            if (r == null) continue;
            var mats = r.sharedMaterials;
            if (mats == null || mats.Length == 0) continue;
            bool allBeams = true;
            for (int m = 0; m < mats.Length; m++)
            {
                var mat = mats[m];
                if (mat == null) { allBeams = false; break; }
                string mn = (mat.name ?? "").ToLowerInvariant();
                string sn = mat.shader != null ? (mat.shader.name ?? "").ToLowerInvariant() : "";
                bool isBeamMat =
                    mn.StartsWith("spotlight_m", StringComparison.Ordinal) ||
                    mn.StartsWith("flarelight_m", StringComparison.Ordinal) ||
                    mn.Contains("flare_color_add") ||
                    sn.Contains("meshflarepara");
                if (!isBeamMat)
                {
                    allBeams = false;
                    break;
                }
            }
            if (allBeams)
                r.enabled = false;
        }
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

    private void LoadMotionClipsFromBundle(string bundlePath, out AnimationClip clipIn, out AnimationClip clipLoop, out AnimationClip clipOut, out bool hasLoopClip)
    {
        clipIn = null;
        clipLoop = null;
        clipOut = null;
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
            else if (n.Contains("motion_out")) clipOut = clips[i];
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

        bool hadPrevMotion = act.motionPlayable.IsValid();
        AnimationClip prevActiveClip = act.playingMotionIn ? (act.clipIn ?? act.clipLoop) : act.clipLoop;
        bool prevActiveLoops = !act.playingMotionIn && act.hasLoopClip;

        if (bundleChanged)
        {
            act.activeMotionBundle = motionBundle;
            act.activeMotionStartT = motionStartT;
            LoadMotionClipsFromBundle(motionBundle, out act.clipIn, out act.clipLoop, out act.clipOut, out act.hasLoopClip);
        }

        // Deterministically pick clipIn vs clipLoop and exact time from localElapsed (supports forward & backward scrub!).
        // 1. When transitioning back to a *_wait_* idle pose from another active motion, enter directly into motion_loop
        //    with a smooth 0.50s crossfade (skipping the stiff A-pose reset frame at the start of *_wait_*/motion_in!).
        // 2. If a gesture bundle has NO native motion_loop clip (e.g. w_cool_nod_01, m_cool_nob_01),
        //    clamp at the end of motion_in so the actor holds their ending pose cleanly instead of warping back to 0.00s.
        if (!string.IsNullOrEmpty(act.activeMotionBundle) && (act.clipIn != null || act.clipLoop != null))
        {
            string bNameLow = Path.GetFileName(act.activeMotionBundle).ToLowerInvariant();
            bool isWaitPose = bNameLow.Contains("_wait_");
            bool skipWaitIn = hadPrevMotion && isWaitPose && act.hasLoopClip;

            float inLen = (!skipWaitIn && act.clipIn != null) ? Mathf.Max(0.01f, act.clipIn.length) : 0f;
            bool shouldPlayIn = !skipWaitIn && (!act.hasLoopClip || (act.clipIn != null && localElapsed < inLen));
            AnimationClip targetClip = shouldPlayIn ? (act.clipIn ?? act.clipLoop) : act.clipLoop;
            float clipTime = shouldPlayIn
                ? Mathf.Clamp(localElapsed, 0f, Mathf.Max(0f, (targetClip != null ? targetClip.length : inLen) - 0.001f))
                : (targetClip != null && targetClip.length > 0.01f ? Mathf.Repeat(Mathf.Max(0f, localElapsed - inLen), targetClip.length) : 0f);

            if (bundleChanged || shouldPlayIn != act.playingMotionIn || !act.motionPlayable.IsValid())
            {
                // Crossfade BOTH on bundle changes (0.50s matching PerformerModel.ChangeMotion) AND on in->loop transitions (0.35s)
                bool doCrossfade = !isSeek && act.motionPlayable.IsValid();
                act.playingMotionIn = shouldPlayIn;

                if (doCrossfade)
                {
                    DisconnectMixerPort(act.motionMixer, 1);
                    var prev = act.motionPlayable;
                    act.motionMixer.DisconnectInput(0);
                    act.graph.Connect(prev, 0, act.motionMixer, 1);
                    act.prevMotionPlayable = prev;
                    act.prevClip = prevActiveClip;
                    act.prevClipLoops = prevActiveLoops;
                    act.crossfadeElapsed = 0f;
                    act.crossfadeDuration = bundleChanged ? 0.50f : 0.35f;
                }
                else
                {
                    DisconnectMixerPort(act.motionMixer, 0);
                    DisconnectMixerPort(act.motionMixer, 1);
                    act.prevMotionPlayable = default;
                    act.prevClip = null;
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

            // Advance smoothstep crossfade weights while keeping outgoing clip time clamped inside its valid duration
            if (act.prevMotionPlayable.IsValid() && act.crossfadeElapsed < act.crossfadeDuration)
            {
                float stepDt = Mathf.Max(0f, dt);
                double nextPrevT = act.prevMotionPlayable.GetTime() + stepDt;
                if (act.prevClip != null && act.prevClip.length > 0.01f)
                {
                    nextPrevT = act.prevClipLoops
                        ? (nextPrevT % act.prevClip.length)
                        : Math.Min(nextPrevT, act.prevClip.length - 0.001);
                }
                act.prevMotionPlayable.SetTime(nextPrevT);
                act.crossfadeElapsed += stepDt;
                float u = Mathf.Clamp01(act.crossfadeElapsed / Mathf.Max(0.05f, act.crossfadeDuration));
                float wNew = u * u * (3f - 2f * u); // cubic smoothstep
                act.motionMixer.SetInputWeight(0, wNew);
                act.motionMixer.SetInputWeight(1, 1f - wNew);
                if (u >= 1f)
                {
                    DisconnectMixerPort(act.motionMixer, 1);
                    act.prevMotionPlayable = default;
                    act.prevClip = null;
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
                        rotY = (ev.hasDirectionPos && (Mathf.Abs(ev.dirX - pos.x) > 1e-3f || Mathf.Abs(ev.dirZ - pos.z) > 1e-3f))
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
                        float targetRot = (ev.hasDirectionPos && (Mathf.Abs(ev.dirX - dst.x) > 1e-3f || Mathf.Abs(ev.dirZ - dst.z) > 1e-3f))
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
                        float targetRot = (ev.hasDirectionPos && (Mathf.Abs(ev.dirX - pos.x) > 1e-3f || Mathf.Abs(ev.dirZ - pos.z) > 1e-3f))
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

        // 1b. Toggle MC stage props deterministically (instruments on stands, drums, keyboards, pianos)
        for (int i = 0; i < _mcStageProps.Count; i++)
        {
            var prop = _mcStageProps[i];
            if (prop.go == null) continue;
            bool shouldShow = t >= prop.spawnTime;
            if (prop.go.activeSelf != shouldShow)
                prop.go.SetActive(shouldShow);
        }

        // 1c. Apply smooth head/neck LookAt after all actors have updated their transforms & animations
        foreach (var kv in _mcActors)
        {
            var act = kv.Value;
            if (!act.spawned || act.moverRoot == null || (act.headBone == null && act.neckBone == null))
                continue;

            VlMcEvent activeLook = null;
            for (int i = 0; i < events.Length; i++)
            {
                var ev = events[i];
                if (ev.kind != "lookat" || ev.char3dId != act.char3dId || ev.time > t) continue;
                if (ev.lookAtType == -1)
                    activeLook = null;
                else if (ev.continuous || t <= ev.time + Mathf.Max(0.05f, ev.duration))
                    activeLook = ev;
                else
                    activeLook = null;
            }

            float targetYaw = 0f;
            float targetPitch = 0f;
            float speedRate = 1f;
            if (activeLook != null)
            {
                speedRate = Mathf.Max(0.3f, activeLook.speedRate);
                if (activeLook.lookAtType == 1)
                {
                    targetYaw = Mathf.Clamp(activeLook.angleY, -55f, 55f);
                    targetPitch = Mathf.Clamp(activeLook.angleX, -25f, 25f);
                }
                else
                {
                    bool hasTargetPos = false;
                    Vector3 worldTarget = Vector3.zero;
                    if (activeLook.lookAtType == 0)
                    {
                        worldTarget = new Vector3(activeLook.x, activeLook.y > 0.01f ? activeLook.y : 1.35f, activeLook.z);
                        hasTargetPos = true;
                    }
                    else if (activeLook.lookAtType == 2)
                    {
                        McActorState targetAct = FindMcActorById(activeLook.targetChar3dId);
                        if (targetAct != null && targetAct != act && targetAct.spawned && targetAct.moverRoot != null)
                        {
                            worldTarget = targetAct.headBone != null
                                ? targetAct.headBone.position
                                : (targetAct.moverRoot.position + Vector3.up * 1.4f);
                            hasTargetPos = true;
                        }
                    }
                    else if (activeLook.lookAtType == 3 && _freeCam != null)
                    {
                        worldTarget = _freeCam.transform.position;
                        hasTargetPos = true;
                    }

                    if (hasTargetPos)
                    {
                        Vector3 headPos = act.headBone != null ? act.headBone.position : (act.moverRoot.position + Vector3.up * 1.4f);
                        Vector3 localDir = act.moverRoot.InverseTransformDirection(worldTarget - headPos);
                        if (localDir.sqrMagnitude > 0.0025f)
                        {
                            targetYaw = Mathf.Clamp(Mathf.Rad2Deg * Mathf.Atan2(localDir.x, localDir.z), -55f, 55f);
                            float horiz = Mathf.Sqrt(localDir.x * localDir.x + localDir.z * localDir.z);
                            targetPitch = Mathf.Clamp(-Mathf.Rad2Deg * Mathf.Atan2(localDir.y, Mathf.Max(0.05f, horiz)), -25f, 25f);
                        }
                    }
                }
            }

            float blend = isSeek ? 1f : (1f - Mathf.Exp(-6f * speedRate * Mathf.Max(0.001f, dt)));
            act.curLookYaw = Mathf.Lerp(act.curLookYaw, targetYaw, blend);
            act.curLookPitch = Mathf.Lerp(act.curLookPitch, targetPitch, blend);

            if (Mathf.Abs(act.curLookYaw) > 0.1f || Mathf.Abs(act.curLookPitch) > 0.1f)
            {
                Vector3 upAxis = act.moverRoot.up;
                Vector3 rightAxis = act.moverRoot.right;
                if (act.neckBone != null)
                {
                    Quaternion qNeck = Quaternion.AngleAxis(act.curLookYaw * 0.30f, upAxis) * Quaternion.AngleAxis(act.curLookPitch * 0.30f, rightAxis);
                    act.neckBone.rotation = qNeck * act.neckBone.rotation;
                }
                if (act.headBone != null)
                {
                    Quaternion qHead = Quaternion.AngleAxis(act.curLookYaw * 0.70f, upAxis) * Quaternion.AngleAxis(act.curLookPitch * 0.70f, rightAxis);
                    act.headBone.rotation = qHead * act.headBone.rotation;
                }
            }
        }

        // 1d. Deterministically evaluate MC LightClip / LightEvent stage & character lighting
        if (_ambientLight != null)
        {
            Color stCol = new Color(0.5f, 0.5f, 0.5f, 1f);
            float stInt = 1f;
            for (int i = 0; i < events.Length; i++)
            {
                var ev = events[i];
                if (ev.kind != "light" || ev.lightTarget != 0 || ev.time > t) continue;
                float u = ev.duration <= 0.001f ? 1f : Mathf.Clamp01((t - ev.time) / ev.duration);
                Color dstCol = new Color(ev.colorR, ev.colorG, ev.colorB, ev.colorA > 0.01f ? ev.colorA : 1f);
                stCol = Color.Lerp(stCol, dstCol, u);
                stInt = Mathf.Lerp(stInt, ev.intensity, u);
            }
            _ambientLight.AmbientColor = stCol;
            _ambientLight.Intensity = stInt;
            _ambientLight.GlowIntensity = stInt;
        }
        if (_charAmbientLights.Count > 0)
        {
            foreach (var kv in _mcActors)
            {
                var act = kv.Value;
                int slot = act.formationId;
                if (slot < 0 || slot >= _charAmbientLights.Count) continue;
                Color cCol = CharacterLightConstants.CHARACTER_AMBIENT_LIGHT_COLOR;
                float cInt = 1f;
                Color rCol = CharacterLightConstants.CHARACTER_RIM_LIGHT_COLOR;
                bool touched = false;
                for (int i = 0; i < events.Length; i++)
                {
                    var ev = events[i];
                    if (ev.kind != "light" || ev.lightTarget != 1 || ev.time > t) continue;
                    if (ev.char3dId != act.char3dId && (ev.char3dId <= 0 || ev.char3dId != act.characterId)) continue;
                    touched = true;
                    float u = ev.duration <= 0.001f ? 1f : Mathf.Clamp01((t - ev.time) / ev.duration);
                    Color dstCol = new Color(ev.colorR, ev.colorG, ev.colorB, 1f);
                    Color dstRim = new Color(ev.rimR, ev.rimG, ev.rimB, 1f);
                    cCol = Color.Lerp(cCol, dstCol, u);
                    cInt = Mathf.Lerp(cInt, ev.intensity, u);
                    rCol = Color.Lerp(rCol, dstRim, u);
                }
                if (touched)
                {
                    _charAmbientLights[slot].Color = cCol;
                    _charAmbientLights[slot].Intensity = cInt;
                    if (slot < _rimLights.Count && _rimLights[slot] != null)
                        _rimLights[slot].Color = rCol;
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

    private McActorState FindMcActorById(int id)
    {
        if (id <= 0) return null;
        if (_mcActors.TryGetValue(id, out var exact))
            return exact;
        foreach (var kv in _mcActors)
        {
            if (kv.Value.characterId == id)
                return kv.Value;
        }
        return null;
    }
}
