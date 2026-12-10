using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Live2D.Cubism.Core;
using Live2D.Cubism.Framework;
using Live2D.Cubism.Framework.Json;
using Live2D.Cubism.Framework.Physics;
using Live2D.Cubism.Rendering;
using Live2D.Cubism.Rendering.Masking;
using Sekai;
using Sekai.Live2D;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

public partial class StoryViewer
{
    private class StoryActor
    {
        public int Character2dId;
        public string CostumeType;
        public string CharMotionKey; // e.g. "v2_19ena" or "19ena"
        public bool IsV2Model;
        public GameObject Root;
        public CubismMoc Moc;
        public CubismModel Model;
        public CubismUpdateController UpdateController;
        public CubismRenderController RenderController;
        public CubismMaskController MaskController;
        public CubismPhysicsController PhysicsController;
        public Animator Animator;

        public PlayableGraph Graph;
        public AnimationLayerMixerPlayable LayerMixer;
        public AnimationMixerPlayable BodyMixer;
        public AnimationMixerPlayable FaceMixer;
        public AnimationClipPlayable BodyPrev;
        public AnimationClipPlayable BodyCur;
        public AnimationClipPlayable FacePrev;
        public AnimationClipPlayable FaceCur;
        public float BodyBlend = 1f;
        public float BodyBlendSpeed = 3f;
        public float FaceBlend = 1f;
        public float FaceBlendSpeed = 5f;
        public bool HasBodyClip;
        public bool HasFaceClip;
        public string CurrentMotionName = "";
        public string CurrentFacialName = "";

        public CubismParameter ParamEyeL;
        public CubismParameter ParamEyeR;
        public CubismParameter ParamMouthOpen;
        public CubismParameter ParamBreath;
        public List<CubismParameter> HandParamsL = new List<CubismParameter>();
        public List<CubismParameter> HandParamsR = new List<CubismParameter>();

        public ScenarioCharacterLayout.Side CurrentSide = ScenarioCharacterLayout.Side.Center;
        public float OffsetX;
        public bool Visible;
        public float Alpha;
        public float TargetAlpha;
        public float AlphaSpeed = 4f;

        public Vector3 PosCurrent;
        public Vector3 PosStart;
        public Vector3 PosTarget;
        public float MoveElapsed = 1f;
        public float MoveDuration = 0.001f;

        public Vector3 ScaleCurrent = Vector3.one;
        public Vector3 ScaleTarget = Vector3.one;

        public float ShakeXTimer;
        public float ShakeYTimer;
        public float BlinkTimer;
        public float BlinkDuration = 0.14f;
        public float BreathPhase;
        public float SmoothedMouth;
        public int BaseSortingOrder;
        public bool IsSpeaking;
        public bool IsHologram;
    }

