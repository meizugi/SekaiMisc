using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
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

/// <summary>
/// Offline Project SEKAI 3DMV Live Viewer & Deterministic MP4 Exporter.
/// Reads mv_config.json (MV ID, 26-slot cast/position/costume/color/hair/accessory overrides, audio WAV, render settings),
/// assembles modular V2 characters via the game's ModelUtility, binds all 6 timelines, and runs either
/// interactive 60 fps Live Mode (with audio & scrub HUD) or deterministic FFmpeg MP4 export.
/// </summary>
[DefaultExecutionOrder(-500)]
public class MvViewer : MonoBehaviour
{
    [DefaultExecutionOrder(20000)]
    public class RenderEndHook : MonoBehaviour
    {
        public MvViewer Owner;
        private void LateUpdate()
        {
            Owner?.OnLateRenderTick();
        }
    }
    [Serializable]
    public class SlotConfig
    {
        public int slot;
        public int characterId;
        public float heightCm = 158f;
        public bool isMale;
        public string skinColor = "#fff5e8";
        public string skinShadow1 = "#f4b6cd";
        public string skinShadow2 = "#e982a5";
        public string bodyName;
        public string bodyType = "ladies_m";
        public string bodyColorBundle;
        public string faceName;
        public string headName;
        public string headColorBundle;
        public bool isHeelOffset = true;
        public float defaultHeelOffset;
        public bool useHairShadow = true;
        public bool isInsertCharacter;
        public int prefabType;
    }

    [Serializable]
    public class MvConfig
    {
        public string mvId = "0730";
        public string title = "Emerald";
        public string mode = "live"; // "live" or "render"
        public float fillerSec = 9.0f;
        public string audioWavPath;
        public float audioDurationSec;
        public bool muteAudio;
        public int width = 1280;
        public int height = 720;
        public int fps = 60;
        public int crf = 18;
        public float startSec;
        public float maxDurationSec;
        public bool enableSpringBones = true;
        public string outputMp4Path;
        public SlotConfig[] slots;
    }

    private const string OnDemandRoot = "Assets/Sekai/assetbundle/resources/ondemand/";

    private static readonly string[] TimelineNames = { "Stage", "Character", "Camera", "Light", "Effect", "Penlight" };

    private static readonly string[] PostEffectTrackNames =
    {
        "Sekai Dof Track", "Legacy Bloom Track", "Light Overlay Track", "Incident Light Track",
        "Saturation Track", "Saturation Blur Track", "Directional Blur Track", "Lut Track",
        "Fade Out Track", "Flare Para Track", "Solarization Track", "Vignette Track",
        "Screen Distortion Track", "Chromatic Aberration Track", "Lateral Chromatic Aberration Track",
        "Main Camera Uv Scroll Track"
    };

    private MvConfig _cfg;
    private GameObject _root;
    private readonly List<PlayableDirector> _directors = new List<PlayableDirector>();
    private readonly List<CharacterModel> _characters = new List<CharacterModel>();
    private readonly List<MusicItemModel> _musicItems = new List<MusicItemModel>();
    private readonly List<SekaiCharacterHair> _hairs = new List<SekaiCharacterHair>();
    private readonly List<SpringManager> _springManagers = new List<SpringManager>();
    private readonly Dictionary<string, UnityEngine.Object> _bindings = new Dictionary<string, UnityEngine.Object>();

    private Camera _mainCam;
    private PostEffectV2 _postEffect;
    private CameraAdjustment _camAdjustment;
    private AudioSource _audioSource;
    private AudioClip _audioClip;
    private GameObject _timelineFallbackRoot;
    private MethodInfo _charaUpdateMethod;
    private MethodInfo _musicItemStartMethod;
    private MethodInfo _musicItemLateUpdateMethod;
    private MethodInfo _postEffectLateUpdateMethod;
    private MethodInfo _camAdjLateUpdateMethod;

    private double _timelineDuration = 120.0;
    private double _audioOffsetSec = 0.0;
    private double _currentTime;
    private bool _paused;
    private bool _showHud = true;
    private bool _ready;
    private float _fpsSmooth = 60f;

    // Render / FFmpeg state
    private bool _renderMode;
    private bool _renderFinished;
    private RenderTexture _recordRT;
    private Texture2D _readTex;
    private Process _ffmpeg;
    private Stream _ffmpegIn;
    private int _renderedFrames;
    private int _totalRenderFrames;
    private double _renderStartSec;
    private double _renderEndSec;
    private readonly HashSet<string> _loggedUnbound = new HashSet<string>();

