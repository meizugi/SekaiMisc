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
        public GameObject Root;        // World-space Display Quad root (rendered by main _cam)
        public GameObject ModelRoot;   // Isolated Layer-29 studio root (rendered by _actorStudioCam)
        public float StudioX;
        public RenderTexture OffscreenRt;
        public MeshRenderer DisplayMr;
        public Material DefaultDisplayMat;
        public Material ActiveDisplayMat;
        public Sekai.Live2D.ScenarioModelView.ModelEffectType ExplicitShaderEffect = Sekai.Live2D.ScenarioModelView.ModelEffectType.None;
        public Sekai.Live2D.ScenarioModelView.ModelEffectType ActiveShaderEffect = Sekai.Live2D.ScenarioModelView.ModelEffectType.None;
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
        public string PendingMotionName = "";
        public float LinkClipRemaining;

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

    private const int ActorStudioLayer = 29;
    private const int ActorRtWidth = 1536;
    private const int ActorRtHeight = 1024;
    private Camera _actorStudioCam;
    private int _nextStudioSlot;

    private int _nextActorSortBase = 1000;
    private int _frontSortCursor = 8000;
    private CubismMaskTexture _globalMaskTexture;
    private CommandBuffer _live2dMaskCmd;
    private readonly System.Random _blinkRng = new System.Random(2026);
    private static readonly Regex _charPrefixRx = new Regex(@"^(v2_)?(\d+[a-z]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private void SetupActorStudioCamera()
    {
        var studioCamGo = new GameObject("StoryActorStudioCamera");
        studioCamGo.transform.position = new Vector3(0f, 0f, -10f);
        _actorStudioCam = studioCamGo.AddComponent<Camera>();
        _actorStudioCam.orthographic = true;
        _actorStudioCam.orthographicSize = 1.5f;
        _actorStudioCam.aspect = (float)ActorRtWidth / ActorRtHeight;
        _actorStudioCam.nearClipPlane = 0.1f;
        _actorStudioCam.farClipPlane = 50f;
        _actorStudioCam.clearFlags = CameraClearFlags.SolidColor;
        _actorStudioCam.backgroundColor = new Color(0f, 0f, 0f, 0f);
        _actorStudioCam.cullingMask = 1 << ActorStudioLayer;
        _actorStudioCam.allowHDR = false;
        _actorStudioCam.allowMSAA = false;
        _actorStudioCam.enabled = false;
    }

    private static void SetLayerRecursively(GameObject go, int layer)
    {
        if (go == null) return;
        go.layer = layer;
        Transform tr = go.transform;
        for (int i = 0; i < tr.childCount; i++)
            SetLayerRecursively(tr.GetChild(i).gameObject, layer);
    }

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

        // Exact 1:1 Project SEKAI Live2DRenderStudio + Live2DModelView offscreen RenderTexture architecture:
        // CubismModel lives in an isolated Layer-29 studio rendered at 1536x1024 (3:2) with Opacity=1.0,
        // eliminating internal X-ray overlap bleed during fades and enabling real official Live2D UI shaders.
        float studioX = (_nextStudioSlot++) * 20f;
        var modelRoot = new GameObject($"ActorStudio_{char2dId}_{costumeType}");
        modelRoot.transform.position = new Vector3(studioX, 0f, 0f);
        cubismModel.transform.SetParent(modelRoot.transform, false);
        cubismModel.transform.localPosition = new Vector3(0f, -0.9255f, 0f);
        cubismModel.transform.localScale = new Vector3(4.20f, 4.20f, 1f);
        SetLayerRecursively(modelRoot, ActorStudioLayer);

        var offscreenRt = new RenderTexture(ActorRtWidth, ActorRtHeight, 0, RenderTextureFormat.ARGB32)
        {
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
            antiAliasing = 1,
        };
        offscreenRt.Create();

        var root = new GameObject($"ActorRoot_{char2dId}_{costumeType}");
        var quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
        quad.name = "ActorDisplayQuad";
        var qCol = quad.GetComponent<Collider>();
        if (qCol != null) Destroy(qCol);
        quad.transform.SetParent(root.transform, false);
        quad.transform.localPosition = Vector3.zero;
        quad.transform.localScale = new Vector3(4.5f, 3.0f, 1f); // 3:2 matching ortho=1.5 studio camera 1:1
        Shader dispShader = Shader.Find("Sprites/Default") ?? Shader.Find("UI/Default");
        var defaultDisplayMat = new Material(dispShader) { mainTexture = offscreenRt, color = Color.white };
        var dispMr = quad.GetComponent<MeshRenderer>();
        dispMr.sharedMaterial = defaultDisplayMat;
        dispMr.shadowCastingMode = ShadowCastingMode.Off;
        dispMr.receiveShadows = false;
        dispMr.sortingOrder = sortBase;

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
            ModelRoot = modelRoot,
            StudioX = studioX,
            OffscreenRt = offscreenRt,
            DisplayMr = dispMr,
            DefaultDisplayMat = defaultDisplayMat,
            ActiveDisplayMat = defaultDisplayMat,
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

        rc.Opacity = 1f;
        updateCtrl.Refresh();
        cubismModel.ForceUpdateNow();
        modelRoot.SetActive(false);
        root.SetActive(false);
        if (_bgModelEffect != Sekai.Live2D.ScenarioModelView.ModelEffectType.None)
            RefreshActorDisplayMaterial(actor);

        Debug.Log($"[StoryViewer] Built Live2D actor char2d={char2dId} ({costumeType}, key={actor.CharMotionKey}): drawables={drawables.Length}, masked={hasAnyMasked}, physics={(physCtrl != null)}, unmatchedMats={unmatchedMats}");
        return actor;
    }

    private static string ExtractPoseCategory(string motionName)
    {
        if (string.IsNullOrEmpty(motionName)) return "";
        // Format: w-adult-nod01 -> category "w-adult" (ScenarioModel.cs:216-279)
        int firstDash = motionName.IndexOf('-');
        if (firstDash <= 0) return "";
        int secondDash = motionName.IndexOf('-', firstDash + 1);
        if (secondDash <= firstDash + 1) return "";
        return motionName.Substring(0, secondDash).ToLowerInvariant();
    }

    private void StartBodyClipImmediate(StoryActor actor, AnimationClip clip, float fadeIn, bool forceSnap)
    {
        if (actor.BodyPrev.IsValid())
        {
            actor.BodyMixer.DisconnectInput(0);
            actor.BodyPrev.Destroy();
        }
        if (!forceSnap && actor.BodyCur.IsValid())
        {
            actor.BodyMixer.DisconnectInput(1);
            actor.BodyPrev = actor.BodyCur;
            actor.Graph.Connect(actor.BodyPrev, 0, actor.BodyMixer, 0);
            actor.BodyBlend = 0f;
            actor.BodyBlendSpeed = 1f / Mathf.Max(0.08f, fadeIn);
        }
        else
        {
            if (actor.BodyCur.IsValid())
            {
                actor.BodyMixer.DisconnectInput(1);
                actor.BodyCur.Destroy();
            }
            actor.BodyBlend = 1f;
        }

        actor.BodyCur = AnimationClipPlayable.Create(actor.Graph, clip);
        actor.BodyCur.SetTime(0.0);
        actor.Graph.Connect(actor.BodyCur, 0, actor.BodyMixer, 1);
        actor.BodyMixer.SetInputWeight(0, 1f - actor.BodyBlend);
        actor.BodyMixer.SetInputWeight(1, actor.BodyBlend);
        actor.HasBodyClip = true;
        actor.LayerMixer.SetInputWeight(0, 1f);
    }

    private void PlayActorMotion(StoryActor actor, string motionName, string facialName, bool forceSnap = false)
    {
        if (actor == null || !actor.Graph.IsValid()) return;

        if (!string.IsNullOrEmpty(motionName) &&
            (forceSnap || !string.Equals(actor.CurrentMotionName, motionName, StringComparison.OrdinalIgnoreCase)))
        {
            string prevCat = ExtractPoseCategory(actor.CurrentMotionName);
            string nextCat = ExtractPoseCategory(motionName);
            actor.PendingMotionName = "";
            actor.LinkClipRemaining = 0f;

            // Check official <fromCat>_to_<toCat> link motion (ScenarioModel.cs:216-279)
            bool playedLink = false;
            if (!forceSnap && !string.IsNullOrEmpty(prevCat) && !string.IsNullOrEmpty(nextCat) &&
                !string.Equals(prevCat, nextCat, StringComparison.OrdinalIgnoreCase))
            {
                string linkName = prevCat + "_to_" + nextCat;
                if (TryFindMotionClip(actor, linkName, out var linkClip, out float linkFade) && linkClip != null && linkClip.length > 0.05f)
                {
                    StartBodyClipImmediate(actor, linkClip, linkFade, forceSnap: false);
                    actor.PendingMotionName = motionName;
                    actor.LinkClipRemaining = Mathf.Max(0.05f, linkClip.length - 0.08f);
                    actor.CurrentMotionName = linkName;
                    playedLink = true;
                }
            }

            if (!playedLink && TryFindMotionClip(actor, motionName, out var clip, out float fadeIn))
            {
                StartBodyClipImmediate(actor, clip, fadeIn, forceSnap);
                actor.CurrentMotionName = motionName;
            }
        }

        if (!string.IsNullOrEmpty(facialName) &&
            (forceSnap || !string.Equals(actor.CurrentFacialName, facialName, StringComparison.OrdinalIgnoreCase)))
        {
            if (TryFindMotionClip(actor, facialName, out var fclip, out float fFade))
            {
                if (actor.FacePrev.IsValid())
                {
                    actor.FaceMixer.DisconnectInput(0);
                    actor.FacePrev.Destroy();
                }
                if (!forceSnap && actor.FaceCur.IsValid())
                {
                    actor.FaceMixer.DisconnectInput(1);
                    actor.FacePrev = actor.FaceCur;
                    actor.Graph.Connect(actor.FacePrev, 0, actor.FaceMixer, 0);
                    actor.FaceBlend = 0f;
                    actor.FaceBlendSpeed = 1f / Mathf.Max(0.06f, fFade > 0.01f ? fFade : 0.18f);
                }
                else
                {
                    if (actor.FaceCur.IsValid())
                    {
                        actor.FaceMixer.DisconnectInput(1);
                        actor.FaceCur.Destroy();
                    }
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

        if (forceSnap && (actor.HasBodyClip || actor.HasFaceClip))
        {
            actor.Graph.Evaluate(0.016f);
            SnapDiscreteHandParams(actor.HandParamsL);
            SnapDiscreteHandParams(actor.HandParamsR);
            actor.Model?.ForceUpdateNow();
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

    private void ApplyActorShaderEffect(StoryActor actor, Sekai.Live2D.ScenarioModelView.ModelEffectType effectType)
    {
        if (actor == null) return;
        actor.ExplicitShaderEffect = effectType;
        actor.IsHologram = (effectType == Sekai.Live2D.ScenarioModelView.ModelEffectType.Hologram ||
                            effectType == Sekai.Live2D.ScenarioModelView.ModelEffectType.HologramMonitor);
        RefreshActorDisplayMaterial(actor);
    }

    private void ApplyBackgroundModelEffectToAllActors(Sekai.Live2D.ScenarioModelView.ModelEffectType bgEffect)
    {
        foreach (var kv in _actors)
        {
            if (kv.Value != null)
                RefreshActorDisplayMaterial(kv.Value);
        }
    }

    private void RefreshActorDisplayMaterial(StoryActor actor)
    {
        if (actor == null || actor.DisplayMr == null) return;
        var want = actor.ExplicitShaderEffect != Sekai.Live2D.ScenarioModelView.ModelEffectType.None
            ? actor.ExplicitShaderEffect
            : _bgModelEffect;
        if (actor.ActiveShaderEffect == want && actor.ActiveDisplayMat != null)
            return;

        if (actor.ActiveDisplayMat != null && actor.ActiveDisplayMat != actor.DefaultDisplayMat)
        {
            Destroy(actor.ActiveDisplayMat);
            actor.ActiveDisplayMat = null;
        }

        Material chosen = actor.DefaultDisplayMat;
        string matResPath = null;
        switch (want)
        {
            case Sekai.Live2D.ScenarioModelView.ModelEffectType.Hologram:
            case Sekai.Live2D.ScenarioModelView.ModelEffectType.HologramMonitor:
                matResPath = "live2d/materials/live2dhologram";
                break;
            case Sekai.Live2D.ScenarioModelView.ModelEffectType.Blur:
                matResPath = "live2d/materials/live2dblur";
                break;
            case Sekai.Live2D.ScenarioModelView.ModelEffectType.ShadeTree:
                matResPath = "live2d/materials/live2dshadetree";
                break;
            case Sekai.Live2D.ScenarioModelView.ModelEffectType.ShadeTreeWide:
                matResPath = "live2d/materials/live2dshadetreewide";
                break;
            case Sekai.Live2D.ScenarioModelView.ModelEffectType.Cloud:
                matResPath = "live2d/materials/live2dcloud";
                break;
            case Sekai.Live2D.ScenarioModelView.ModelEffectType.LossLikely:
                matResPath = "live2d/materials/live2dlosslikely";
                break;
        }

        if (!string.IsNullOrEmpty(matResPath))
        {
            var srcMat = Resources.Load<Material>(matResPath);
            if (srcMat != null && srcMat.shader != null && srcMat.shader.isSupported)
            {
                var inst = new Material(srcMat) { mainTexture = actor.OffscreenRt };
                if (inst.HasProperty("_StencilComp")) inst.SetFloat("_StencilComp", (float)CompareFunction.Always);
                if (inst.HasProperty("unity_GUIZTestMode")) inst.SetFloat("unity_GUIZTestMode", (float)CompareFunction.LessEqual);
                if (want == Sekai.Live2D.ScenarioModelView.ModelEffectType.Blur && inst.HasProperty("_Blur"))
                    inst.SetFloat("_Blur", 2.0f);
                chosen = inst;
            }
        }

        actor.ActiveShaderEffect = want;
        actor.ActiveDisplayMat = chosen;
        actor.DisplayMr.sharedMaterial = chosen;
    }

    private void UpdateAllActors(float dt, float animDt)
    {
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
            if (a.ModelRoot != null && a.ModelRoot.activeSelf != shouldBeActive)
                a.ModelRoot.SetActive(shouldBeActive);
            if (!shouldBeActive) continue;

            // Advance queued link motion (<fromCat>_to_<toCat> -> target motion)
            if (!string.IsNullOrEmpty(a.PendingMotionName))
            {
                a.LinkClipRemaining -= animDt;
                if (a.LinkClipRemaining <= 0f)
                {
                    string nextM = a.PendingMotionName;
                    a.PendingMotionName = "";
                    if (TryFindMotionClip(a, nextM, out var nextClip, out float nextFade))
                    {
                        StartBodyClipImmediate(a, nextClip, nextFade, forceSnap: false);
                        a.CurrentMotionName = nextM;
                    }
                }
            }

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

            // Anchor DisplayQuad scaling to the bottom viewport edge (-_camBaseOrtho) so ThreeMode (0.90x) never lifts the quad off the bottom.
            float bottomAnchorY = (a.ScaleCurrent.y - 1f) * _camBaseOrtho;
            a.Root.transform.position = a.PosCurrent + new Vector3(0f, bottomAnchorY, 0f) + shakeOff;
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

            // Motion-gated auto-blink (matches Live2DEyeBlinkController.Sleep/WakeUp when facial clip closes eyes)
            bool eyesClosedByFacial = (a.ParamEyeL != null && a.ParamEyeL.Value < 0.5f) ||
                                      (a.ParamEyeR != null && a.ParamEyeR.Value < 0.5f);
            if (!eyesClosedByFacial)
            {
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
            }
            else if (a.BlinkTimer < 0f)
            {
                a.BlinkTimer = 1.8f;
            }

            // Exact Live2DVoice.UpdateParam() asymmetric attack/release smoothing (0.60 / 0.25 / 0.20)
            bool speaking = _speakingCharIds.Contains(a.Character2dId);
            a.IsSpeaking = speaking;
            float mouthTarget = speaking ? SampleActiveVoiceMouthTargetForActor(a.Character2dId) : 0f;
            float wNew = (a.SmoothedMouth < 0.1f) ? 0.60f : (Mathf.Abs(mouthTarget - a.SmoothedMouth) >= 0.1f ? 0.25f : 0.20f);
            float frameScale = Mathf.Clamp(dt * 60f, 0.2f, 2.0f);
            a.SmoothedMouth = Mathf.Lerp(a.SmoothedMouth, mouthTarget, Mathf.Clamp01(wNew * frameScale));
            if (a.ParamMouthOpen != null && (speaking || a.SmoothedMouth > 0.01f))
            {
                a.ParamMouthOpen.Value = Mathf.Clamp01(a.SmoothedMouth);
            }

            // Keep Cubism model fully opaque inside its offscreen RT; fade/tint/shader runs on DisplayMat (zero X-ray bleed!)
            if (a.RenderController != null)
            {
                a.RenderController.Opacity = 1f;
                var renderers = a.RenderController.Renderers;
                if (renderers != null)
                {
                    for (int i = 0; i < renderers.Length; i++)
                    {
                        if (renderers[i] != null)
                            renderers[i].Color = Color.white;
                    }
                }
            }

            if (a.ActiveDisplayMat != null)
            {
                float speakDim = (_speakingCharIds.Count > 0 && !speaking) ? 0.82f : 1.0f;
                Color tint = ambientChar * speakDim;
                bool usingFallbackHoloTint = a.IsHologram && a.ActiveDisplayMat == a.DefaultDisplayMat;
                if (usingFallbackHoloTint)
                    tint = new Color(0.55f, 0.92f, 1.0f, 1f);
                tint.a = usingFallbackHoloTint ? (a.Alpha * 0.75f) : a.Alpha;
                if (a.ActiveDisplayMat.HasProperty("_Color"))
                    a.ActiveDisplayMat.SetColor("_Color", tint);
                else
                    a.ActiveDisplayMat.color = tint;
                if (a.IsHologram && a.ActiveDisplayMat.HasProperty("_Line"))
                    a.ActiveDisplayMat.SetFloat("_Line", Mathf.Repeat((float)_storyTimeSec * 0.35f, 1f));
            }

            if (a.Model != null)
                a.Model.ForceUpdateNow();
        }
    }

    private void RenderLive2DActorsToTextures()
    {
        if (_actorStudioCam == null) return;
        foreach (var kv in _actors)
        {
            var a = kv.Value;
            if (a == null || a.Root == null || !a.Root.activeInHierarchy || a.OffscreenRt == null)
                continue;
            _actorStudioCam.transform.position = new Vector3(a.StudioX, 0f, -10f);
            _actorStudioCam.targetTexture = a.OffscreenRt;
            _actorStudioCam.Render();
        }
        _actorStudioCam.targetTexture = null;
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
        if (actor == null) return;
        _frontSortCursor += 1000;
        actor.BaseSortingOrder = _frontSortCursor;
        if (actor.DisplayMr != null) actor.DisplayMr.sortingOrder = _frontSortCursor;
        actor.PosTarget.z = Mathf.Max(0.5f, 5.0f - (_frontSortCursor * 0.0001f));
    }

    private void SendActorToBack(StoryActor actor)
    {
        if (actor == null) return;
        actor.BaseSortingOrder = 500;
        if (actor.DisplayMr != null) actor.DisplayMr.sortingOrder = 500;
        actor.PosTarget.z = 6.0f;
    }

    private void RenderLive2DMasksNow()
    {
        if (_globalMaskTexture == null) return;

        bool anyMaskedVisible = false;
        foreach (var kv in _actors)
        {
            var a = kv.Value;
            if (a == null || a.ModelRoot == null || !a.ModelRoot.activeInHierarchy || a.MaskController == null) continue;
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
        if (_actorStudioCam != null)
        {
            Destroy(_actorStudioCam.gameObject);
            _actorStudioCam = null;
        }
    }

    private void DestroyActor(StoryActor a)
    {
        if (a == null) return;
        if (a.Graph.IsValid())
            a.Graph.Destroy();
        if (a.ActiveDisplayMat != null && a.ActiveDisplayMat != a.DefaultDisplayMat)
            Destroy(a.ActiveDisplayMat);
        if (a.DefaultDisplayMat != null)
            Destroy(a.DefaultDisplayMat);
        if (a.OffscreenRt != null)
        {
            a.OffscreenRt.Release();
            Destroy(a.OffscreenRt);
        }
        if (a.ModelRoot != null)
            Destroy(a.ModelRoot);
        if (a.Root != null)
            Destroy(a.Root);
        if (a.Moc != null)
            Destroy(a.Moc);
    }
}