    private readonly Dictionary<string, AssetBundle> _modelBundles = new Dictionary<string, AssetBundle>(StringComparer.OrdinalIgnoreCase);
    // Scoped motion libraries: per-bundle-key (e.g. "v2_19ena", "19ena", modelName) + separate v2/v1 fallbacks
    private readonly Dictionary<string, Dictionary<string, AnimationClip>> _scopedMotionClips =
        new Dictionary<string, Dictionary<string, AnimationClip>>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AnimationClip> _v2FallbackClips = new Dictionary<string, AnimationClip>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AnimationClip> _v1FallbackClips = new Dictionary<string, AnimationClip>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AnimationClip> _motionClips = new Dictionary<string, AnimationClip>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Live2DBuildMotionMetaData> _motionMetas = new Dictionary<string, Live2DBuildMotionMetaData>(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<int, StoryActor> _actors = new Dictionary<int, StoryActor>();
    private readonly HashSet<int> _speakingCharIds = new HashSet<int>();
    private ScenarioSnippetCharacterLayoutMode.ScenarioCharacterLayoutMode _layoutMode =
        ScenarioSnippetCharacterLayoutMode.ScenarioCharacterLayoutMode.DefaultMode;

    private int _nextActorSortBase = 1000;
    private int _frontSortCursor = 8000;
    private CubismMaskTexture _globalMaskTexture;
    private CommandBuffer _live2dMaskCmd;
    private readonly System.Random _blinkRng = new System.Random(2026);
    private static readonly Regex _charPrefixRx = new Regex(@"^(v2_)?(\d+[a-z]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private void RegisterMotionAssetsFromBundle(AssetBundle ab)
    {
        if (ab == null) return;
        string bName = (ab.name ?? "").ToLowerInvariant();
        string scopeKey = ExtractMotionScopeKey(bName);
        bool isV2 = bName.Contains("v2_");

        if (!_scopedMotionClips.TryGetValue(scopeKey, out var scoped))
        {
            scoped = new Dictionary<string, AnimationClip>(StringComparer.OrdinalIgnoreCase);
            _scopedMotionClips[scopeKey] = scoped;
        }

        foreach (var clip in ab.LoadAllAssets<AnimationClip>())
        {
            if (clip == null || string.IsNullOrEmpty(clip.name)) continue;
            scoped[clip.name] = clip;
            if (isV2)
            {
                if (!_v2FallbackClips.ContainsKey(clip.name)) _v2FallbackClips[clip.name] = clip;
                _motionClips[clip.name] = clip; // prefer v2 in global fallback
            }
            else
            {
                if (!_v1FallbackClips.ContainsKey(clip.name)) _v1FallbackClips[clip.name] = clip;
                if (!_motionClips.ContainsKey(clip.name)) _motionClips[clip.name] = clip;
            }
        }
        foreach (var meta in ab.LoadAllAssets<Live2DBuildMotionMetaData>())
        {
            if (meta != null && !string.IsNullOrEmpty(meta.name) && !_motionMetas.ContainsKey(meta.name))
                _motionMetas[meta.name] = meta;
        }
    }

    private static string ExtractMotionScopeKey(string name)
    {
        string file = Path.GetFileNameWithoutExtension((name ?? "").Replace('\\', '/')).ToLowerInvariant();
        var m = _charPrefixRx.Match(file);
        if (m.Success)
            return m.Value; // e.g. "v2_19ena" or "19ena"
        return file;
    }

    private StoryActor GetOrCreateActor(int char2dId, string costumeType)
    {
        if (_actors.TryGetValue(char2dId, out var existing))
        {
            if (!string.IsNullOrEmpty(costumeType) &&
                !string.Equals(existing.CostumeType, costumeType, StringComparison.OrdinalIgnoreCase) &&
                _modelBundles.ContainsKey(costumeType))
            {
                DestroyActor(existing);
                _actors.Remove(char2dId);
            }
            else
            {
                return existing;
            }
        }

        if (string.IsNullOrEmpty(costumeType))
        {
            if (_scenario != null && _scenario.AppearCharacters != null)
            {
                foreach (var ac in _scenario.AppearCharacters)
                {
                    if (ac.Character2dId == char2dId && !string.IsNullOrEmpty(ac.CostumeType))
                    {
                        costumeType = ac.CostumeType;
                        break;
                    }
                }
            }
        }
        if (string.IsNullOrEmpty(costumeType))
            return null;

        AssetBundle modelAb = ResolveModelBundle(costumeType);
        if (modelAb == null)
        {
            Debug.LogWarning($"[StoryViewer] Live2D model bundle missing for char2d={char2dId} costume={costumeType}");
            return null;
        }

        StoryActor actor = BuildLive2DActor(char2dId, costumeType, modelAb);
        if (actor != null)
            _actors[char2dId] = actor;
        return actor;
    }

    private static string NormalizeCostumeKey(string costumeType)
    {
        if (string.IsNullOrEmpty(costumeType)) return "";
        string s = costumeType.Trim();
        if (s.StartsWith("v2_v2_", StringComparison.OrdinalIgnoreCase))
            s = "v2_" + s.Substring(6);
        else if (string.Equals(s, "miku_normal", StringComparison.OrdinalIgnoreCase))
            s = "21miku_normal";
        return s;
    }

    private AssetBundle ResolveModelBundle(string costumeType)
    {
        if (string.IsNullOrEmpty(costumeType)) return null;
        string norm = NormalizeCostumeKey(costumeType);
        if (_modelBundles.TryGetValue(costumeType, out var exact)) return exact;
        if (!string.Equals(norm, costumeType, StringComparison.OrdinalIgnoreCase) &&
            _modelBundles.TryGetValue(norm, out var exactNorm)) return exactNorm;
        string lower = norm.ToLowerInvariant();
        foreach (var kv in _modelBundles)
        {
            if (kv.Key.ToLowerInvariant().EndsWith(lower))
                return kv.Value;
        }
        return null;
    }

    private StoryActor BuildLive2DActor(int char2dId, string costumeType, AssetBundle modelAb)
    {
        var buildDatas = modelAb.LoadAllAssets<Live2DBuildModelData>();
        Live2DBuildModelData buildData = (buildDatas != null && buildDatas.Length > 0) ? buildDatas[0] : null;
        var textAssets = modelAb.LoadAllAssets<TextAsset>();
        var textures = modelAb.LoadAllAssets<Texture2D>();

        TextAsset mocAsset = null;
        TextAsset physicsAsset = null;
        foreach (var ta in textAssets)
        {
            if (ta == null) continue;
            if (mocAsset == null && (ta.name.EndsWith(".moc3", StringComparison.OrdinalIgnoreCase) ||
                (ta.bytes != null && ta.bytes.Length > 4 && ta.bytes[0] == 'M' && ta.bytes[1] == 'O' && ta.bytes[2] == 'C' && ta.bytes[3] == '3')))
            {
                mocAsset = ta;
            }
            else if (physicsAsset == null && ta.name.IndexOf("physics", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                physicsAsset = ta;
            }
        }

        if (mocAsset == null)
        {
            Debug.LogError($"[StoryViewer] No .moc3 TextAsset found inside {costumeType}");
            return null;
        }

        Texture2D[] orderedTextures = textures;
        if (buildData != null && buildData.TextureNames != null && buildData.TextureNames.Length > 0)
        {
            orderedTextures = new Texture2D[buildData.TextureNames.Length];
            for (int i = 0; i < buildData.TextureNames.Length; i++)
            {
                string want = Path.GetFileNameWithoutExtension(buildData.TextureNames[i]);
                foreach (var t in textures)
                {
                    if (t != null && string.Equals(t.name, want, StringComparison.OrdinalIgnoreCase))
                    {
                        orderedTextures[i] = t;
                        break;
                    }
                }
                if (orderedTextures[i] == null && i < textures.Length)
                    orderedTextures[i] = textures[i];
            }
        }

        CubismMoc moc = CubismMoc.CreateFrom(mocAsset.bytes);
        CubismModel cubismModel = CubismModel.InstantiateFrom(moc);
        cubismModel.name = $"L2D_{char2dId}_{costumeType}";

        var updateCtrl = cubismModel.gameObject.AddComponent<CubismUpdateController>();

        var rc = cubismModel.gameObject.AddComponent<CubismRenderController>();
        rc.SortingMode = CubismSortingMode.BackToFrontOrder;
        int sortBase = _nextActorSortBase;
        _nextActorSortBase += 1000;
        rc.SortingOrder = sortBase;

        var renderers = rc.Renderers;
        var drawables = cubismModel.Drawables;
        bool hasAnyMasked = false;
        int unmatchedMats = 0;

        for (int i = 0; i < renderers.Length && i < drawables.Length; i++)
        {
            Material mat = Live2DManager.MaterialPicker(drawables[i]);
            if (mat == null)
            {
                unmatchedMats++;
                mat = Resources.Load<Material>("Live2D/Cubism/Materials/Unlit");
            }
            renderers[i].Material = mat;
            int texIdx = drawables[i].TextureIndex;
            if (orderedTextures != null && texIdx >= 0 && texIdx < orderedTextures.Length && orderedTextures[texIdx] != null)
            {
                renderers[i].MainTexture = orderedTextures[texIdx];
            }
            if (drawables[i].IsMasked)
                hasAnyMasked = true;
        }

        CubismMaskController maskCtrl = null;
        if (hasAnyMasked)
        {
            if (_globalMaskTexture == null)
                _globalMaskTexture = Resources.Load<CubismMaskTexture>("Live2D/Cubism/GlobalMaskTexture");
            maskCtrl = cubismModel.gameObject.AddComponent<CubismMaskController>();
            if (_globalMaskTexture != null)
                maskCtrl.MaskTexture = _globalMaskTexture;
        }

        CubismPhysicsController physCtrl = null;
        if (physicsAsset != null && !string.IsNullOrEmpty(physicsAsset.text))
        {
            try
            {
                var physJson = CubismPhysics3Json.LoadFrom(physicsAsset.text);
                if (physJson != null)
                {
                    physCtrl = cubismModel.gameObject.AddComponent<CubismPhysicsController>();
                    physCtrl.Initialize(physJson.ToRig());
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[StoryViewer] Physics init warning on {costumeType}: {ex.Message}");
            }
        }

        // Exact 1:1 Project SEKAI Live2DRenderStudio + Live2DModelView framing:
        // renderCamera.ortho = 1.5, stageRoot.y = -1.5, standPositionLandscape.y = +0.383, standScale = 2.8,
        // RawImage (2304x1536) scaled by ContentSize.y/1024 = 1.5x anchored at bottom (y = -1.5):
        // => localPosition.y = -1.5 + 0.383 * 1.5 = -0.9255f, localScale = 2.8 * 1.5 = 4.20f
        var root = new GameObject($"ActorRoot_{char2dId}_{costumeType}");
        cubismModel.transform.SetParent(root.transform, false);
        cubismModel.transform.localPosition = new Vector3(0f, -0.9255f, 0f);
        cubismModel.transform.localScale = new Vector3(4.20f, 4.20f, 1f);

        var animator = cubismModel.gameObject.AddComponent<Animator>();
        animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;

        // Deterministic PlayableGraph (Layer 0 = Body motion, Layer 1 = Facial expression)
        // Keep layer weights at 0 until an actual clip is connected so empty layers never zero out model parts!
        PlayableGraph graph = PlayableGraph.Create($"L2DGraph_{char2dId}_{costumeType}");
        graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
        var layerMixer = AnimationLayerMixerPlayable.Create(graph, 2);
        var bodyMixer = AnimationMixerPlayable.Create(graph, 2);
        var faceMixer = AnimationMixerPlayable.Create(graph, 2);
        graph.Connect(bodyMixer, 0, layerMixer, 0);
        graph.Connect(faceMixer, 0, layerMixer, 1);
        layerMixer.SetInputWeight(0, 0f);
        layerMixer.SetInputWeight(1, 0f);
        layerMixer.SetLayerAdditive(0, false);
        layerMixer.SetLayerAdditive(1, false);
        var output = AnimationPlayableOutput.Create(graph, "L2DAnimOut", animator);
        output.SetSourcePlayable(layerMixer);
        graph.Play();

        bool isV2 = costumeType.IndexOf("v2_", StringComparison.OrdinalIgnoreCase) >= 0;
        var actor = new StoryActor
        {
            Character2dId = char2dId,
            CostumeType = costumeType,
            CharMotionKey = ExtractMotionScopeKey(costumeType),
            IsV2Model = isV2,
            Root = root,
            Moc = moc,
            Model = cubismModel,
            UpdateController = updateCtrl,
            RenderController = rc,
            MaskController = maskCtrl,
            PhysicsController = physCtrl,
            Animator = animator,
            Graph = graph,
            LayerMixer = layerMixer,
            BodyMixer = bodyMixer,
            FaceMixer = faceMixer,
            ParamEyeL = cubismModel.Parameters.FindById("PARAM_EYE_L_OPEN") ?? cubismModel.Parameters.FindById("ParamEyeLOpen"),
            ParamEyeR = cubismModel.Parameters.FindById("PARAM_EYE_R_OPEN") ?? cubismModel.Parameters.FindById("ParamEyeROpen"),
            ParamMouthOpen = cubismModel.Parameters.FindById("PARAM_MOUTH_OPEN_Y") ?? cubismModel.Parameters.FindById("ParamMouthOpenY"),
            ParamBreath = cubismModel.Parameters.FindById("PARAM_BREATH") ?? cubismModel.Parameters.FindById("ParamBreath"),
            BaseSortingOrder = sortBase,
            BlinkTimer = 1.5f + (float)_blinkRng.NextDouble() * 3.0f,
            BreathPhase = (float)_blinkRng.NextDouble() * Mathf.PI * 2f,
            Visible = false,
            Alpha = 0f,
            TargetAlpha = 0f,
        };

        // Collect mutually-exclusive 0..1 hand shape parameters (ParamHandLA..LP / ParamHandRA..RP)
        // so crossfading between motions snaps cleanly instead of ghosting two hands at 0.5 opacity.
        if (cubismModel.Parameters != null)
        {
            for (int i = 0; i < cubismModel.Parameters.Length; i++)
            {
                var p = cubismModel.Parameters[i];
                if (p == null || string.IsNullOrEmpty(p.Id)) continue;
                if (p.MinimumValue < -0.01f || p.MaximumValue > 1.05f) continue;
                string pid = p.Id;
                if (pid.StartsWith("ParamHandL", StringComparison.OrdinalIgnoreCase) ||
                    pid.StartsWith("PARAM_HAND_L", StringComparison.OrdinalIgnoreCase))
                {
                    actor.HandParamsL.Add(p);
                }
                else if (pid.StartsWith("ParamHandR", StringComparison.OrdinalIgnoreCase) ||
                         pid.StartsWith("PARAM_HAND_R", StringComparison.OrdinalIgnoreCase))
                {
                    actor.HandParamsR.Add(p);
                }
            }
        }

        rc.Opacity = 0f;
        updateCtrl.Refresh();
        cubismModel.ForceUpdateNow();
        root.SetActive(false);

        Debug.Log($"[StoryViewer] Built Live2D actor char2d={char2dId} ({costumeType}, key={actor.CharMotionKey}): drawables={drawables.Length}, masked={hasAnyMasked}, physics={(physCtrl != null)}, unmatchedMats={unmatchedMats}");
        return actor;
    }

    private void PlayActorMotion(StoryActor actor, string motionName, string facialName)
    {
        if (actor == null || !actor.Graph.IsValid()) return;

        if (!string.IsNullOrEmpty(motionName) &&
            !string.Equals(actor.CurrentMotionName, motionName, StringComparison.OrdinalIgnoreCase))
        {
            if (TryFindMotionClip(actor, motionName, out var clip, out float fadeIn))
            {
                if (actor.BodyPrev.IsValid())
                {
                    actor.BodyMixer.DisconnectInput(0);
                    actor.BodyPrev.Destroy();
                }
                if (actor.BodyCur.IsValid())
                {
                    actor.BodyMixer.DisconnectInput(1);
                    actor.BodyPrev = actor.BodyCur;
                    actor.Graph.Connect(actor.BodyPrev, 0, actor.BodyMixer, 0);
                    actor.BodyBlend = 0f;
                    actor.BodyBlendSpeed = 1f / Mathf.Max(0.08f, fadeIn);
                }
                else
                {
                    actor.BodyBlend = 1f;
                }

                actor.BodyCur = AnimationClipPlayable.Create(actor.Graph, clip);
                actor.BodyCur.SetTime(0.0);
                actor.Graph.Connect(actor.BodyCur, 0, actor.BodyMixer, 1);
                actor.BodyMixer.SetInputWeight(0, 1f - actor.BodyBlend);
                actor.BodyMixer.SetInputWeight(1, actor.BodyBlend);
                actor.HasBodyClip = true;
                actor.LayerMixer.SetInputWeight(0, 1f);
                actor.CurrentMotionName = motionName;
            }
        }

        if (!string.IsNullOrEmpty(facialName) &&
            !string.Equals(actor.CurrentFacialName, facialName, StringComparison.OrdinalIgnoreCase))
        {
            if (TryFindMotionClip(actor, facialName, out var fclip, out float fFade))
            {
                if (actor.FacePrev.IsValid())
                {
                    actor.FaceMixer.DisconnectInput(0);
                    actor.FacePrev.Destroy();
                }
                if (actor.FaceCur.IsValid())
                {
                    actor.FaceMixer.DisconnectInput(1);
                    actor.FacePrev = actor.FaceCur;
                    actor.Graph.Connect(actor.FacePrev, 0, actor.FaceMixer, 0);
                    actor.FaceBlend = 0f;
                    actor.FaceBlendSpeed = 1f / Mathf.Max(0.06f, fFade > 0.01f ? fFade : 0.18f);
                }
                else
                {
                    actor.FaceBlend = 1f;
                }

                actor.FaceCur = AnimationClipPlayable.Create(actor.Graph, fclip);
                actor.FaceCur.SetTime(0.0);
                actor.Graph.Connect(actor.FaceCur, 0, actor.FaceMixer, 1);
                actor.FaceMixer.SetInputWeight(0, 1f - actor.FaceBlend);
                actor.FaceMixer.SetInputWeight(1, actor.FaceBlend);
                actor.HasFaceClip = true;
                actor.LayerMixer.SetInputWeight(1, 1f);
                actor.CurrentFacialName = facialName;
            }
        }
    }

    private bool TryFindMotionClip(StoryActor actor, string clipName, out AnimationClip clip, out float fadeIn)
    {
        fadeIn = 0.3f;
        clip = null;

        // 1. Exact actor motion scope (e.g. "v2_19ena" for v2_19ena_casual)
        if (!string.IsNullOrEmpty(actor.CharMotionKey) &&
            _scopedMotionClips.TryGetValue(actor.CharMotionKey, out var exactDict) &&
            exactDict.TryGetValue(clipName, out clip))
        {
            // found exact character + version clip
        }
        // 2. Alternate v1/v2 scope of same character
        else if (!string.IsNullOrEmpty(actor.CharMotionKey))
        {
            string altKey = actor.CharMotionKey.StartsWith("v2_", StringComparison.OrdinalIgnoreCase)
                ? actor.CharMotionKey.Substring(3)
                : ("v2_" + actor.CharMotionKey);
            if (_scopedMotionClips.TryGetValue(altKey, out var altDict))
                altDict.TryGetValue(clipName, out clip);
        }

        // 3. Version-matched fallback across loaded motion bundles
        if (clip == null)
        {
            if (actor.IsV2Model)
                _v2FallbackClips.TryGetValue(clipName, out clip);
            else
                _v1FallbackClips.TryGetValue(clipName, out clip);
        }
        if (clip == null)
            _motionClips.TryGetValue(clipName, out clip);

        if (clip != null)
        {
            if (_motionMetas.TryGetValue(clipName, out var meta) && meta != null && meta.FadeInTime > 0.01f)
                fadeIn = meta.FadeInTime;
            return true;
        }
        return false;
    }

    private Vector3 SideToWorldPosition(ScenarioCharacterLayout.Side side, float offsetX, float zOrder)
    {
        bool three = _layoutMode == ScenarioSnippetCharacterLayoutMode.ScenarioCharacterLayoutMode.ThreeMode;
        float pxToWorld = (_camBaseOrtho * 2f * (16f / 9f)) / 1920f;
        float xPx = 0f;
        float yWorld = 0f;

        // Exact Project SEKAI ScenarioCharacterLayoutMap positions
        switch (side)
        {
            case ScenarioCharacterLayout.Side.Left:
            case ScenarioCharacterLayout.Side.LeftInside:
                xPx = three ? -550f : -350f;
                break;
            case ScenarioCharacterLayout.Side.LeftOver:
                xPx = -1320f;
                break;
            case ScenarioCharacterLayout.Side.Center:
                xPx = 0f;
                break;
            case ScenarioCharacterLayout.Side.Right:
            case ScenarioCharacterLayout.Side.RightInside:
                xPx = three ? 550f : 350f;
                break;
            case ScenarioCharacterLayout.Side.RightOver:
                xPx = 1320f;
                break;
            case ScenarioCharacterLayout.Side.LeftUnder:
            case ScenarioCharacterLayout.Side.LeftInsideUnder:
                xPx = three ? -550f : -350f;
                yWorld = -3.1f;
                break;
            case ScenarioCharacterLayout.Side.CenterUnder:
                xPx = 0f;
                yWorld = -3.1f;
                break;
            case ScenarioCharacterLayout.Side.RightUnder:
            case ScenarioCharacterLayout.Side.RightInsideUnder:
                xPx = three ? 550f : 350f;
                yWorld = -3.1f;
                break;
        }

        return new Vector3((xPx + offsetX) * pxToWorld, yWorld, zOrder);
    }

    private Vector3 CurrentModeActorScale()
    {
        float s = (_layoutMode == ScenarioSnippetCharacterLayoutMode.ScenarioCharacterLayoutMode.ThreeMode) ? 0.90f : 1.0f;
        return new Vector3(s, s, 1f);
    }

    private void UpdateAllActors(float dt, float animDt)
    {
        float voiceMouthTarget = SampleActiveVoiceMouthOpening();
        Color ambientChar = GetAmbientCharacterTint();

        foreach (var kv in _actors)
        {
            StoryActor a = kv.Value;
            if (a == null || a.Root == null) continue;

            if (Mathf.Abs(a.Alpha - a.TargetAlpha) > 0.001f)
            {
                a.Alpha = Mathf.MoveTowards(a.Alpha, a.TargetAlpha, a.AlphaSpeed * animDt);
            }
            bool shouldBeActive = a.Alpha > 0.002f || a.TargetAlpha > 0.002f;
            if (a.Root.activeSelf != shouldBeActive)
                a.Root.SetActive(shouldBeActive);
            if (!shouldBeActive) continue;

            if (a.MoveElapsed < a.MoveDuration)
            {
                a.MoveElapsed = Mathf.Min(a.MoveDuration, a.MoveElapsed + animDt);
                float t = a.MoveDuration > 0.0001f ? (a.MoveElapsed / a.MoveDuration) : 1f;
                float ease = 1f - Mathf.Pow(1f - t, 3f);
                a.PosCurrent = Vector3.Lerp(a.PosStart, a.PosTarget, ease);
            }
            else
            {
                a.PosCurrent = a.PosTarget;
            }

            a.ScaleCurrent = Vector3.Lerp(a.ScaleCurrent, a.ScaleTarget, Mathf.Min(1f, animDt * 10f));

            Vector3 shakeOff = Vector3.zero;
            if (a.ShakeXTimer > 0f)
            {
                a.ShakeXTimer = Mathf.Max(0f, a.ShakeXTimer - dt);
                shakeOff.x = Mathf.Sin(a.ShakeXTimer * 48f) * 0.08f * Mathf.Clamp01(a.ShakeXTimer * 3f);
            }
            if (a.ShakeYTimer > 0f)
            {
                a.ShakeYTimer = Mathf.Max(0f, a.ShakeYTimer - dt);
                shakeOff.y = Mathf.Sin(a.ShakeYTimer * 44f) * 0.07f * Mathf.Clamp01(a.ShakeYTimer * 3f);
            }

            a.Root.transform.position = a.PosCurrent + shakeOff;
            a.Root.transform.localScale = a.ScaleCurrent;

            if (a.Graph.IsValid() && (a.HasBodyClip || a.HasFaceClip))
            {
                if (a.HasBodyClip && a.BodyBlend < 1f)
                {
                    a.BodyBlend = Mathf.Min(1f, a.BodyBlend + a.BodyBlendSpeed * animDt);
                    a.BodyMixer.SetInputWeight(0, 1f - a.BodyBlend);
                    a.BodyMixer.SetInputWeight(1, a.BodyBlend);
                }
                if (a.HasFaceClip && a.FaceBlend < 1f)
                {
                    a.FaceBlend = Mathf.Min(1f, a.FaceBlend + a.FaceBlendSpeed * animDt);
                    a.FaceMixer.SetInputWeight(0, 1f - a.FaceBlend);
                    a.FaceMixer.SetInputWeight(1, a.FaceBlend);
                }
                a.Graph.Evaluate(animDt);
                SnapDiscreteHandParams(a.HandParamsL);
                SnapDiscreteHandParams(a.HandParamsR);
            }

            if (a.ParamBreath != null)
            {
                a.BreathPhase += dt * 1.9f;
                a.ParamBreath.Value = 0.5f + 0.5f * Mathf.Sin(a.BreathPhase);
            }

            a.BlinkTimer -= dt;
            if (a.BlinkTimer <= -a.BlinkDuration)
                a.BlinkTimer = 2.6f + (float)_blinkRng.NextDouble() * 3.2f;
            if (a.BlinkTimer < 0f)
            {
                float p = -a.BlinkTimer / a.BlinkDuration;
                float eyeMul = Mathf.Abs(p * 2f - 1f);
                if (a.ParamEyeL != null) a.ParamEyeL.Value *= eyeMul;
                if (a.ParamEyeR != null) a.ParamEyeR.Value *= eyeMul;
            }

            bool speaking = _speakingCharIds.Contains(a.Character2dId);
            a.IsSpeaking = speaking;
            float mouthTarget = speaking ? voiceMouthTarget : 0f;
            a.SmoothedMouth = Mathf.Lerp(a.SmoothedMouth, mouthTarget, Mathf.Min(1f, dt * 22f));
            if (a.ParamMouthOpen != null && (speaking || a.SmoothedMouth > 0.01f))
            {
                a.ParamMouthOpen.Value = Mathf.Clamp01(a.SmoothedMouth);
            }

            if (a.RenderController != null)
            {
                a.RenderController.Opacity = a.IsHologram ? (a.Alpha * 0.72f) : a.Alpha;
                float speakDim = (_speakingCharIds.Count > 0 && !speaking) ? 0.82f : 1.0f;
                Color tint = ambientChar * speakDim;
                if (a.IsHologram) tint = new Color(0.55f, 0.92f, 1.0f, 1f);
                tint.a = 1f;
                var renderers = a.RenderController.Renderers;
                if (renderers != null)
                {
                    for (int i = 0; i < renderers.Length; i++)
                    {
                        if (renderers[i] != null)
                            renderers[i].Color = tint;
                    }
                }
            }

            if (a.Model != null)
                a.Model.ForceUpdateNow();
        }
    }

    private static void SnapDiscreteHandParams(List<CubismParameter> handParams)
    {
        if (handParams == null || handParams.Count <= 1) return;
        int bestIdx = -1;
        float bestVal = 0.05f;
        int activeCount = 0;
        for (int i = 0; i < handParams.Count; i++)
        {
            var p = handParams[i];
            if (p == null) continue;
            float v = p.Value;
            if (v > 0.01f) activeCount++;
            if (v > bestVal)
            {
                bestVal = v;
                bestIdx = i;
            }
        }
        if (activeCount <= 1 && (bestIdx < 0 || bestVal >= 0.99f))
            return;

        for (int i = 0; i < handParams.Count; i++)
        {
            var p = handParams[i];
            if (p == null) continue;
            p.Value = (i == bestIdx) ? p.MaximumValue : 0f;
        }
    }

    private void BringActorToFront(StoryActor actor)
    {
        if (actor == null || actor.RenderController == null) return;
        _frontSortCursor += 1000;
        actor.BaseSortingOrder = _frontSortCursor;
        actor.RenderController.SortingOrder = _frontSortCursor;
        actor.PosTarget.z = Mathf.Max(0.5f, 5.0f - (_frontSortCursor * 0.0001f));
    }

    private void SendActorToBack(StoryActor actor)
    {
        if (actor == null || actor.RenderController == null) return;
        actor.BaseSortingOrder = 500;
        actor.RenderController.SortingOrder = 500;
        actor.PosTarget.z = 6.0f;
    }

    private void RenderLive2DMasksNow()
    {
        if (_globalMaskTexture == null) return;

        bool anyMaskedVisible = false;
        foreach (var kv in _actors)
        {
            var a = kv.Value;
            if (a == null || a.Root == null || !a.Root.activeInHierarchy || a.MaskController == null) continue;
            a.MaskController.OnLateUpdate();
            anyMaskedVisible = true;
        }
        if (!anyMaskedVisible) return;

        if (_live2dMaskCmd == null)
        {
            _live2dMaskCmd = new CommandBuffer { name = "StoryLive2DMasks" };
        }
        _live2dMaskCmd.Clear();
        ((ICubismMaskCommandSource)_globalMaskTexture).AddToCommandBuffer(_live2dMaskCmd);
        Graphics.ExecuteCommandBuffer(_live2dMaskCmd);
    }

    private void CleanupLive2DActors()
    {
        if (_live2dMaskCmd != null)
        {
            _live2dMaskCmd.Release();
            _live2dMaskCmd = null;
        }
        foreach (var kv in _actors)
        {
            DestroyActor(kv.Value);
        }
        _actors.Clear();
    }

    private void DestroyActor(StoryActor a)
    {
        if (a == null) return;
        if (a.Graph.IsValid())
            a.Graph.Destroy();
        if (a.Root != null)
            Destroy(a.Root);
        if (a.Moc != null)
            Destroy(a.Moc);
    }
}