    private void Start()
    {
        string cfgPath = Environment.GetEnvironmentVariable("SEKAI_MV_CONFIG");
        if (string.IsNullOrEmpty(cfgPath))
        {
            cfgPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "mv_config.json"));
        }
        if (!File.Exists(cfgPath))
        {
            Debug.LogError($"[MvViewer] Config not found: {cfgPath}");
            return;
        }

        _cfg = JsonUtility.FromJson<MvConfig>(File.ReadAllText(cfgPath));
        if (_cfg == null)
        {
            Debug.LogError("[MvViewer] Failed to parse mv_config.json");
            return;
        }

        _renderMode = string.Equals(_cfg.mode, "render", StringComparison.OrdinalIgnoreCase);
        _showHud = !_renderMode;

        Debug.Log($"[MvViewer] SETUP MV={_cfg.mvId} ({_cfg.title}) mode={_cfg.mode} slots={(_cfg.slots != null ? _cfg.slots.Length : 0)}");

        try
        {
            BuildSceneRuntime();
        }
        catch (Exception ex)
        {
            Debug.LogError($"[MvViewer] BuildSceneRuntime failed: {ex}");
#if UNITY_EDITOR
            if (_renderMode) EditorApplication.Exit(1);
#endif
            return;
        }

        _ready = true;

        if (_renderMode)
        {
            BeginRender();
        }
        else
        {
            Application.targetFrameRate = 60;
            Time.captureFramerate = 0;
            _currentTime = Math.Max(0.0, _cfg.startSec);
            EvaluateAll(_currentTime);
            StartAudioAt(_currentTime);
        }
    }

    private void OnDestroy()
    {
        StopRenderResources();
        if (_audioClip != null)
        {
            Destroy(_audioClip);
            _audioClip = null;
        }
        if (_root != null)
        {
            Destroy(_root);
            _root = null;
        }
    }

    private void BuildSceneRuntime()
    {
        _root = new GameObject($"MV_{_cfg.mvId}");

        // 1. Load WaterEyePresetTable + MusicVideoData ScriptableObject
        try
        {
            var waterEyeTable = LoadAsset<WaterEyePresetTable>($"{OnDemandRoot}live_pv/model/character_settings/water_eye_preset/watereyepresettable.asset")
                             ?? FindFirstAssetInFolder<WaterEyePresetTable>($"{OnDemandRoot}live_pv/model/character_settings/water_eye_preset");
            if (waterEyeTable != null)
                WaterEyePresetSettings.Setup(waterEyeTable);
            else
                WaterEyePresetLoader.LoadPresetTable();
        }
        catch { }
        string mvDataPath = $"{OnDemandRoot}live_pv/mv_data/{_cfg.mvId}/data.asset";
        MusicVideoData mvData = LoadAsset<MusicVideoData>(mvDataPath);
        if (mvData == null)
        {
            throw new InvalidOperationException($"Missing MusicVideoData at {mvDataPath}");
        }

        // Initialize MusicVideoModel.Instance so timeline tracks referencing MusicVideoModel.Instance work cleanly
        var mvModel = new MusicVideoModel(0);
        var instProp = typeof(MusicVideoModel).GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
        instProp?.SetValue(null, mvModel);
        var typeProp = typeof(MusicVideoModel).GetProperty("current3DType", BindingFlags.Public | BindingFlags.Instance);
        typeProp?.SetValue(mvModel, Sekai.Rendering.Setup3DUtility.SetupType.Setup3DType.MusicVideo);

        // 2. Load Timelines first (matching Background3DPlayer order: Timeline -> Camera -> Light -> Stage -> Character -> Penlight)
        var timelineRoot = new GameObject("Timeline").transform;
        timelineRoot.SetParent(_root.transform, false);
        _timelineFallbackRoot = timelineRoot.gameObject;
        var effectRoot = new GameObject("Effect").transform;
        effectRoot.SetParent(_root.transform, false);

        _directors.Clear();
        _characters.Clear();
        _musicItems.Clear();
        _hairs.Clear();
        _springManagers.Clear();
        _bindings.Clear();
        _charaUpdateMethod = typeof(CharacterModel).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _musicItemStartMethod = typeof(MusicItemModel).GetMethod("Start", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _musicItemLateUpdateMethod = typeof(MusicItemModel).GetMethod("LateUpdate", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _postEffectLateUpdateMethod = typeof(PostEffectV2).GetMethod("LateUpdate", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _camAdjLateUpdateMethod = typeof(CameraAdjustment).GetMethod("LateUpdate", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _timelineDuration = 0.0;
        var directorArray = new PlayableDirector[TimelineNames.Length];

        for (int i = 0; i < TimelineNames.Length; i++)
        {
            string tName = TimelineNames[i];
            string tLower = tName.ToLowerInvariant();
            var dirGo = new GameObject(tName + "Timeline");
            dirGo.transform.SetParent(timelineRoot, false);
            var dir = dirGo.AddComponent<PlayableDirector>();
            dir.playOnAwake = false;
            dir.timeUpdateMode = DirectorUpdateMode.Manual;

            string assetPath = $"{OnDemandRoot}live_pv/timeline/{_cfg.mvId}/{tLower}/timeline.asset";
            var tlAsset = LoadAsset<TimelineAsset>(assetPath);
            if (tlAsset != null)
            {
                dir.playableAsset = tlAsset;
                if (tlAsset.duration > _timelineDuration)
                    _timelineDuration = tlAsset.duration;

                foreach (var output in tlAsset.outputs)
                {
                    if (!_bindings.ContainsKey(output.streamName))
                    {
                        _bindings[output.streamName] = (tName == "Effect") ? effectRoot.gameObject : timelineRoot.gameObject;
                    }
                }
            }
            else
            {
                Debug.LogWarning($"[MvViewer] Optional timeline not found: {assetPath}");
            }

            if (tName == "Effect")
            {
                try
                {
                    var effMgr = dirGo.AddComponent<LiveEffectTimelineManager>();
                    effMgr.IsSwitchExecutable = false;
                    effMgr.Setup(false, 0);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[MvViewer] LiveEffectTimelineManager.Setup warning: {ex.Message}");
                }
            }

            _directors.Add(dir);
            directorArray[i] = dir;
        }
        mvModel.RegisterMainTimelineModel(new MusicVideoTimelineModel(directorArray));
        Debug.Log($"[MvViewer] SETUP Timelines loaded: maxDuration={_timelineDuration:F2}s");

        // 3. Setup Camera
        var camRoot = new GameObject("Camera").transform;
        camRoot.SetParent(_root.transform, false);
        SetupCamera(camRoot, mvData, mvModel);

        // 4. Setup Lights
        var lightRoot = new GameObject("Light").transform;
        lightRoot.SetParent(_root.transform, false);
        var lightModel = SetupLights(lightRoot, mvData, mvModel);

        // 5. Setup Stage & Stage Decorations
        var stageRoot = new GameObject("Stage").transform;
        stageRoot.SetParent(_root.transform, false);
        SetupStage(stageRoot, mvData, lightModel, mvModel);

        // 6. Setup Modular V2 Characters
        var charaRoot = new GameObject("Character").transform;
        charaRoot.SetParent(_root.transform, false);
        SetupCharacters(charaRoot, mvData, lightModel, mvModel);

        // 7. Setup Penlight
        var penRoot = new GameObject("Penlight").transform;
        penRoot.SetParent(_root.transform, false);
        SetupPenlight(penRoot, mvData, mvModel);

        // 8. Bind all timelines
        BindAllTimelines();

        // 9. Disable shadows on all character SMRs & force matrix recalculation (prevents Hair/Face clipping!)
        foreach (var smr in _root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (smr.sharedMesh != null)
            {
                smr.shadowCastingMode = ShadowCastingMode.Off;
                smr.receiveShadows = false;
                smr.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
                smr.skinnedMotionVectors = false;
                smr.lightProbeUsage = LightProbeUsage.Off;
                smr.reflectionProbeUsage = ReflectionProbeUsage.Off;
                smr.forceMatrixRecalculationPerRender = true;
            }
        }

        // 10. Setup Audio Clip & Offset
        SetupAudio();

        // Initial evaluation at t=0
        EvaluateAll(0.0);
        Debug.Log($"[MvViewer] SETUP Complete: chars={_characters.Count}, musicItems={_musicItems.Count}, springs={_springManagers.Count}, audioDur={(_audioClip != null ? _audioClip.length : 0f):F2}s, audioOffset={_audioOffsetSec:F2}s");
    }

    private void SetupCamera(Transform camRoot, MusicVideoData mvData, MusicVideoModel mvModel)
    {
        var camPrefab = Resources.Load<GameObject>("Core/Common/Camera/MainCamera_MV");
        if (camPrefab == null)
        {
            throw new InvalidOperationException("Missing Resources/Core/Common/Camera/MainCamera_MV.prefab");
        }
        var mainCamRootObj = Instantiate(camPrefab, camRoot, true);
        mainCamRootObj.name = "MainCamera_MV";

        _mainCam = mainCamRootObj.GetComponentInChildren<Camera>(true);
        if (_mainCam == null)
            throw new InvalidOperationException("MainCamera_MV prefab has no Camera component");

        var camData = _mainCam.GetUniversalAdditionalCameraData();
        if (camData != null)
        {
            camData.renderPostProcessing = false;
            camData.requiresDepthTexture = mvData.StageInfo.EnableLensFlare || mvData.StageInfo.EnableHeightFog;
            camData.SetRenderer(5); // SekaiRendererLive
        }

        try { _mainCam.gameObject.AddComponent<Sekai.Rendering.Components.EnablePostEffectToCameraDecoration>(); } catch { }

        _postEffect = mainCamRootObj.GetComponentInChildren<PostEffectV2>(true);
        if (_postEffect != null)
        {
            try
            {
                _postEffect.Setup(mvData.PostEffectInfo, RenderingQuality.High);
                _postEffect.Reset();
                _postEffect.SetAntiAliasing(AntialiasingMode.None);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MvViewer] PostEffectV2.Setup warning: {ex.Message}");
            }
        }

        _mainCam.cullingMask = LayerID.GetMVMainCameraLayerMask();
        _mainCam.targetTexture = null;
        RenderConfig.lookAtTargetCamera = _mainCam;

        // Add AudioListener on main camera
        if (_mainCam.GetComponent<AudioListener>() == null)
        {
            _mainCam.gameObject.AddComponent<AudioListener>();
        }

        SetLayerRecursive(mainCamRootObj, LayerID.LiveMV);
        _bindings[mainCamRootObj.name] = mainCamRootObj;
        _bindings["MainCamera"] = mainCamRootObj;

        if (_postEffect != null)
        {
            foreach (string peTrack in PostEffectTrackNames)
                _bindings[peTrack] = _postEffect;
        }

        // Camera Decoration
        if (mvData.CameraInfo.HasCameraDecoration)
        {
            string decoPath = $"{OnDemandRoot}live_pv/model/camera_decoration/{_cfg.mvId}/decoration.prefab";
            var decoPrefab = LoadAsset<GameObject>(decoPath);
            if (decoPrefab != null)
            {
                var decoObj = Instantiate(decoPrefab);
                decoObj.name = "CameraDecoration";
                var cd = decoObj.GetComponent<CameraDecoration>() ?? decoObj.AddComponent<CameraDecoration>();
                cd.Setup(_mainCam);
                SetLayerRecursive(decoObj, LayerID.CameraProp);
                _bindings[decoObj.name] = decoObj;
                foreach (var tmp in decoObj.GetComponentsInChildren<TextMeshPro>(true))
                {
                    if (tmp.name.StartsWith("TextOverwrite", StringComparison.Ordinal))
                        _bindings[tmp.gameObject.name] = tmp;
                }
            }
        }

        // MeshFlarePara (optional — bind if textures & prefab exist)
        if (mvData.PostEffectInfo.EnableMeshFlarePara)
        {
            var texData = FindFirstAssetInFolder<MeshFlareParaTexData>($"{OnDemandRoot}live_pv/model/mesh_flare_para/textures/{_cfg.mvId}");
            var flarePrefab = LoadAsset<GameObject>($"{OnDemandRoot}live_pv/model/mesh_flare_para/common/meshflarepara.prefab")
                           ?? FindFirstAssetInFolder<GameObject>($"{OnDemandRoot}live_pv/model/mesh_flare_para/common")
                           ?? Resources.Load<GameObject>("Core/Common/MeshFlarePara/MeshFlareParaController")
                           ?? Resources.Load<GameObject>("Core/Common/MeshFlareParaController");
            if (texData != null && flarePrefab != null)
            {
                var flareObj = Instantiate(flarePrefab);
                var ctrl = flareObj.GetComponent<MeshFlareParaController>();
                if (ctrl != null)
                {
                    try
                    {
                        ctrl.Setup(_mainCam, texData.Texture2Ds);
                        SetLayerRecursive(flareObj, LayerID.MainCamera);
                        _bindings["MeshFlareParaTrack"] = ctrl;
                        Debug.Log("[MvViewer] SETUP MeshFlarePara initialized");
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning($"[MvViewer] MeshFlarePara.Setup warning: {ex.Message}");
                    }
                }
            }
        }

        _camAdjustment = mainCamRootObj.GetComponent<CameraAdjustment>();
        var mainCamModel = new MusicVideoCameraModel.MusicVideoMainCameraModel(_mainCam, _camAdjustment);
        mvModel.RegisterMainCameraModel(new MusicVideoCameraModel(mainCamModel, null));
    }

    private MusicVideoLightModel SetupLights(Transform lightRoot, MusicVideoData mvData, MusicVideoModel mvModel)
    {
        int charCount = _cfg.slots != null ? _cfg.slots.Length : (mvData.CharacterInfos != null ? mvData.CharacterInfos.Length : 0);

        SekaiGlobalSettings globalSettings = null;
        try
        {
            globalSettings = GraphicsUtility.CreateGlobalSettings(lightRoot);
            if (globalSettings != null)
            {
                globalSettings.name = "SekaiGlobalSettings";
                globalSettings.Quality = SekaiGlobalSettings.GraphicsQuality.High;
                _bindings["GlobalSettings"] = globalSettings.gameObject;
                _bindings["SekaiGlobalSettings"] = globalSettings.gameObject;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[MvViewer] GlobalSettings warning: {ex.Message}"); }

        SekaiAmbientLight ambient = null;
        try
        {
            ambient = GraphicsUtility.CreateAmbientLight(lightRoot);
            if (ambient != null)
            {
                ambient.name = "AmbientLight";
                _bindings["AmbientLight"] = ambient.gameObject;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[MvViewer] AmbientLight warning: {ex.Message}"); }

        SekaiDirectionalLight dirLight = null;
        try
        {
            dirLight = GraphicsUtility.CreateDirectionalLight(lightRoot);
            if (dirLight != null)
            {
                dirLight.name = "DirectionalLight";
                _bindings["DirectionalLight"] = dirLight.gameObject;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[MvViewer] DirectionalLight warning: {ex.Message}"); }

        SekaiGlobalSpotLight spotLight = null;
        try
        {
            spotLight = GraphicsUtility.CreateGlobalSpotLight(lightRoot);
            if (spotLight != null)
            {
                spotLight.name = "GlobalSpotLight";
                _bindings["GlobalSpotLight"] = spotLight;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[MvViewer] GlobalSpotLight warning: {ex.Message}"); }

        SekaiGlobalCharacterShadowLight shadowLight = null;
        try
        {
            shadowLight = GraphicsUtility.CreateGlobalCharacterShadowLight(lightRoot);
            if (shadowLight != null)
            {
                shadowLight.name = "SekaiGlobalCharacterShadowLight";
                _bindings[shadowLight.name] = shadowLight.gameObject;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[MvViewer] ShadowLight warning: {ex.Message}"); }

        // Per-character Ambient & Rim lights (game caps at 12 slots in SetupLightUtility)
        int lightSlots = Math.Min(charCount, 12);
        var ambArray = new SekaiCharacterAmbientLight[lightSlots];
        var rimArray = new SekaiCharacterRimLight[lightSlots];
        int mainIdx = 0;
        int insertIdx = 0;
        for (int i = 0; i < lightSlots; i++)
        {
            bool isInsert = (_cfg.slots != null && i < _cfg.slots.Length)
                ? _cfg.slots[i].isInsertCharacter
                : (mvData.CharacterInfos != null && i < mvData.CharacterInfos.Length && mvData.CharacterInfos[i].IsInsertCharacter);
            int trackNum = isInsert ? insertIdx++ : mainIdx++;

            try
            {
                var cal = GraphicsUtility.CreateCharacterAmbientLight(i, lightRoot);
                if (cal != null)
                {
                    cal.name = TimelineTrackNames.GetCharacterAmbientLightName(trackNum, isInsert);
                    cal.FormationId = i;
                    ambArray[i] = cal;
                    _bindings[cal.name] = cal.gameObject;
                }
            }
            catch (Exception ex) { Debug.LogWarning($"[MvViewer] CharAmbient[{i}] warning: {ex.Message}"); }

            try
            {
                var crl = GraphicsUtility.CreateCharacterRimLight(lightRoot);
                if (crl != null)
                {
                    crl.name = TimelineTrackNames.GetCharacterRimLightName(trackNum, isInsert);
                    crl.Setup(i, _mainCam);
                    rimArray[i] = crl;
                    _bindings[crl.name] = crl.gameObject;
                }
            }
            catch (Exception ex) { Debug.LogWarning($"[MvViewer] CharRim[{i}] warning: {ex.Message}"); }
        }

        var lightModel = new MusicVideoLightModel(globalSettings, ambient, dirLight, spotLight, rimArray, ambArray, shadowLight, null, null);
        mvModel.RegisterMainLightModel(lightModel);
        return lightModel;
    }

    private void SetupStage(Transform stageRoot, MusicVideoData mvData, MusicVideoLightModel lightModel, MusicVideoModel mvModel)
    {
        var stageInfo = mvData.StageInfo;

        // Build CharacterAdjuster height table (matches StageNode.OnLoad)
        var slots = _cfg.slots ?? Array.Empty<SlotConfig>();
        var mvInfos = mvData.CharacterInfos ?? Array.Empty<Sekai.Core.CharacterInfo>();
        int adjustCount = Math.Min(slots.Length, mvInfos.Length);
        var adjustDatas = new CharacterAdjuster.CharacterAdjustData[adjustCount];
        for (int i = 0; i < adjustCount; i++)
        {
            adjustDatas[i] = new CharacterAdjuster.CharacterAdjustData(slots[i].characterId, Math.Max(100f, slots[i].heightCm));
        }

        // Load stage override textures if enabled
        Dictionary<string, Texture2D> overrideTexDict = null;
        if (stageInfo.OverrideTexture)
        {
            overrideTexDict = LoadOverrideTextureDict($"{OnDemandRoot}live_pv/model/stage_override_texture/{_cfg.mvId}");
            Debug.Log($"[MvViewer] SETUP Stage override textures loaded: {overrideTexDict.Count}");
        }

        GameObject stageObj = null;
        if (stageInfo.Id > 0 && !stageInfo.SkipBaseStageLoad)
        {
            string stagePath = $"{OnDemandRoot}live_pv/model/stage/{stageInfo.Id:D4}/stage.prefab";
            var prefab = LoadAsset<GameObject>(stagePath);
            if (prefab != null)
            {
                stageObj = Instantiate(prefab, stageRoot, false);
                stageObj.name = "Stage";
                if (overrideTexDict != null && overrideTexDict.Count > 0)
                    ApplyStageOverrideTextures(stageObj, overrideTexDict);
                try { CharacterAdjuster.AdjustGameObjects(stageObj, adjustDatas, true); } catch { }
                SetLayerRecursive(stageObj, LayerID.LiveMV);
                _bindings[stageObj.name] = stageObj;
                _bindings["stage"] = stageObj;
                BindStageControlGroups(stageObj);
            }
            else
            {
                Debug.LogWarning($"[MvViewer] Stage prefab missing: {stagePath}");
            }
        }

        // Optional LensFlareManager
        if (stageInfo.EnableLensFlare)
        {
            try
            {
                var lfPrefab = Resources.Load<GameObject>("live_pv/model/sekai_lens_flare/presets/manager_preset/LensFlareManager");
                if (lfPrefab != null)
                {
                    Transform lfParent = stageObj != null ? stageObj.transform : stageRoot;
                    var lfObj = Instantiate(lfPrefab, lfParent, true);
                    var atlasGo = FindFirstAssetInFolder<GameObject>($"{OnDemandRoot}live_pv/model/sekai_lens_flare/presets/mega_presets/mega_atlas");
                    var atlas = atlasGo != null ? atlasGo.GetComponent<ProFlareAtlas>() : null;
                    var lfMgr = lfObj.GetComponent<LensFlareManager>();
                    if (lfMgr != null)
                    {
                        if (atlas != null) lfMgr.FlareAtlas = atlas;
                        lfMgr.Setup();
                    }
                    SetLayerRecursive(lfObj, LayerID.LiveMV);
                    Debug.Log("[MvViewer] SETUP LensFlareManager initialized");
                }
            }
            catch (Exception ex) { Debug.LogWarning($"[MvViewer] LensFlareManager warning: {ex.Message}"); }
        }

        // Optional HeightFog
        if (stageInfo.EnableHeightFog)
        {
            try
            {
                var fogPrefab = LoadAsset<GameObject>($"{OnDemandRoot}live_pv/model/height_fog/{_cfg.mvId}/heightfog.prefab")
                             ?? FindFirstAssetInFolder<GameObject>($"{OnDemandRoot}live_pv/model/height_fog/{_cfg.mvId}");
                if (fogPrefab != null)
                {
                    var fogObj = Instantiate(fogPrefab, stageRoot);
                    fogObj.name = "HeightFog";
                    var fogCtrl = fogObj.GetComponent<HeightFogController>();
                    if (fogCtrl != null)
                    {
                        Transform dirLightTf = (lightModel != null && lightModel.DirectionalLight != null)
                            ? lightModel.DirectionalLight.transform
                            : null;
                        fogCtrl.Setup(_mainCam, dirLightTf);
                        _bindings["HeightFog"] = fogCtrl;
                        _bindings[fogObj.name] = fogCtrl;
                    }
                    fogObj.layer = LayerID.MainCamera;
                    Debug.Log("[MvViewer] SETUP HeightFog initialized");
                }
            }
            catch (Exception ex) { Debug.LogWarning($"[MvViewer] HeightFog warning: {ex.Message}"); }
        }

        var decoList = new List<GameObject>();
        var decos = stageInfo.StageDecorationInfos;
        if (decos != null)
        {
            for (int i = 0; i < decos.Length; i++)
            {
                int did = decos[i].Id;
                if (did <= 0) continue;
                string decoPath = $"{OnDemandRoot}live_pv/model/stage_decoration/{did:D4}/decoration.prefab";
                var prefab = LoadAsset<GameObject>(decoPath);
                if (prefab != null)
                {
                    var go = Instantiate(prefab, stageRoot, false);
                    go.name = $"StageDecoration{i}";
                    if (overrideTexDict != null && overrideTexDict.Count > 0)
                        ApplyStageOverrideTextures(go, overrideTexDict);
                    try { CharacterAdjuster.AdjustGameObjects(go, adjustDatas, true); } catch { }
                    SetLayerRecursive(go, LayerID.LiveMV);
                    _bindings[go.name] = go;
                    if (i == 0) _bindings["StageDecoration"] = go;
                    BindStageControlGroups(go);
                    decoList.Add(go);
                }
                else
                {
                    Debug.LogWarning($"[MvViewer] StageDecoration prefab missing: {decoPath}");
                }
            }
        }

        try
        {
            if (PlanarReflectionPass.Instance != null)
            {
                PlanarReflectionPass.Instance.EnablePlanarReflection = stageInfo.EnablePlanarReflection;
                PlanarReflectionPass.Instance.SetShaderEnableKeyword(stageInfo.EnablePlanarReflection);
                if (stageInfo.EnablePlanarReflection)
                    PlanarReflectionPass.Instance.EnableObjectTransparentSorting = stageInfo.EnablePlanarReflectionSorting;
            }
        }
        catch { }

        try
        {
            if (EffectDistortionManager.Instance != null)
                EffectDistortionManager.Instance.EnableUseEffectDistortion = stageInfo.EnableEffectDistortion;
        }
        catch { }

        if (stageInfo.EnablePlanarReflection)
        {
            WaterSurfaceController waterCtrl = stageObj != null ? stageObj.GetComponentInChildren<WaterSurfaceController>(true) : null;
            if (waterCtrl == null)
            {
                foreach (var d in decoList)
                {
                    waterCtrl = d.GetComponentInChildren<WaterSurfaceController>(true);
                    if (waterCtrl != null) break;
                }
            }
            if (waterCtrl != null)
                _bindings["WaterSurface"] = waterCtrl;
        }

        mvModel.RegisterMainStageModel(new MusicVideoStageModel(stageObj, decoList.ToArray(), null));
    }

    private void BindStageControlGroups(GameObject rootObj)
    {
        foreach (var tmp in rootObj.GetComponentsInChildren<TextMeshPro>(true))
        {
            if (tmp.name.StartsWith("TypeWriter", StringComparison.Ordinal) || tmp.name.StartsWith("TextOverwrite", StringComparison.Ordinal))
                _bindings[tmp.gameObject.name] = tmp;
        }
        var selectCtrls = rootObj.GetComponentsInChildren<StageObjDrawCameraSelectController>(true);
        for (int i = 0; i < selectCtrls.Length; i++)
            _bindings["StageObjDrawCameraSelectTrack" + i] = selectCtrls[i];
        foreach (var cg in rootObj.GetComponentsInChildren<ControlGroupBase>(true))
            _bindings[cg.name] = cg;
    }

    private static Dictionary<string, Texture2D> LoadOverrideTextureDict(string folderPath)
    {
        var dict = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
#if UNITY_EDITOR
        string trimmed = folderPath.TrimEnd('/');
        if (AssetDatabase.IsValidFolder(trimmed))
        {
            foreach (string g in AssetDatabase.FindAssets("t:Texture2D", new[] { trimmed }))
            {
                var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(AssetDatabase.GUIDToAssetPath(g));
                if (tex != null && !dict.ContainsKey(tex.name))
                    dict[tex.name] = tex;
            }
        }
#endif
        return dict;
    }

    private static void ApplyStageOverrideTextures(GameObject rootObj, Dictionary<string, Texture2D> overrideDict)
    {
        string[] propNames = { "_MainTex", "_ColorTex", "_LightMapTex", "_SubTex" };
        int replaced = 0;
        foreach (var r in rootObj.GetComponentsInChildren<Renderer>(true))
        {
            var sharedMats = r.sharedMaterials;
            if (sharedMats == null || sharedMats.Length == 0) continue;
            bool changed = false;
            Material[] cloned = null;
            for (int m = 0; m < sharedMats.Length; m++)
            {
                var srcMat = sharedMats[m];
                if (srcMat == null) continue;
                bool matMatch = false;
                for (int p = 0; p < propNames.Length; p++)
                {
                    if (!srcMat.HasProperty(propNames[p])) continue;
                    var curTex = srcMat.GetTexture(propNames[p]) as Texture2D;
                    if (curTex != null && overrideDict.ContainsKey(curTex.name))
                    {
                        matMatch = true;
                        break;
                    }
                }
                if (!matMatch) continue;
                if (cloned == null)
                {
                    cloned = new Material[sharedMats.Length];
                    Array.Copy(sharedMats, cloned, sharedMats.Length);
                }
                var matInst = Instantiate(srcMat);
                for (int p = 0; p < propNames.Length; p++)
                {
                    if (!matInst.HasProperty(propNames[p])) continue;
                    var curTex = matInst.GetTexture(propNames[p]) as Texture2D;
                    if (curTex != null && overrideDict.TryGetValue(curTex.name, out var repl))
                    {
                        matInst.SetTexture(propNames[p], repl);
                        replaced++;
                    }
                }
                cloned[m] = matInst;
                changed = true;
            }
            if (changed && cloned != null)
                r.sharedMaterials = cloned;
        }
        if (replaced > 0)
            Debug.Log($"[MvViewer] SETUP Applied {replaced} override texture slot(s) on {rootObj.name}");
    }

    private void SetupCharacters(Transform charaRoot, MusicVideoData mvData, MusicVideoLightModel lightModel, MusicVideoModel mvModel)
    {
        var slots = _cfg.slots ?? Array.Empty<SlotConfig>();
        var mvInfos = mvData.CharacterInfos ?? Array.Empty<Sekai.Core.CharacterInfo>();
        var charLightData = lightModel != null && lightModel.DirectionalLight != null
            ? new CharacterLightData(lightModel.DirectionalLight)
            : null;

        if (_bindings.ContainsKey("ReflectionColorBlend"))
            _bindings["ReflectionColorBlend"] = charaRoot.gameObject;

        var modelArray = new CharacterModel[slots.Length];
        var heights = new float[slots.Length];
        var heelOffsets = new float[slots.Length];
        var defaultHeelOffsets = new float[slots.Length];

        int mainCount = 0;
        foreach (var s in slots)
            if (!s.isInsertCharacter) mainCount++;

        int mainIdx = 0;
        int insertIdx = 0;

        for (int i = 0; i < slots.Length; i++)
        {
            var s = slots[i];
            int trackCharIdx = s.isInsertCharacter ? insertIdx++ : mainIdx++;
            float heightMeters = Math.Max(1.0f, s.heightCm) * 0.01f;

            CharacterModel cm = AssembleCharacterV2(s, heightMeters, charaRoot, charLightData);
            if (cm == null)
            {
                Debug.LogError($"[MvViewer] Failed to assemble character for slot {i} (char={s.characterId}, body={s.bodyName}, face={s.faceName})");
                continue;
            }

            cm.gameObject.name = TimelineTrackNames.GetCharacterTrackName(trackCharIdx, s.isInsertCharacter);
            cm.SetupFormation(i);
            cm.SetupHairShadow(s.useHairShadow);
            try { cm.SetupShadowController(); } catch { }
            if (s.isHeelOffset)
            {
                try { cm.SetupHeelOffset(); } catch { }
            }
            try { cm.CalmDownSpringBone(); } catch { }
            try { cm.SetupRenderQueueAndStencil(); } catch { }

            if (cm.ShadowController != null && lightModel != null && lightModel.ShadowLight != null)
            {
                try { cm.ShadowController.SetTargetLight(lightModel.ShadowLight.transform); } catch { }
            }

            SetLayerRecursive(cm.gameObject, LayerID.LiveMV);
            modelArray[i] = cm;
            _characters.Add(cm);

            heights[i] = cm.Height > 0.1f ? cm.Height : heightMeters;
            heelOffsets[i] = cm.HeelOffset;
            defaultHeelOffsets[i] = s.defaultHeelOffset;

            var hair = cm.GetComponentInChildren<SekaiCharacterHair>(true);
            if (hair != null) _hairs.Add(hair);

            foreach (var sm in cm.GetComponentsInChildren<SpringManager>(true))
            {
                if (sm != null)
                {
                    sm.enabled = false; // We step SpringManagers explicitly in LateUpdate when enabled
                    _springManagers.Add(sm);
                }
            }

            // Determine primary character track key (handles MotionType.Gender too!)
            string charKey = TimelineTrackNames.GetCharacterTrackName(trackCharIdx, s.isInsertCharacter);
            if (i < mvInfos.Length && mvInfos[i].MotionInfo.MotionType == MotionType.Gender)
            {
                string genderKey = $"Character{i}_{(s.isMale ? "Male" : "Female")}";
                if (_bindings.ContainsKey(genderKey) || _bindings.ContainsKey(genderKey + "_MV"))
                    charKey = genderKey;
            }

            bool isLoadInActive = i < mvInfos.Length && mvInfos[i].IsLoadInActive;

            _bindings[charKey] = cm.gameObject;
            _bindings[charKey + "_MV"] = cm.gameObject;
            // Also bind gender variants as fallback if track uses them
            _bindings[$"Character{i}_{(s.isMale ? "Male" : "Female")}"] = cm.gameObject;
            _bindings[$"Character{i}_{(s.isMale ? "Male" : "Female")}_MV"] = cm.gameObject;

            _bindings[TimelineTrackNames.GetMeshOffTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            if (cm.ShadowController != null)
                _bindings[cm.ShadowController.name] = cm.ShadowController;
            _bindings[TimelineTrackNames.GetReflectionOffTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            _bindings["ReflectionOff_All"] = cm;
            _bindings[TimelineTrackNames.GetHeelOffsetOffTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            _bindings[TimelineTrackNames.GetHeightOverrideTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            _bindings[TimelineTrackNames.GetWaterEyeTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            _bindings[TimelineTrackNames.GetEyeFlipbookTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            _bindings[TimelineTrackNames.GetDrawCameraSelectTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            _bindings[TimelineTrackNames.GetSpringBoneSlowTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            _bindings[TimelineTrackNames.GetSpringBoneControlTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            _bindings[TimelineTrackNames.GetCharacterWindVolumeTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            _bindings[TimelineTrackNames.GetCharacterPartsAmbientLight(trackCharIdx, s.isInsertCharacter)] = cm;

            try { cm.UpdateMeshView(!isLoadInActive); } catch { }
        }

        // Spawn & bind MusicItems (band instruments & handheld props — matching CharacterNode.SetupAndBindMusicItem)
        SetupMusicItems(charaRoot, slots, mvInfos, heights, heelOffsets);

        // Register in MusicVideoModel & apply camera height offset adjustment
        var mvCharModel = new MusicVideoCharacterModel(modelArray, mvInfos);
        mvModel.RegisterMainCharacterModel(mvCharModel);
        try
        {
            SekaiCharacterReflectionOffSettings.SetMemberNum(slots.Length);
            SekaiCharacterReflectionOffSettings.ClearCharacterReflection();
        }
        catch { }

        if (_camAdjustment != null && slots.Length > 0)
        {
            try { _camAdjustment.SetCharacterHeight(heights, heelOffsets, defaultHeelOffsets); }
            catch (Exception ex) { Debug.LogWarning($"[MvViewer] CameraAdjustment.SetCharacterHeight warning: {ex.Message}"); }
        }
    }

    private void SetupMusicItems(
        Transform charaRoot,
        SlotConfig[] slots,
        Sekai.Core.CharacterInfo[] mvInfos,
        float[] heights,
        float[] heelOffsets)
    {
        int count = Math.Min(slots.Length, mvInfos.Length);
        for (int i = 0; i < count; i++)
        {
            var items = mvInfos[i].MusicItemInfos;
            if (items == null || items.Length == 0) continue;
            bool isInsert = slots[i].isInsertCharacter;

            for (int m = 0; m < items.Length; m++)
            {
                var info = items[m];
                if (info.Id <= 0) continue;

                string baseKey = $"MusicItem{i}_{m}";
                string mvKey = baseKey + "_MV";
                string opKey = TimelineTrackNames.GetMusicItemOpacityTrackName(i, m, isInsert);
                string opKeyStd = baseKey + "_Opacity";
                string uvKey = TimelineTrackNames.GetMusicItemUVScrollTrackName(i, m, isInsert);
                string uvKeyStd = baseKey + "_UvScroll";
                string scaleKey = TimelineTrackNames.GetMusicItemScaleOverrideTrackName(i, m);

                if (!_bindings.ContainsKey(baseKey) && !_bindings.ContainsKey(mvKey) && !_bindings.ContainsKey(opKey) && !_bindings.ContainsKey(opKeyStd))
                    continue;

                string itemDir = $"{OnDemandRoot}live_pv/model/music_item/{info.Id:D4}";
                var prefab = LoadAsset<GameObject>(itemDir + "/item.prefab") ?? FindFirstAssetInFolder<GameObject>(itemDir);
                if (prefab == null)
                {
                    Debug.LogWarning($"[MvViewer] Missing MusicItem prefab for id={info.Id:D4} (slot {i}, item {m}) at {itemDir}");
                    continue;
                }

                var itemGo = Instantiate(prefab, charaRoot);
                itemGo.name = baseKey;
                CloneRendererMaterials(itemGo);

                var mim = itemGo.GetComponent<MusicItemModel>() ?? itemGo.AddComponent<MusicItemModel>();
                try
                {
                    mim.Setup(heights[i] > 0.1f ? heights[i] : 1.58f, heelOffsets[i]);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[MvViewer] MusicItemModel.Setup warning ({baseKey}, id={info.Id:D4}): {ex.Message}");
                }
                try { mim.SetUseNonDefaultShader(info.UseNonDefaultShader); } catch { }
                try { mim.FormationId = i; } catch { }
                SetLayerRecursive(itemGo, LayerID.LiveMV);
                try { _musicItemStartMethod?.Invoke(mim, null); } catch { }

                _musicItems.Add(mim);
                _bindings[baseKey] = itemGo;
                _bindings[mvKey] = itemGo;
                _bindings[opKey] = mim;
                _bindings[opKeyStd] = mim;
                _bindings[uvKey] = mim;
                _bindings[uvKeyStd] = mim;
                _bindings[scaleKey] = mim;
            }
        }

        try { SekaiMusicItemSettings.ClearTransparentMusicItem(); } catch { }
        if (_musicItems.Count > 0)
            Debug.Log($"[MvViewer] SETUP MusicItems spawned: {_musicItems.Count}");
    }

    private static void CloneRendererMaterials(GameObject rootObj)
    {
        foreach (var r in rootObj.GetComponentsInChildren<Renderer>(true))
        {
            var mats = r.sharedMaterials;
            if (mats == null || mats.Length == 0) continue;
            var cloned = new Material[mats.Length];
            for (int i = 0; i < mats.Length; i++)
                cloned[i] = mats[i] != null ? Instantiate(mats[i]) : null;
            r.sharedMaterials = cloned;
        }
    }

    private CharacterModel AssembleCharacterV2(SlotConfig s, float heightMeters, Transform parent, CharacterLightData lightData)
    {
        // Load body prefab (matching Sekai.Core.ModelPrefabType: 0=Default/body, 1=Sit/sit_body, 2=Guitar/guitar_body)
        string bodyDir = $"{OnDemandRoot}live_pv/model/characterv2/body/{s.bodyName}/{s.bodyType}/";
        string bodyPrefabName = s.prefabType == 1 ? "sit_body.prefab" : (s.prefabType == 2 ? "guitar_body.prefab" : "body.prefab");
        GameObject bodyPrefab = LoadAsset<GameObject>(bodyDir + bodyPrefabName) ?? LoadAsset<GameObject>(bodyDir + "body.prefab");
        if (bodyPrefab == null)
        {
            Debug.LogError($"[MvViewer] Missing body prefab at {bodyDir}{bodyPrefabName}");
            return null;
        }

        string facePath = $"{OnDemandRoot}live_pv/model/characterv2/face/{s.faceName}/face.prefab";
        GameObject facePrefab = LoadAsset<GameObject>(facePath);
        if (facePrefab == null)
        {
            Debug.LogError($"[MvViewer] Missing face prefab at {facePath}");
            return null;
        }

        var partsGroup = new CharacterModelPartsGroup
        {
            AssetBundleNames = new List<string>
            {
                $"live_pv/model/characterv2/face/{s.faceName}",
                $"live_pv/model/characterv2/body/{s.bodyName}/{s.bodyType}"
            },
            Face = new CharacterModelParts { Prefab = facePrefab },
            Body = new CharacterModelParts { Prefab = bodyPrefab },
        };

        // Optional body color variation textures (tex_body_C / S / H)
        if (!string.IsNullOrEmpty(s.bodyColorBundle))
        {
            string colDir = OnDemandRoot + s.bodyColorBundle + "/";
            var texC = LoadTextureByStem(colDir, "tex_body_C");
            var texS = LoadTextureByStem(colDir, "tex_body_S");
            var texH = LoadTextureByStem(colDir, "tex_body_H");
            if (texC != null && texS != null && texH != null)
            {
                partsGroup.Body.HasColorTexture = true;
                partsGroup.Body.ColorTexture = texC;
                partsGroup.Body.ShadowTexture = texS;
                partsGroup.Body.ValueTexture = texH;
            }
        }

        // Optional head accessory
        string accessoryPart = "";
        if (!string.IsNullOrEmpty(s.headName))
        {
            string headPath = $"{OnDemandRoot}live_pv/model/characterv2/head_optional/{s.headName}/optional.prefab";
            var headPrefab = LoadAsset<GameObject>(headPath);
            if (headPrefab != null)
            {
                partsGroup.Accessory = new CharacterModelParts { Prefab = headPrefab };
                string[] segs = s.headName.Split('/');
                accessoryPart = segs.Length > 0 ? segs[segs.Length - 1] : "";
                if (!string.IsNullOrEmpty(s.headColorBundle))
                {
                    string hColDir = OnDemandRoot + s.headColorBundle + "/";
                    var tc = LoadTextureByStem(hColDir, "tex_acc_C");
                    var ts = LoadTextureByStem(hColDir, "tex_acc_S");
                    var th = LoadTextureByStem(hColDir, "tex_acc_H");
                    if (tc != null && ts != null && th != null)
                    {
                        partsGroup.Accessory.HasColorTexture = true;
                        partsGroup.Accessory.ColorTexture = tc;
                        partsGroup.Accessory.ShadowTexture = ts;
                        partsGroup.Accessory.ValueTexture = th;
                    }
                }
            }
        }

        // Instantiate body & face and clone shared materials BEFORE ModelUtility mutates color variation textures
        var faceGo = Instantiate(facePrefab, parent);
        var bodyGo = Instantiate(bodyPrefab, parent);

        if (partsGroup.Body.HasColorTexture)
        {
            var bodySmr = bodyGo.GetComponentInChildren<SkinnedMeshRenderer>(true);
            if (bodySmr != null && bodySmr.sharedMaterial != null)
            {
                bodySmr.sharedMaterial = Instantiate(bodySmr.sharedMaterial);
            }
        }

        var cm = bodyGo.AddComponent<CharacterModel>();
        ModelUtility.CreateCharacterGameObject(cm, bodyGo, faceGo, partsGroup, accessoryPart, heightMeters, combineMesh: false);

        // Rebind Animator AFTER ModelCombineSetup swaps Neck/Head so all bone tracks bind to the merged Face/Hair skeleton
        var anim = bodyGo.GetComponent<Animator>();
        if (anim != null)
        {
            anim.Rebind();
            anim.Update(0f);
        }

        // Clone accessory material if color variation was applied so we don't dirty asset files
        Color skin0 = ParseHexColor(s.skinColor, new Color(1f, 0.96f, 0.91f));
        Color skin1 = ParseHexColor(s.skinShadow1, new Color(0.95f, 0.71f, 0.80f));
        Color skin2 = ParseHexColor(s.skinShadow2, new Color(0.91f, 0.51f, 0.65f));

        cm.Setup(
            s.characterId,
            new CharacterSetupSignals(s.isHeelOffset),
            heightMeters,
            lightData,
            new[] { skin0, skin1, skin2 }
        );

        return cm;
    }

    private void SetupPenlight(Transform penRoot, MusicVideoData mvData, MusicVideoModel mvModel)
    {
        int pid = mvData.StageInfo.PenlightInfo.Id;
        if (pid <= 0) return;
        string penPath = $"{OnDemandRoot}live_pv/model/penlight/{pid:D4}/penlight.prefab";
        var prefab = LoadAsset<GameObject>(penPath);
        if (prefab == null) return;

        var go = Instantiate(prefab, penRoot, false);
        go.name = "Penlight";
        var param = go.GetComponent<PenlightParameter>();
        if (param != null)
        {
            try { param.Initialize(); } catch { }
        }
        foreach (var t in go.GetComponentsInChildren<Transform>(true))
        {
            _bindings[t.name] = t.gameObject;
        }
        _bindings["penlight"] = go;
        SetLayerRecursive(go, LayerID.LiveMV);
        mvModel.RegisterMainPenlightModel(new MusicVideoPenlightModel(go));
    }

    private void BindAllTimelines()
    {
        int totalBound = 0;
        int totalFallback = 0;
        int totalUnbound = 0;
        foreach (var dir in _directors)
        {
            var tl = dir.playableAsset as TimelineAsset;
            if (tl == null) continue;
            bool isEffectDir = dir.name.StartsWith("Effect", StringComparison.OrdinalIgnoreCase);
            foreach (var output in tl.outputs)
            {
                if (_bindings.TryGetValue(output.streamName, out var target) && target != null)
                {
                    bool isFallback = !isEffectDir && target == _timelineFallbackRoot;
                    UnityEngine.Object resolved = ResolveBindingTarget(target, output.outputTargetType);
                    dir.SetGenericBinding(output.sourceObject, resolved);
                    totalBound++;
                    if (isFallback)
                    {
                        totalFallback++;
                        if (_loggedUnbound.Add(output.streamName))
                            Debug.Log($"[MvViewer] Fallback-bound track: '{output.streamName}' ({output.outputTargetType?.Name ?? "Object"}) in {dir.name}");
                    }
                }
                else
                {
                    totalUnbound++;
                    if (_loggedUnbound.Add(output.streamName))
                        Debug.LogWarning($"[MvViewer] Unbound track: '{output.streamName}' in {dir.name}");
                }
            }
            dir.time = 0.0;
            dir.Evaluate();
        }
        Debug.Log($"[MvViewer] SETUP Bound {totalBound} tracks across {_directors.Count} timelines (fallback={totalFallback}, unbound={totalUnbound})");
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

        _audioClip = LoadWavClip(_cfg.audioWavPath);
        if (_audioClip == null) return;

        // Determine audio alignment vs timeline duration:
        // If WAV length matches timeline duration within 2s, both include the same lead-in (offset = 0).
        // If WAV is longer by ~fillerSec, audio starts at fillerSec.
        double diff = _audioClip.length - _timelineDuration;
        if (_cfg.fillerSec > 0.5f && Math.Abs(diff - _cfg.fillerSec) < 2.5)
        {
            _audioOffsetSec = _cfg.fillerSec;
        }
        else
        {
            _audioOffsetSec = 0.0;
        }

        _audioSource = _root.AddComponent<AudioSource>();
        _audioSource.clip = _audioClip;
        _audioSource.playOnAwake = false;
        _audioSource.loop = false;
        _audioSource.spatialBlend = 0f;
        _audioSource.mute = _cfg.muteAudio;
    }

    private void StartAudioAt(double timelineSec)
    {
        if (_audioSource == null || _audioClip == null) return;
        double aTime = timelineSec + _audioOffsetSec;
        if (aTime >= 0.0 && aTime < _audioClip.length - 0.05)
        {
            _audioSource.time = (float)aTime;
            if (!_paused && !_renderMode)
                _audioSource.Play();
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
        if (Input.GetKeyDown(KeyCode.R)) SeekTo(0.0);
        if (Input.GetKeyDown(KeyCode.LeftArrow)) SeekTo(_currentTime - 5.0);
        if (Input.GetKeyDown(KeyCode.RightArrow)) SeekTo(_currentTime + 5.0);

        if (!_paused)
        {
            // Keep locked to audio clock when playing so lipsync never drifts
            if (_audioSource != null && _audioSource.isPlaying)
            {
                _currentTime = Math.Max(0.0, _audioSource.time - _audioOffsetSec);
            }
            else
            {
                _currentTime += Time.deltaTime;
            }

            if (_currentTime >= _timelineDuration)
            {
                _currentTime = 0.0;
                StartAudioAt(0.0);
            }
        }
    }

    private void LateUpdate()
    {
        if (!_ready) return;

        if (_renderMode)
        {
            // Advance timeline at DefaultExecutionOrder(-500) so CameraAdjustment, PostEffectV2,
            // MeshFlareParaController, HeightFogController, and all shader updaters execute
            // their LateUpdate() for frame t BEFORE OnLateRenderTick() captures _mainCam.Render().
            StepRenderEvaluate();
            return;
        }

        EvaluateAll(_currentTime);
    }

    internal void OnLateRenderTick()
    {
        if (!_ready || !_renderMode) return;
        StepRenderCapture();
    }

    private void EvaluateAll(double t)
    {
        for (int i = 0; i < _directors.Count; i++)
        {
            var dir = _directors[i];
            if (dir != null && dir.playableAsset != null)
            {
                dir.time = t;
                dir.Evaluate();
            }
        }

        if (_cfg.enableSpringBones && !_paused)
        {
            for (int i = 0; i < _springManagers.Count; i++)
            {
                var sm = _springManagers[i];
                if (sm != null && sm.gameObject.activeInHierarchy)
                {
                    try { sm.UpdateDynamics(); } catch { }
                }
            }
        }

        for (int i = 0; i < _musicItems.Count; i++)
        {
            var mim = _musicItems[i];
            if (mim != null && mim.gameObject.activeInHierarchy)
            {
                try { _musicItemLateUpdateMethod?.Invoke(mim, null); } catch { }
            }
        }

        for (int i = 0; i < _characters.Count; i++)
        {
            var cm = _characters[i];
            if (cm != null && cm.gameObject.activeInHierarchy)
            {
                try { _charaUpdateMethod?.Invoke(cm, null); } catch { }
            }
        }

        for (int i = 0; i < _hairs.Count; i++)
        {
            var h = _hairs[i];
            if (h != null && h.gameObject.activeInHierarchy)
            {
                try { h.OnUpdate(); } catch { }
            }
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
        if (!_paused) StartAudioAt(_currentTime);
        else if (_audioSource != null && _audioClip != null)
        {
            double aTime = _currentTime + _audioOffsetSec;
            if (aTime >= 0.0 && aTime < _audioClip.length)
                _audioSource.time = (float)aTime;
        }
    }

    // =========================================================================
    // Deterministic MP4 Export (FFmpeg rawvideo + optional AAC song audio mux)
    // =========================================================================
    private void BeginRender()
    {
        int w = Mathf.Clamp(_cfg.width, 320, 3840);
        int h = Mathf.Clamp(_cfg.height, 180, 2160);
        int fps = Mathf.Clamp(_cfg.fps, 15, 60);
        int crf = Mathf.Clamp(_cfg.crf, 12, 35);

        _renderStartSec = Math.Max(0.0, _cfg.startSec);
        double maxDur = _cfg.maxDurationSec > 0.1f ? _cfg.maxDurationSec : (_timelineDuration - _renderStartSec);
        _renderEndSec = Math.Min(_timelineDuration, _renderStartSec + maxDur);
        if (_renderEndSec <= _renderStartSec + 0.05)
            _renderEndSec = _renderStartSec + Math.Max(1.0, _timelineDuration);

        _totalRenderFrames = Math.Max(1, (int)Math.Ceiling((_renderEndSec - _renderStartSec) * fps));
        _renderedFrames = 0;
        _renderFinished = false;

        Time.captureFramerate = fps;
        Application.runInBackground = true;

        _recordRT = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
        _recordRT.Create();
        _readTex = new Texture2D(w, h, TextureFormat.RGBA32, false);

        string outPath = _cfg.outputMp4Path;
        Directory.CreateDirectory(Path.GetDirectoryName(outPath));

        bool muxAudio = !_cfg.muteAudio && !string.IsNullOrEmpty(_cfg.audioWavPath) && File.Exists(_cfg.audioWavPath);
        double audioStart = Math.Max(0.0, _renderStartSec + _audioOffsetSec);

        string args;
        if (muxAudio)
        {
            args = string.Format(
                CultureInfo.InvariantCulture,
                "-y -f rawvideo -pix_fmt rgba -s {0}x{1} -r {2} -i - -ss {3:F3} -i \"{4}\" -vf vflip -af apad -map 0:v:0 -map 1:a:0 -c:v libx264 -preset fast -crf {5} -pix_fmt yuv420p -c:a aac -b:a 192k -movflags +faststart -shortest \"{6}\"",
                w, h, fps, audioStart, _cfg.audioWavPath, crf, outPath
            );
        }
        else
        {
            args = string.Format(
                CultureInfo.InvariantCulture,
                "-y -f rawvideo -pix_fmt rgba -s {0}x{1} -r {2} -i - -vf vflip -c:v libx264 -preset fast -crf {3} -pix_fmt yuv420p -movflags +faststart \"{4}\"",
                w, h, fps, crf, outPath
            );
        }

        Debug.Log($"[MvViewer] SETUP Starting FFmpeg ({w}x{h} @ {fps}fps, {_totalRenderFrames} frames, audio={muxAudio}): {outPath}");
        var psi = new ProcessStartInfo("ffmpeg", args)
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

        // Warm up at startSec and settle SpringBones so hair doesn't snap on mid-song start
        EvaluateAll(_renderStartSec);
        try { _camAdjLateUpdateMethod?.Invoke(_camAdjustment, null); } catch { }
        try { _postEffectLateUpdateMethod?.Invoke(_postEffect, null); } catch { }
        for (int i = 0; i < _characters.Count; i++)
        {
            if (_characters[i] != null)
            {
                try { _characters[i].CalmDownSpringBone(); } catch { }
            }
        }

        // Attach post-LateUpdate capture hook
        var hookGo = new GameObject("RenderEndHook");
        hookGo.transform.SetParent(_root.transform, false);
        hookGo.AddComponent<RenderEndHook>().Owner = this;
    }

    private double _pendingRenderTime;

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

    private void StepRenderCapture()
    {
        if (_renderFinished || _renderedFrames >= _totalRenderFrames) return;

        // Also guarantee PostEffectV2 & CameraAdjustment have applied frame t even if component order varied
        if (_camAdjustment != null) { try { _camAdjLateUpdateMethod?.Invoke(_camAdjustment, null); } catch { } }
        if (_postEffect != null) { try { _postEffectLateUpdateMethod?.Invoke(_postEffect, null); } catch { } }

        double t = _pendingRenderTime;

        var prevTarget = _mainCam.targetTexture;
        var prevActive = RenderTexture.active;
        _mainCam.targetTexture = _recordRT;
        _mainCam.Render();
        RenderTexture.active = _recordRT;
        _readTex.ReadPixels(new Rect(0, 0, _recordRT.width, _recordRT.height), 0, 0, false);
        _readTex.Apply(false, false);
        RenderTexture.active = prevActive;
        _mainCam.targetTexture = prevTarget;

        byte[] raw = _readTex.GetRawTextureData();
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

        if (_renderedFrames >= _totalRenderFrames)
        {
            FinishRender();
        }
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
        try { _ffmpegIn?.Flush(); _ffmpegIn?.Close(); } catch { }
        _ffmpegIn = null;
        if (_ffmpeg != null)
        {
            try
            {
                if (!_ffmpeg.WaitForExit(60000)) _ffmpeg.Kill();
                code = _ffmpeg.ExitCode;
            }
            catch { code = 1; }
            _ffmpeg.Dispose();
            _ffmpeg = null;
        }
        if (_recordRT != null)
        {
            if (_mainCam != null && _mainCam.targetTexture == _recordRT) _mainCam.targetTexture = null;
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
    // Interactive On-Screen HUD (Live Mode)
    // =========================================================================
    private void OnGUI()
    {
        if (!_ready || !_showHud || _renderMode) return;

        float barH = 66f;
        float margin = 16f;
        float barW = Screen.width - margin * 2f;
        float barY = Screen.height - barH - margin;

        GUI.color = new Color(0.05f, 0.07f, 0.11f, 0.84f);
        GUI.DrawTexture(new Rect(margin, barY, barW, barH), Texture2D.whiteTexture);
        GUI.color = Color.white;

        float x = margin + 12f;
        float y = barY + 8f;

        // Top row: Title, time, FPS, buttons
        string timeStr = $"{FormatTime(_currentTime)} / {FormatTime(_timelineDuration)}";
        GUI.Label(new Rect(x, y, 420f, 22f), $"<b>{_cfg.mvId} — {_cfg.title}</b>   |   {timeStr}   |   {_fpsSmooth:F0} fps");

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

        // Bottom row: timeline scrub slider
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

    // =========================================================================
    // Asset & WAV Helpers
    // =========================================================================
    private static T LoadAsset<T>(string assetPath) where T : UnityEngine.Object
    {
#if UNITY_EDITOR
        return AssetDatabase.LoadAssetAtPath<T>(assetPath);
#else
        return null;
#endif
    }

    private static T FindFirstAssetInFolder<T>(string folderPath) where T : UnityEngine.Object
    {
#if UNITY_EDITOR
        if (!AssetDatabase.IsValidFolder(folderPath)) return null;
        string[] guids = AssetDatabase.FindAssets($"t:{typeof(T).Name}", new[] { folderPath });
        foreach (string g in guids)
        {
            var obj = AssetDatabase.LoadAssetAtPath<T>(AssetDatabase.GUIDToAssetPath(g));
            if (obj != null) return obj;
        }
#endif
        return null;
    }

    private static Texture2D LoadTextureByStem(string folderPath, string stem)
    {
#if UNITY_EDITOR
        string[] exts = { ".png", ".tga", ".jpg", ".asset" };
        foreach (string ext in exts)
        {
            var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(folderPath + stem + ext);
            if (tex != null) return tex;
            tex = AssetDatabase.LoadAssetAtPath<Texture2D>(folderPath + stem.ToLowerInvariant() + ext);
            if (tex != null) return tex;
        }
        // Fallback: search folder for matching stem case-insensitively
        string trimmed = folderPath.TrimEnd('/');
        if (AssetDatabase.IsValidFolder(trimmed))
        {
            foreach (string g in AssetDatabase.FindAssets("t:Texture2D", new[] { trimmed }))
            {
                string p = AssetDatabase.GUIDToAssetPath(g);
                if (string.Equals(Path.GetFileNameWithoutExtension(p), stem, StringComparison.OrdinalIgnoreCase))
                    return AssetDatabase.LoadAssetAtPath<Texture2D>(p);
            }
        }
#endif
        return null;
    }

    private static void SetLayerRecursive(GameObject go, int layer)
    {
        if (go == null || layer < 0) return;
        foreach (var t in go.GetComponentsInChildren<Transform>(true))
            t.gameObject.layer = layer;
    }

    private static Color ParseHexColor(string hex, Color fallback)
    {
        if (!string.IsNullOrEmpty(hex) && UnityEngine.ColorUtility.TryParseHtmlString(hex, out Color c))
            return c;
        return fallback;
    }

    private static AudioClip LoadWavClip(string path)
    {
        try
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length < 44) return null;

            int channels = 2;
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

            if (dataOffset < 0 || dataSize <= 0 || bitsPerSample != 16) return null;

            int sampleCount = dataSize / 2;
            float[] samples = new float[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                short s = BitConverter.ToInt16(data, dataOffset + i * 2);
                samples[i] = s / 32768f;
            }

            var clip = AudioClip.Create(Path.GetFileNameWithoutExtension(path), sampleCount / channels, channels, sampleRate, false);
            clip.SetData(samples, 0);
            return clip;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[MvViewer] Failed to load WAV {path}: {ex.Message}");
            return null;
        }
    }
}
