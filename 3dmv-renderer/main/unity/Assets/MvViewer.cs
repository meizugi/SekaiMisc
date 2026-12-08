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

/// <summary>
/// Offline Project SEKAI 3DMV Live Viewer & Deterministic MP4 Exporter.
/// Reads mv_config.json (MV ID, cast/costume overrides, optional World Link Cut-In scenes, audio WAV, render settings),
/// assembles modular V2 characters via the game's ModelUtility, binds all 6 timelines per player, and runs either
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
        public string appMode = "3dmv"; // "3dmv" or "gacha"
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
        public bool trimSilentIntro = true;
        public bool enableSpringBones = true;
        public bool enableDof = true;
        public bool enableCutIn;
        public string[] cutInChildIds;
        public int[] officialSlotCharIds;
        public string[] bundleFiles;
        public string ffmpegPath;
        public string outputMp4Path;
        public SlotConfig[] slots;
    }

    private struct BundleAssetEntry
    {
        public AssetBundle bundle;
        public string exactName;
    }

    private static bool _useRuntimeBundles;
    private static readonly List<AssetBundle> _loadedBundles = new List<AssetBundle>();
    private static readonly Dictionary<string, BundleAssetEntry> _bundleAssetIndex = new Dictionary<string, BundleAssetEntry>(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Shader> _desktopShaders = new Dictionary<string, Shader>(StringComparer.Ordinal);

    private sealed class MvPlayerContext
    {
        public string mvId;
        public bool isCutIn;
        public int cutInIndex;
        public MusicVideoData mvData;
        public SlotConfig[] slots;
        public GameObject root;
        public GameObject timelineFallbackRoot;
        public GameObject contentRoot;
        public GameObject effectRoot;
        public LiveEffectTimelineManager effectTimelineManager;
        public readonly List<PlayableDirector> directors = new List<PlayableDirector>();
        public readonly List<CharacterModel> characters = new List<CharacterModel>();
        public readonly List<MusicItemModel> musicItems = new List<MusicItemModel>();
        public readonly List<SekaiCharacterHair> hairs = new List<SekaiCharacterHair>();
        public readonly List<SpringManager> springManagers = new List<SpringManager>();
        public readonly List<CopyTransform> copyTransforms = new List<CopyTransform>();
        public readonly Dictionary<string, UnityEngine.Object> bindings = new Dictionary<string, UnityEngine.Object>();
        public Camera cam;
        public PostEffectV2 postEffect;
        public CameraAdjustment camAdjustment;
        public SubCamera subCam;
        public CameraAdjustment subCamAdjustment;
        public MeshFlareParaController meshFlare;
        public bool enablePlanarReflection;
        public bool enablePlanarReflectionSorting;
        public bool enableEffectDistortion;
        public double timelineDuration;
        public bool isWarming;

        public void SetVisualActive(bool active)
        {
            if (contentRoot != null && contentRoot.activeSelf != active)
                contentRoot.SetActive(active);
            if (effectRoot != null && effectRoot.activeSelf != active)
                effectRoot.SetActive(active);
            if (effectTimelineManager != null)
                effectTimelineManager.SetTimelineActive(active);
        }
    }

    private sealed class CutInSegment
    {
        public int cutinIndex;
        public double start;
        public double duration;
        public double end;
        public float entryIn;
        public float entryOut;
        public float exitIn;
        public float exitOut;
        public Color entryColor;
        public Color exitColor;
        public MvPlayerContext player;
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
    private MvPlayerContext _mainPlayer;
    private MvPlayerContext _activePlayer;
    private readonly List<MvPlayerContext> _players = new List<MvPlayerContext>();
    private readonly List<CutInSegment> _cutInSegments = new List<CutInSegment>();

    private AudioSource _audioSource;
    private AudioClip _audioClip;
    private MethodInfo _charaUpdateMethod;
    private MethodInfo _musicItemStartMethod;
    private MethodInfo _musicItemLateUpdateMethod;
    private MethodInfo _postEffectLateUpdateMethod;
    private MethodInfo _applySekaiDofMethod;
    private MethodInfo _camAdjLateUpdateMethod;
    private MethodInfo _meshFlareUpdateMethod;
    private MethodInfo _copyTransformLateUpdateMethod;
    private MethodInfo _subCamLateUpdateMethod;
    private FieldInfo _updatableMgrInstanceField;
    private MethodInfo _updatableMgrUpdateMethod;
    private FieldInfo _copyTransformParentNameField;
    private FieldInfo _copyTransformTargetField;
    private FieldInfo _copyTransformInitField;
    private FieldInfo _peFadeOutField;
    private FieldInfo _peFadeOutLerpField;
    private FieldInfo _peFadeOutBeforePropField;
    private FieldInfo _peFadeOutBeforePropLerpField;

    private double _timelineDuration = 120.0;
    private double _audioOffsetSec = 0.0;
    private double _autoStartSec = -1.0;
    private string _autoStartReason = "unset";
    private double _currentTime;
    private bool _paused;
    private bool _showHud = true;
    private bool _ready;
    private float _fpsSmooth = 60f;

    // Cut-in transition overlay
    private Color _cutInTransColor = Color.white;
    private float _cutInTransAlpha;
    private Material _transitionMat;

    // Render / FFmpeg state
    private bool _renderMode;
    private bool _renderFinished;
    private RenderTexture _recordRT;
    private Texture2D _readTex;
    private Process _ffmpeg;
    private Stream _ffmpegIn;
    private BlockingCollection<byte[]> _ffmpegQueue;
    private Thread _ffmpegWriterThread;
    private volatile Exception _ffmpegWriteError;
    private int _renderedFrames;
    private int _totalRenderFrames;
    private double _renderStartSec;
    private double _renderEndSec;
    private double _pendingRenderTime;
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

        if (string.Equals(_cfg.appMode, "gacha", StringComparison.OrdinalIgnoreCase))
        {
            Debug.Log("[MvViewer] Dispatching to GachaViewer (appMode=gacha)");
            var gachaGo = new GameObject("GachaViewer");
            gachaGo.AddComponent<GachaViewer>();
            enabled = false;
            return;
        }

        _renderMode = string.Equals(_cfg.mode, "render", StringComparison.OrdinalIgnoreCase);
        _showHud = !_renderMode;
        Application.runInBackground = true;
        if (_renderMode)
        {
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
        }

        Debug.Log($"[MvViewer] SETUP MV={_cfg.mvId} ({_cfg.title}) mode={_cfg.mode} slots={(_cfg.slots != null ? _cfg.slots.Length : 0)} cutIn={_cfg.enableCutIn} bundles={(_cfg.bundleFiles != null ? _cfg.bundleFiles.Length : 0)}");

        try
        {
            InitRuntimeBundles();
            BuildSceneRuntime();
        }
        catch (Exception ex)
        {
            Debug.LogError($"[MvViewer] BuildSceneRuntime failed: {ex}");
#if UNITY_EDITOR
            if (_renderMode) EditorApplication.Exit(1);
#else
            if (_renderMode) Application.Quit(1);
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
            _currentTime = DefaultStartSec();
            EvaluateAll(_currentTime);
            StartAudioAt(_currentTime);
        }
    }

    private void OnDestroy()
    {
        StopRenderResources();
        if (_transitionMat != null)
        {
            Destroy(_transitionMat);
            _transitionMat = null;
        }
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
        CleanupRuntimeBundles();
    }

    private void BuildSceneRuntime()
    {
        _root = new GameObject($"MV_{_cfg.mvId}");
        _root.AddComponent<AudioListener>();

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

        _charaUpdateMethod = typeof(CharacterModel).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _musicItemStartMethod = typeof(MusicItemModel).GetMethod("Start", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _musicItemLateUpdateMethod = typeof(MusicItemModel).GetMethod("LateUpdate", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _postEffectLateUpdateMethod = typeof(PostEffectV2).GetMethod("LateUpdate", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _applySekaiDofMethod = typeof(PostEffectV2).GetMethod("ApplySekaiDoF", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _camAdjLateUpdateMethod = typeof(CameraAdjustment).GetMethod("LateUpdate", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _meshFlareUpdateMethod = typeof(MeshFlareParaController).GetMethod("UpdatePositionAndScale", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _copyTransformLateUpdateMethod = typeof(CopyTransform).GetMethod("LateUpdate", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _subCamLateUpdateMethod = typeof(SubCamera).GetMethod("LateUpdate", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _updatableMgrInstanceField = typeof(CP.Updatable.UpdatableManager).GetField("instance", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        _updatableMgrUpdateMethod = typeof(CP.Updatable.UpdatableManager).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _copyTransformParentNameField = typeof(CopyTransform).GetField("parentNodeName", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _copyTransformTargetField = typeof(CopyTransform).GetField("target", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _copyTransformInitField = typeof(CopyTransform).GetField("isInitialized", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _peFadeOutField = typeof(PostEffectV2).GetField("fadeOut", BindingFlags.Instance | BindingFlags.NonPublic);
        _peFadeOutLerpField = typeof(PostEffectV2).GetField("fadeOutLerp", BindingFlags.Instance | BindingFlags.NonPublic);
        _peFadeOutBeforePropField = typeof(PostEffectV2).GetField("fadeOutBeforeProp", BindingFlags.Instance | BindingFlags.NonPublic);
        _peFadeOutBeforePropLerpField = typeof(PostEffectV2).GetField("fadeOutBeforePropLerp", BindingFlags.Instance | BindingFlags.NonPublic);

        string mvDataPath = $"{OnDemandRoot}live_pv/mv_data/{_cfg.mvId}/data.asset";
        MusicVideoData mainMvData = LoadAsset<MusicVideoData>(mvDataPath);
        if (mainMvData == null)
        {
            throw new InvalidOperationException($"Missing MusicVideoData at {mvDataPath}");
        }

        string[] cutInIds = (_cfg.enableCutIn && _cfg.cutInChildIds != null) ? _cfg.cutInChildIds : Array.Empty<string>();
        var mvModel = new MusicVideoModel(cutInIds.Length);
        var instProp = typeof(MusicVideoModel).GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
        instProp?.SetValue(null, mvModel);
        var typeProp = typeof(MusicVideoModel).GetProperty("current3DType", BindingFlags.Public | BindingFlags.Instance);
        typeProp?.SetValue(mvModel, Sekai.Rendering.Setup3DUtility.SetupType.Setup3DType.MusicVideo);

        _players.Clear();
        _cutInSegments.Clear();

        _mainPlayer = BuildPlayerContext(
            mvId: _cfg.mvId,
            mvData: mainMvData,
            parentMvData: null,
            slots: _cfg.slots ?? Array.Empty<SlotConfig>(),
            isCutIn: false,
            cutInIndex: 0,
            mvModel: mvModel,
            parentRoot: _root.transform
        );
        _players.Add(_mainPlayer);
        _timelineDuration = _mainPlayer.timelineDuration;

        // Build Cut-In contexts if enabled
        var cutInPlayers = new MvPlayerContext[cutInIds.Length];
        if (cutInIds.Length > 0)
        {
            for (int c = 0; c < cutInIds.Length; c++)
            {
                string childId = cutInIds[c];
                if (string.IsNullOrEmpty(childId)) continue;
                string childPath = $"{OnDemandRoot}live_pv/mv_data/{childId}/data.asset";
                var childMvData = LoadAsset<MusicVideoData>(childPath);
                if (childMvData == null)
                {
                    Debug.LogWarning($"[MvViewer] Missing Cut-In MusicVideoData at {childPath}");
                    continue;
                }

                SlotConfig[] childSlots = BuildCutInSlots(childMvData);
                var ctx = BuildPlayerContext(
                    mvId: childId,
                    mvData: childMvData,
                    parentMvData: mainMvData,
                    slots: childSlots,
                    isCutIn: true,
                    cutInIndex: c,
                    mvModel: mvModel,
                    parentRoot: _root.transform
                );
                ctx.SetVisualActive(false);
                cutInPlayers[c] = ctx;
                _players.Add(ctx);
            }

            LoadCutInSegments(_cfg.mvId, cutInPlayers);
            Debug.Log($"[MvViewer] SETUP Cut-In enabled: children={cutInIds.Length}, segments={_cutInSegments.Count}");
        }

        // Disable shadows on all character SMRs & force matrix recalculation across Main + Cut-In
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

        SetupAudio();

        _activePlayer = _mainPlayer;
        ActivatePlayer(_mainPlayer);
        EvaluateAll(0.0);

        Debug.Log($"[MvViewer] SETUP Complete: players={_players.Count}, chars={_mainPlayer.characters.Count}, musicItems={_mainPlayer.musicItems.Count}, audioDur={(_audioClip != null ? _audioClip.length : 0f):F2}s, audioOffset={_audioOffsetSec:F2}s");
    }

    private SlotConfig[] BuildCutInSlots(MusicVideoData childMvData)
    {
        var mainSlots = _cfg.slots ?? Array.Empty<SlotConfig>();
        var officialIds = _cfg.officialSlotCharIds ?? Array.Empty<int>();
        var mvInfos = childMvData.CharacterInfos ?? Array.Empty<Sekai.Core.CharacterInfo>();
        if (mainSlots.Length == 0 || mvInfos.Length == 0)
            return Array.Empty<SlotConfig>();

        var result = new SlotConfig[mvInfos.Length];
        for (int k = 0; k < mvInfos.Length; k++)
        {
            var ci = mvInfos[k];
            int matchIdx = -1;
            for (int p = 0; p < officialIds.Length && p < mainSlots.Length; p++)
            {
                if (officialIds[p] == ci.Id)
                {
                    matchIdx = p;
                    break;
                }
            }
            if (matchIdx < 0)
            {
                for (int p = 0; p < mainSlots.Length; p++)
                {
                    if (mainSlots[p].characterId == ci.Id)
                    {
                        matchIdx = p;
                        break;
                    }
                }
            }
            if (matchIdx < 0)
                matchIdx = Math.Min(k, mainSlots.Length - 1);

            var src = mainSlots[matchIdx];
            result[k] = new SlotConfig
            {
                slot = k,
                characterId = src.characterId,
                heightCm = src.heightCm,
                isMale = src.isMale,
                skinColor = src.skinColor,
                skinShadow1 = src.skinShadow1,
                skinShadow2 = src.skinShadow2,
                bodyName = src.bodyName,
                bodyType = src.bodyType,
                bodyColorBundle = src.bodyColorBundle,
                faceName = src.faceName,
                headName = src.headName,
                headColorBundle = src.headColorBundle,
                isHeelOffset = ci.IsHeelOffset,
                defaultHeelOffset = ci.DefaultHeelOffset,
                useHairShadow = ci.UseHairShadow,
                isInsertCharacter = ci.IsInsertCharacter,
                prefabType = (int)ci.PrefabType,
            };
        }
        return result;
    }

    private void LoadCutInSegments(string mainMvId, MvPlayerContext[] cutInPlayers)
    {
        string cutinPath = $"{OnDemandRoot}live_pv/timeline/{mainMvId}/cutin/timeline.asset";
        var tl = LoadAsset<TimelineAsset>(cutinPath);
        if (tl == null)
        {
            Debug.LogWarning($"[MvViewer] Cut-In timeline not found at {cutinPath}");
            return;
        }

        foreach (var track in tl.GetOutputTracks())
        {
            foreach (var clip in track.GetClips())
            {
                var ci = clip.asset as CutInClip;
                if (ci == null) continue;
                int idx = ci.CutinIndex;
                if (idx < 0 || idx >= cutInPlayers.Length || cutInPlayers[idx] == null)
                    continue;
                _cutInSegments.Add(new CutInSegment
                {
                    cutinIndex = idx,
                    start = clip.start,
                    duration = clip.duration,
                    end = clip.end,
                    entryIn = ci.EntryTransitionInDuration,
                    entryOut = ci.EntryTransitionOutDuration,
                    exitIn = ci.ExitTransitionInDuration,
                    exitOut = ci.ExitTransitionOutDuration,
                    entryColor = ci.EntryTransitionColor,
                    exitColor = ci.ExitTransitionColor,
                    player = cutInPlayers[idx],
                });
            }
        }
        _cutInSegments.Sort((a, b) => a.start.CompareTo(b.start));
    }

    private MvPlayerContext BuildPlayerContext(
        string mvId,
        MusicVideoData mvData,
        MusicVideoData parentMvData,
        SlotConfig[] slots,
        bool isCutIn,
        int cutInIndex,
        MusicVideoModel mvModel,
        Transform parentRoot)
    {
        var ctx = new MvPlayerContext
        {
            mvId = mvId,
            isCutIn = isCutIn,
            cutInIndex = cutInIndex,
            mvData = mvData,
            slots = slots,
            root = new GameObject(isCutIn ? $"CutIn_{cutInIndex}_{mvId}" : "Main"),
        };
        ctx.root.transform.SetParent(parentRoot, false);

        var timelineRoot = new GameObject("Timeline").transform;
        timelineRoot.SetParent(ctx.root.transform, false);
        ctx.timelineFallbackRoot = timelineRoot.gameObject;

        // Visual container toggled on/off during Cut-In switches (Timeline stays active, matching Background3DPlayer)
        ctx.contentRoot = new GameObject("Content");
        ctx.contentRoot.transform.SetParent(ctx.root.transform, false);

        var effectRoot = new GameObject("Effect").transform;
        effectRoot.SetParent(ctx.contentRoot.transform, false);
        ctx.effectRoot = effectRoot.gameObject;

        // 1. Timelines (prefer Character timeline duration so untrimmed 180s light/stage templates do not add dead tail)
        var directorArray = new PlayableDirector[TimelineNames.Length];
        double charTimelineDur = 0.0;
        double maxTimelineDur = 0.0;
        for (int i = 0; i < TimelineNames.Length; i++)
        {
            string tName = TimelineNames[i];
            string tLower = tName.ToLowerInvariant();
            var dirGo = new GameObject(tName + "Timeline");
            dirGo.transform.SetParent(timelineRoot, false);
            var dir = dirGo.AddComponent<PlayableDirector>();
            dir.playOnAwake = false;
            dir.timeUpdateMode = DirectorUpdateMode.Manual;

            string assetPath = $"{OnDemandRoot}live_pv/timeline/{mvId}/{tLower}/timeline.asset";
            var tlAsset = LoadAsset<TimelineAsset>(assetPath);
            if (tlAsset != null)
            {
                dir.playableAsset = tlAsset;
                if (tlAsset.duration > maxTimelineDur)
                    maxTimelineDur = tlAsset.duration;
                if (tLower == "character" && tlAsset.duration > charTimelineDur)
                    charTimelineDur = tlAsset.duration;

                foreach (var output in tlAsset.outputs)
                {
                    if (!ctx.bindings.ContainsKey(output.streamName))
                    {
                        ctx.bindings[output.streamName] = (tName == "Effect") ? effectRoot.gameObject : timelineRoot.gameObject;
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
                    effMgr.Setup(isCutIn, cutInIndex);
                    ctx.effectTimelineManager = effMgr;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[MvViewer] LiveEffectTimelineManager.Setup warning ({mvId}): {ex.Message}");
                }
            }

            ctx.directors.Add(dir);
            directorArray[i] = dir;
        }
        ctx.timelineDuration = charTimelineDur > 10.0 ? charTimelineDur : maxTimelineDur;

        var timelineModel = new MusicVideoTimelineModel(directorArray);
        if (isCutIn) mvModel.RegisterCutInTimelineModel(timelineModel, cutInIndex);
        else mvModel.RegisterMainTimelineModel(timelineModel);

        // 2. Camera
        var camRoot = new GameObject("Camera").transform;
        camRoot.SetParent(ctx.contentRoot.transform, false);
        SetupCamera(ctx, camRoot, mvModel);

        // 3. Lights
        var lightRoot = new GameObject("Light").transform;
        lightRoot.SetParent(ctx.contentRoot.transform, false);
        var lightModel = SetupLights(ctx, lightRoot, mvModel);

        // 4. Stage
        var stageRoot = new GameObject("Stage").transform;
        stageRoot.SetParent(ctx.contentRoot.transform, false);
        SetupStage(ctx, stageRoot, parentMvData, lightModel, mvModel);

        // 5. Characters & Props
        var charaRoot = new GameObject("Character").transform;
        charaRoot.SetParent(ctx.contentRoot.transform, false);
        SetupCharacters(ctx, charaRoot, lightModel, mvModel);

        // 6. Penlight
        var penRoot = new GameObject("Penlight").transform;
        penRoot.SetParent(ctx.contentRoot.transform, false);
        SetupPenlight(ctx, penRoot, mvModel);

        // 7. Bind timelines
        BindAllTimelines(ctx);
        if (_useRuntimeBundles)
            RebindMaterialsInHierarchy(ctx.root);
        return ctx;
    }

    private void SetupCamera(MvPlayerContext ctx, Transform camRoot, MusicVideoModel mvModel)
    {
        var mvData = ctx.mvData;
        var camPrefab = Resources.Load<GameObject>("Core/Common/Camera/MainCamera_MV");
        if (camPrefab == null)
        {
            throw new InvalidOperationException("Missing Resources/Core/Common/Camera/MainCamera_MV.prefab");
        }
        var mainCamRootObj = Instantiate(camPrefab, camRoot, true);
        mainCamRootObj.name = "MainCamera_MV";

        ctx.cam = mainCamRootObj.GetComponentInChildren<Camera>(true);
        if (ctx.cam == null)
            throw new InvalidOperationException("MainCamera_MV prefab has no Camera component");

        var camData = ctx.cam.GetUniversalAdditionalCameraData();
        if (camData != null)
        {
            camData.renderPostProcessing = false;
            camData.requiresDepthTexture = mvData.StageInfo.EnableLensFlare || mvData.StageInfo.EnableHeightFog;
            camData.SetRenderer(5); // SekaiRendererLive
        }

        try { ctx.cam.gameObject.AddComponent<Sekai.Rendering.Components.EnablePostEffectToCameraDecoration>(); } catch { }

        ctx.postEffect = mainCamRootObj.GetComponentInChildren<PostEffectV2>(true);
        if (ctx.postEffect != null)
        {
            try
            {
                ctx.postEffect.Setup(mvData.PostEffectInfo, RenderingQuality.High);
                ctx.postEffect.Reset();
                ctx.postEffect.SetAntiAliasing(AntialiasingMode.None);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MvViewer] PostEffectV2.Setup warning ({ctx.mvId}): {ex.Message}");
            }
        }

        ctx.cam.cullingMask = LayerID.GetMVMainCameraLayerMask();
        ctx.cam.targetTexture = null;

        SetLayerRecursive(mainCamRootObj, LayerID.LiveMV);
        ctx.bindings[mainCamRootObj.name] = mainCamRootObj;
        ctx.bindings["MainCamera"] = mainCamRootObj;

        if (ctx.postEffect != null)
        {
            foreach (string peTrack in PostEffectTrackNames)
                ctx.bindings[peTrack] = ctx.postEffect;
        }

        if (mvData.CameraInfo.HasCameraDecoration)
        {
            string decoPath = $"{OnDemandRoot}live_pv/model/camera_decoration/{ctx.mvId}/decoration.prefab";
            var decoPrefab = LoadAsset<GameObject>(decoPath);
            if (decoPrefab != null)
            {
                var decoObj = Instantiate(decoPrefab, camRoot, false);
                decoObj.name = "CameraDecoration";
                var cd = decoObj.GetComponent<CameraDecoration>() ?? decoObj.AddComponent<CameraDecoration>();
                cd.Setup(ctx.cam);
                SetLayerRecursive(decoObj, LayerID.CameraProp);
                // Solo Virtual Live (30xxxx) camera decorations include a SubCamera LiveMonitor quad
                // whose Virtual Live feed is not driven by standard 3DMV timelines (renders solid white).
                if (ctx.mvId != null && ctx.mvId.Length == 6 && ctx.mvId.StartsWith("3", StringComparison.Ordinal))
                {
                    foreach (var mon in decoObj.GetComponentsInChildren<LiveMonitor>(true))
                    {
                        if (mon != null) mon.gameObject.SetActive(false);
                    }
                }
                ctx.bindings[decoObj.name] = decoObj;
                foreach (var tmp in decoObj.GetComponentsInChildren<TextMeshPro>(true))
                {
                    if (tmp.name.StartsWith("TextOverwrite", StringComparison.Ordinal))
                        ctx.bindings[tmp.gameObject.name] = tmp;
                }
            }
        }

        if (mvData.PostEffectInfo.EnableMeshFlarePara)
        {
            var texData = FindFirstAssetInFolder<MeshFlareParaTexData>($"{OnDemandRoot}live_pv/model/mesh_flare_para/textures/{ctx.mvId}");
            var flarePrefab = LoadAsset<GameObject>($"{OnDemandRoot}live_pv/model/mesh_flare_para/common/meshflarepara.prefab")
                           ?? FindFirstAssetInFolder<GameObject>($"{OnDemandRoot}live_pv/model/mesh_flare_para/common")
                           ?? Resources.Load<GameObject>("Core/Common/MeshFlarePara/MeshFlareParaController")
                           ?? Resources.Load<GameObject>("Core/Common/MeshFlareParaController");
            if (texData != null && flarePrefab != null)
            {
                var flareObj = Instantiate(flarePrefab, camRoot, false);
                var ctrl = flareObj.GetComponent<MeshFlareParaController>();
                if (ctrl != null)
                {
                    try
                    {
                        ctrl.Setup(ctx.cam, texData.Texture2Ds);
                        SetLayerRecursive(flareObj, LayerID.MainCamera);
                        ctx.meshFlare = ctrl;
                        ctx.bindings["MeshFlareParaTrack"] = ctrl;
                        var mfShader = Shader.Find("Sekai/Live/MeshFlarePara");
                        Debug.Log($"[MvViewer] MeshFlarePara ready ({ctx.mvId}): textures={texData.Texture2Ds?.Length ?? 0}, shaderSupported={(mfShader != null && mfShader.isSupported)}");
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning($"[MvViewer] MeshFlarePara.Setup warning ({ctx.mvId}): {ex.Message}");
                    }
                }
            }
        }

        ctx.camAdjustment = mainCamRootObj.GetComponent<CameraAdjustment>();
        var mainCamModel = new MusicVideoCameraModel.MusicVideoMainCameraModel(ctx.cam, ctx.camAdjustment);

        MusicVideoCameraModel.MusicVideoSubCameraModel subCamModel = null;
        bool isSoloVl = ctx.mvId != null && ctx.mvId.Length == 6 && ctx.mvId.StartsWith("3", StringComparison.Ordinal);
        if (mvData.CameraInfo.UseSubCamera && !isSoloVl)
        {
            var subCamPrefab = Resources.Load<GameObject>("Core/Common/Camera/SubCamera");
            if (subCamPrefab != null)
            {
                try
                {
                    var subCamRootObj = Instantiate(subCamPrefab, camRoot, false);
                    subCamRootObj.name = "SubCamera";
                    var subCamComp = subCamRootObj.GetComponentInChildren<SubCamera>(true);
                    if (subCamComp != null)
                    {
                        subCamComp.Setup(10);
                        subCamComp.ApplyCulling(LayerID.GetMVSubCameraLayerMask());
                        subCamComp.Quality = RenderingQuality.High;

                        var lmm = Sekai.Rendering.Utility.System.SingletonMonoBehaviour<LiveMonitorManager>.Instance;
                        if (lmm != null)
                        {
                            if (lmm.subCameraRenderTexture == null)
                                lmm.CreateSubCameraRenderTexture(mvData.CameraInfo.SubCameraResolution, mvData.CameraInfo.SubCameraCustomWidth, mvData.CameraInfo.SubCameraCustomHeight);
                            subCamComp.CurrentCamera.targetTexture = lmm.subCameraRenderTexture;
                            lmm.Begin();
                        }

                        SetLayerRecursive(subCamRootObj, LayerID.LiveMV);
                        ctx.subCam = subCamComp;
                        ctx.subCamAdjustment = subCamRootObj.GetComponent<CameraAdjustment>();
                        ctx.bindings["SubCamera"] = subCamRootObj;
                        subCamModel = new MusicVideoCameraModel.MusicVideoSubCameraModel(subCamComp, ctx.subCamAdjustment);
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[MvViewer] SubCamera setup warning ({ctx.mvId}): {ex.Message}");
                }
            }
        }

        var wrappedCamModel = new MusicVideoCameraModel(mainCamModel, subCamModel);
        if (ctx.isCutIn) mvModel.RegisterCutInCameraModel(wrappedCamModel, ctx.cutInIndex);
        else mvModel.RegisterMainCameraModel(wrappedCamModel);
    }

    private MusicVideoLightModel SetupLights(MvPlayerContext ctx, Transform lightRoot, MusicVideoModel mvModel)
    {
        var mvData = ctx.mvData;
        int charCount = ctx.slots != null ? ctx.slots.Length : (mvData.CharacterInfos != null ? mvData.CharacterInfos.Length : 0);

        SekaiGlobalSettings globalSettings = null;
        try
        {
            globalSettings = GraphicsUtility.CreateGlobalSettings(lightRoot);
            if (globalSettings != null)
            {
                globalSettings.name = "SekaiGlobalSettings";
                globalSettings.Quality = SekaiGlobalSettings.GraphicsQuality.High;
                ctx.bindings["GlobalSettings"] = globalSettings.gameObject;
                ctx.bindings["SekaiGlobalSettings"] = globalSettings.gameObject;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[MvViewer] GlobalSettings warning ({ctx.mvId}): {ex.Message}"); }

        SekaiAmbientLight ambient = null;
        try
        {
            ambient = GraphicsUtility.CreateAmbientLight(lightRoot);
            if (ambient != null)
            {
                ambient.name = "AmbientLight";
                ctx.bindings["AmbientLight"] = ambient.gameObject;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[MvViewer] AmbientLight warning ({ctx.mvId}): {ex.Message}"); }

        SekaiDirectionalLight dirLight = null;
        try
        {
            dirLight = GraphicsUtility.CreateDirectionalLight(lightRoot);
            if (dirLight != null)
            {
                dirLight.name = "DirectionalLight";
                ctx.bindings["DirectionalLight"] = dirLight.gameObject;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[MvViewer] DirectionalLight warning ({ctx.mvId}): {ex.Message}"); }

        SekaiGlobalSpotLight spotLight = null;
        try
        {
            spotLight = GraphicsUtility.CreateGlobalSpotLight(lightRoot);
            if (spotLight != null)
            {
                spotLight.name = "GlobalSpotLight";
                ctx.bindings["GlobalSpotLight"] = spotLight;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[MvViewer] GlobalSpotLight warning ({ctx.mvId}): {ex.Message}"); }

        SekaiGlobalCharacterShadowLight shadowLight = null;
        try
        {
            shadowLight = GraphicsUtility.CreateGlobalCharacterShadowLight(lightRoot);
            if (shadowLight != null)
            {
                shadowLight.name = "SekaiGlobalCharacterShadowLight";
                ctx.bindings[shadowLight.name] = shadowLight.gameObject;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[MvViewer] ShadowLight warning ({ctx.mvId}): {ex.Message}"); }

        int lightSlots = Math.Min(charCount, 12);
        var ambArray = new SekaiCharacterAmbientLight[lightSlots];
        var rimArray = new SekaiCharacterRimLight[lightSlots];
        int mainIdx = 0;
        int insertIdx = 0;
        for (int i = 0; i < lightSlots; i++)
        {
            bool isInsert = (ctx.slots != null && i < ctx.slots.Length)
                ? ctx.slots[i].isInsertCharacter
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
                    ctx.bindings[cal.name] = cal.gameObject;
                }
            }
            catch (Exception ex) { Debug.LogWarning($"[MvViewer] CharAmbient[{i}] warning ({ctx.mvId}): {ex.Message}"); }

            try
            {
                var crl = GraphicsUtility.CreateCharacterRimLight(lightRoot);
                if (crl != null)
                {
                    crl.name = TimelineTrackNames.GetCharacterRimLightName(trackNum, isInsert);
                    crl.Setup(i, ctx.cam);
                    rimArray[i] = crl;
                    ctx.bindings[crl.name] = crl.gameObject;
                }
            }
            catch (Exception ex) { Debug.LogWarning($"[MvViewer] CharRim[{i}] warning ({ctx.mvId}): {ex.Message}"); }
        }

        var lightModel = new MusicVideoLightModel(globalSettings, ambient, dirLight, spotLight, rimArray, ambArray, shadowLight, null, null);
        if (ctx.isCutIn) mvModel.RegisterCutInLightModel(lightModel, ctx.cutInIndex);
        else mvModel.RegisterMainLightModel(lightModel);
        return lightModel;
    }

    private void SetupStage(MvPlayerContext ctx, Transform stageRoot, MusicVideoData parentMvData, MusicVideoLightModel lightModel, MusicVideoModel mvModel)
    {
        var mvData = ctx.mvData;
        var stageInfo = mvData.StageInfo;
        bool inherit = stageInfo.InheritStage && parentMvData != null;

        int stageId = inherit ? parentMvData.StageInfo.Id : stageInfo.Id;
        bool skipBaseStage = stageInfo.SkipBaseStageLoad;
        bool enableLensFlare = inherit ? (parentMvData.StageInfo.EnableLensFlare || stageInfo.EnableLensFlare) : stageInfo.EnableLensFlare;
        bool enableHeightFog = inherit ? (parentMvData.StageInfo.EnableHeightFog || stageInfo.EnableHeightFog) : stageInfo.EnableHeightFog;
        ctx.enablePlanarReflection = stageInfo.EnablePlanarReflection;
        ctx.enablePlanarReflectionSorting = stageInfo.EnablePlanarReflectionSorting;
        ctx.enableEffectDistortion = inherit ? (parentMvData.StageInfo.EnableEffectDistortion || stageInfo.EnableEffectDistortion) : stageInfo.EnableEffectDistortion;

        var slots = ctx.slots ?? Array.Empty<SlotConfig>();
        var mvInfos = mvData.CharacterInfos ?? Array.Empty<Sekai.Core.CharacterInfo>();
        int adjustCount = Math.Min(slots.Length, mvInfos.Length);
        var adjustDatas = new CharacterAdjuster.CharacterAdjustData[adjustCount];
        for (int i = 0; i < adjustCount; i++)
        {
            adjustDatas[i] = new CharacterAdjuster.CharacterAdjustData(slots[i].characterId, Math.Max(100f, slots[i].heightCm));
        }

        var overrideTexDict = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
        if (inherit && parentMvData.StageInfo.OverrideTexture)
        {
            foreach (var kv in LoadOverrideTextureDict($"{OnDemandRoot}live_pv/model/stage_override_texture/{_cfg.mvId}"))
                overrideTexDict[kv.Key] = kv.Value;
        }
        if (stageInfo.OverrideTexture)
        {
            foreach (var kv in LoadOverrideTextureDict($"{OnDemandRoot}live_pv/model/stage_override_texture/{ctx.mvId}"))
                overrideTexDict[kv.Key] = kv.Value;
        }

        GameObject stageObj = null;
        if (stageId > 0 && !skipBaseStage)
        {
            string stagePath = $"{OnDemandRoot}live_pv/model/stage/{stageId:D4}/stage.prefab";
            var prefab = LoadAsset<GameObject>(stagePath);
            if (prefab != null)
            {
                stageObj = Instantiate(prefab, stageRoot, false);
                stageObj.name = "Stage";
                if (overrideTexDict.Count > 0)
                    ApplyStageOverrideTextures(stageObj, overrideTexDict);
                try { CharacterAdjuster.AdjustGameObjects(stageObj, adjustDatas, true); } catch { }
                SetLayerRecursive(stageObj, LayerID.LiveMV);
                ctx.bindings[stageObj.name] = stageObj;
                ctx.bindings["stage"] = stageObj;
                BindStageControlGroups(ctx, stageObj);
            }
            else
            {
                Debug.LogWarning($"[MvViewer] Stage prefab missing ({ctx.mvId}): {stagePath}");
            }
        }

        if (enableLensFlare)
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
                }
            }
            catch (Exception ex) { Debug.LogWarning($"[MvViewer] LensFlareManager warning ({ctx.mvId}): {ex.Message}"); }
        }

        if (enableHeightFog)
        {
            try
            {
                var fogPrefab = LoadAsset<GameObject>($"{OnDemandRoot}live_pv/model/height_fog/{ctx.mvId}/heightfog.prefab")
                             ?? FindFirstAssetInFolder<GameObject>($"{OnDemandRoot}live_pv/model/height_fog/{ctx.mvId}");
                if (fogPrefab == null && inherit)
                {
                    fogPrefab = LoadAsset<GameObject>($"{OnDemandRoot}live_pv/model/height_fog/{_cfg.mvId}/heightfog.prefab")
                             ?? FindFirstAssetInFolder<GameObject>($"{OnDemandRoot}live_pv/model/height_fog/{_cfg.mvId}");
                }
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
                        fogCtrl.Setup(ctx.cam, dirLightTf);
                        ctx.bindings["HeightFog"] = fogCtrl;
                        ctx.bindings[fogObj.name] = fogCtrl;
                    }
                    fogObj.layer = LayerID.MainCamera;
                }
            }
            catch (Exception ex) { Debug.LogWarning($"[MvViewer] HeightFog warning ({ctx.mvId}): {ex.Message}"); }
        }

        var decoList = new List<GameObject>();
        var decos = stageInfo.StageDecorationInfos;
        if (decos != null)
        {
            InstantiateStageDecorations(ctx, stageRoot, decos, 0, overrideTexDict, adjustDatas, decoList);
        }
        if (inherit && parentMvData.StageInfo.StageDecorationInfos != null)
        {
            InstantiateStageDecorations(ctx, stageRoot, parentMvData.StageInfo.StageDecorationInfos, decoList.Count, overrideTexDict, adjustDatas, decoList);
        }

        if (ctx.enablePlanarReflection)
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
                ctx.bindings["WaterSurface"] = waterCtrl;
        }

        RegisterCopyTransforms(ctx, stageRoot);

        var stageModel = new MusicVideoStageModel(stageObj, decoList.ToArray(), null);
        if (ctx.isCutIn) mvModel.RegisterCutInStageModel(stageModel, ctx.cutInIndex);
        else mvModel.RegisterMainStageModel(stageModel);
    }

    private void InstantiateStageDecorations(
        MvPlayerContext ctx,
        Transform stageRoot,
        StageDecorationInfo[] decos,
        int baseIndex,
        Dictionary<string, Texture2D> overrideTexDict,
        CharacterAdjuster.CharacterAdjustData[] adjustDatas,
        List<GameObject> decoList)
    {
        for (int i = 0; i < decos.Length; i++)
        {
            int did = decos[i].Id;
            if (did <= 0) continue;
            string decoPath = $"{OnDemandRoot}live_pv/model/stage_decoration/{did:D4}/decoration.prefab";
            var prefab = LoadAsset<GameObject>(decoPath);
            if (prefab != null)
            {
                int slotIdx = baseIndex + i;
                var go = Instantiate(prefab, stageRoot, false);
                go.name = $"StageDecoration{slotIdx}";
                if (overrideTexDict != null && overrideTexDict.Count > 0)
                    ApplyStageOverrideTextures(go, overrideTexDict);
                try { CharacterAdjuster.AdjustGameObjects(go, adjustDatas, true); } catch { }
                SetLayerRecursive(go, LayerID.LiveMV);
                ctx.bindings[go.name] = go;
                if (slotIdx == 0) ctx.bindings["StageDecoration"] = go;
                BindStageControlGroups(ctx, go);
                decoList.Add(go);
            }
            else
            {
                Debug.LogWarning($"[MvViewer] StageDecoration prefab missing ({ctx.mvId}): {decoPath}");
            }
        }
    }

    private static void BindStageControlGroups(MvPlayerContext ctx, GameObject rootObj)
    {
        foreach (var tmp in rootObj.GetComponentsInChildren<TextMeshPro>(true))
        {
            if (tmp.name.StartsWith("TypeWriter", StringComparison.Ordinal) || tmp.name.StartsWith("TextOverwrite", StringComparison.Ordinal))
                ctx.bindings[tmp.gameObject.name] = tmp;
        }
        var selectCtrls = rootObj.GetComponentsInChildren<StageObjDrawCameraSelectController>(true);
        for (int i = 0; i < selectCtrls.Length; i++)
            ctx.bindings["StageObjDrawCameraSelectTrack" + i] = selectCtrls[i];
        foreach (var cg in rootObj.GetComponentsInChildren<ControlGroupBase>(true))
            ctx.bindings[cg.name] = cg;
    }

    private static Dictionary<string, Texture2D> LoadOverrideTextureDict(string folderPath)
    {
        var dict = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
        if (_useRuntimeBundles)
        {
            string prefix = NormalizeBundleFolderPrefix(folderPath);
            foreach (var kv in _bundleAssetIndex)
            {
                if (!kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var tex = kv.Value.bundle.LoadAsset<Texture2D>(kv.Value.exactName);
                if (tex != null && !dict.ContainsKey(tex.name))
                    dict[tex.name] = tex;
            }
            return dict;
        }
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
                        matInst.SetTexture(propNames[p], repl);
                }
                cloned[m] = matInst;
                changed = true;
            }
            if (changed && cloned != null)
                r.sharedMaterials = cloned;
        }
    }

    private void SetupCharacters(MvPlayerContext ctx, Transform charaRoot, MusicVideoLightModel lightModel, MusicVideoModel mvModel)
    {
        var mvData = ctx.mvData;
        var slots = ctx.slots ?? Array.Empty<SlotConfig>();
        var mvInfos = mvData.CharacterInfos ?? Array.Empty<Sekai.Core.CharacterInfo>();
        var charLightData = lightModel != null && lightModel.DirectionalLight != null
            ? new CharacterLightData(lightModel.DirectionalLight)
            : null;

        if (ctx.bindings.ContainsKey("ReflectionColorBlend"))
            ctx.bindings["ReflectionColorBlend"] = charaRoot.gameObject;

        var modelArray = new CharacterModel[slots.Length];
        var heights = new float[slots.Length];
        var heelOffsets = new float[slots.Length];
        var defaultHeelOffsets = new float[slots.Length];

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
                Debug.LogError($"[MvViewer] Failed to assemble character ({ctx.mvId}) slot {i} (char={s.characterId}, body={s.bodyName}, face={s.faceName})");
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
            ctx.characters.Add(cm);

            heights[i] = cm.Height > 0.1f ? cm.Height : heightMeters;
            heelOffsets[i] = cm.HeelOffset;
            defaultHeelOffsets[i] = s.defaultHeelOffset;

            var hair = cm.GetComponentInChildren<SekaiCharacterHair>(true);
            if (hair != null) ctx.hairs.Add(hair);

            foreach (var sm in cm.GetComponentsInChildren<SpringManager>(true))
            {
                if (sm != null)
                {
                    sm.enabled = false;
                    ctx.springManagers.Add(sm);
                }
            }

            string charKey = TimelineTrackNames.GetCharacterTrackName(trackCharIdx, s.isInsertCharacter);
            if (i < mvInfos.Length && mvInfos[i].MotionInfo.MotionType == MotionType.Gender)
            {
                string genderKey = $"Character{i}_{(s.isMale ? "Male" : "Female")}";
                if (ctx.bindings.ContainsKey(genderKey) || ctx.bindings.ContainsKey(genderKey + "_MV"))
                    charKey = genderKey;
            }

            bool isLoadInActive = i < mvInfos.Length && mvInfos[i].IsLoadInActive;

            ctx.bindings[charKey] = cm.gameObject;
            ctx.bindings[charKey + "_MV"] = cm.gameObject;
            ctx.bindings[$"Character{i}_{(s.isMale ? "Male" : "Female")}"] = cm.gameObject;
            ctx.bindings[$"Character{i}_{(s.isMale ? "Male" : "Female")}_MV"] = cm.gameObject;

            ctx.bindings[TimelineTrackNames.GetMeshOffTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            if (cm.ShadowController != null)
                ctx.bindings[cm.ShadowController.name] = cm.ShadowController;
            ctx.bindings[TimelineTrackNames.GetReflectionOffTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            ctx.bindings["ReflectionOff_All"] = cm;
            ctx.bindings[TimelineTrackNames.GetHeelOffsetOffTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            ctx.bindings[TimelineTrackNames.GetHeightOverrideTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            ctx.bindings[TimelineTrackNames.GetWaterEyeTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            ctx.bindings[TimelineTrackNames.GetEyeFlipbookTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            ctx.bindings[TimelineTrackNames.GetDrawCameraSelectTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            ctx.bindings[TimelineTrackNames.GetSpringBoneSlowTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            ctx.bindings[TimelineTrackNames.GetSpringBoneControlTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            ctx.bindings[TimelineTrackNames.GetCharacterWindVolumeTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            ctx.bindings[TimelineTrackNames.GetCharacterPartsAmbientLight(trackCharIdx, s.isInsertCharacter)] = cm;

            bool isSoloVlHiddenInsert = ctx.mvId != null && ctx.mvId.Length == 6
                && ctx.mvId.StartsWith("3", StringComparison.Ordinal) && s.isInsertCharacter;
            try { cm.UpdateMeshView(!isLoadInActive && !isSoloVlHiddenInsert); } catch { }
            if (isSoloVlHiddenInsert)
                cm.gameObject.SetActive(false);
        }

        SetupMusicItems(ctx, charaRoot, slots, mvInfos, heights, heelOffsets);

        var mvCharModel = new MusicVideoCharacterModel(modelArray, mvInfos);
        if (ctx.isCutIn) mvModel.RegisterCutInCharacterModel(mvCharModel, ctx.cutInIndex);
        else mvModel.RegisterMainCharacterModel(mvCharModel);

        if (ctx.camAdjustment != null && slots.Length > 0)
        {
            try { ctx.camAdjustment.SetCharacterHeight(heights, heelOffsets, defaultHeelOffsets); }
            catch (Exception ex) { Debug.LogWarning($"[MvViewer] CameraAdjustment.SetCharacterHeight warning ({ctx.mvId}): {ex.Message}"); }
        }
        if (ctx.subCamAdjustment != null && slots.Length > 0)
        {
            try { ctx.subCamAdjustment.SetCharacterHeight(heights, heelOffsets, defaultHeelOffsets); }
            catch (Exception ex) { Debug.LogWarning($"[MvViewer] SubCameraAdjustment.SetCharacterHeight warning ({ctx.mvId}): {ex.Message}"); }
        }
    }

    private void RegisterCopyTransforms(MvPlayerContext ctx, Transform searchRoot)
    {
        if (ctx == null || searchRoot == null) return;
        foreach (var ct in searchRoot.GetComponentsInChildren<CopyTransform>(true))
        {
            if (ct == null) continue;
            try
            {
                Transform existingTarget = _copyTransformTargetField != null ? _copyTransformTargetField.GetValue(ct) as Transform : null;
                if (existingTarget == null && _copyTransformParentNameField != null)
                {
                    string nodeName = _copyTransformParentNameField.GetValue(ct) as string;
                    if (!string.IsNullOrEmpty(nodeName))
                    {
                        Transform found = FindTransformByName(ctx.contentRoot != null ? ctx.contentRoot.transform : ctx.root.transform, nodeName);
                        if (found != null)
                        {
                            _copyTransformTargetField?.SetValue(ct, found);
                            _copyTransformInitField?.SetValue(ct, true);
                        }
                    }
                }
                ct.Setup();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MvViewer] CopyTransform setup warning ({ctx.mvId}/{ct.name}): {ex.Message}");
            }
            ctx.copyTransforms.Add(ct);
        }
        if (ctx.copyTransforms.Count > 0)
            Debug.Log($"[MvViewer] Registered {ctx.copyTransforms.Count} CopyTransform(s) for {ctx.mvId}");
    }

    private static Transform FindTransformByName(Transform root, string targetName)
    {
        if (root == null || string.IsNullOrEmpty(targetName)) return null;
        foreach (var tf in root.GetComponentsInChildren<Transform>(true))
        {
            if (tf != null && string.Equals(tf.name, targetName, StringComparison.Ordinal))
                return tf;
        }
        return null;
    }

    private void SetupMusicItems(
        MvPlayerContext ctx,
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

                if (!ctx.bindings.ContainsKey(baseKey) && !ctx.bindings.ContainsKey(mvKey) && !ctx.bindings.ContainsKey(opKey) && !ctx.bindings.ContainsKey(opKeyStd))
                    continue;

                string itemDir = $"{OnDemandRoot}live_pv/model/music_item/{info.Id:D4}";
                var prefab = LoadAsset<GameObject>(itemDir + "/item.prefab") ?? FindFirstAssetInFolder<GameObject>(itemDir);
                if (prefab == null)
                {
                    Debug.LogWarning($"[MvViewer] Missing MusicItem prefab ({ctx.mvId}) id={info.Id:D4} at {itemDir}");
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
                    Debug.LogWarning($"[MvViewer] MusicItemModel.Setup warning ({ctx.mvId}/{baseKey}): {ex.Message}");
                }
                try { mim.SetUseNonDefaultShader(info.UseNonDefaultShader); } catch { }
                try { mim.FormationId = i; } catch { }
                SetLayerRecursive(itemGo, LayerID.LiveMV);
                try { _musicItemStartMethod?.Invoke(mim, null); } catch { }

                ctx.musicItems.Add(mim);
                ctx.bindings[baseKey] = itemGo;
                ctx.bindings[mvKey] = itemGo;
                ctx.bindings[opKey] = mim;
                ctx.bindings[opKeyStd] = mim;
                ctx.bindings[uvKey] = mim;
                ctx.bindings[uvKeyStd] = mim;
                ctx.bindings[scaleKey] = mim;
            }
        }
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

        var faceGo = Instantiate(facePrefab, parent);
        var bodyGo = Instantiate(bodyPrefab, parent);

        if (partsGroup.Body.HasColorTexture)
        {
            var bodySmr = bodyGo.GetComponentInChildren<SkinnedMeshRenderer>(true);
            if (bodySmr != null && bodySmr.sharedMaterial != null)
                bodySmr.sharedMaterial = Instantiate(bodySmr.sharedMaterial);
        }

        var cm = bodyGo.AddComponent<CharacterModel>();
        ModelUtility.CreateCharacterGameObject(cm, bodyGo, faceGo, partsGroup, accessoryPart, heightMeters, combineMesh: false);

        var anim = bodyGo.GetComponent<Animator>();
        if (anim != null)
        {
            anim.Rebind();
            anim.Update(0f);
        }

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

    private void SetupPenlight(MvPlayerContext ctx, Transform penRoot, MusicVideoModel mvModel)
    {
        int pid = ctx.mvData.StageInfo.PenlightInfo.Id;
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
            ctx.bindings[t.name] = t.gameObject;
        ctx.bindings["penlight"] = go;
        SetLayerRecursive(go, LayerID.LiveMV);
        var penModel = new MusicVideoPenlightModel(go);
        if (ctx.isCutIn) mvModel.RegisterCutInPenlightModel(penModel, ctx.cutInIndex);
        else mvModel.RegisterMainPenlightModel(penModel);
    }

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

        _audioClip = LoadWavClip(_cfg.audioWavPath);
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

    private double DetectAutoIntroStartSec()
    {
        if (_audioOffsetSec >= 0.1 || _cfg.fillerSec <= 1.5f || _timelineDuration <= _cfg.fillerSec + 10.0)
        {
            _autoStartReason = "no_preroll";
            return 0.0;
        }

        double maxProbe = Math.Min(_cfg.fillerSec, _timelineDuration - 5.0);

        // Signal 1: Probe CameraTimeline PostEffectV2 fade-out curve across 0..fillerSec.
        // Songs that hold solid black/white during countdown (e.g. Emerald 0..2s, Teo, the WALL)
        // start automatically right as the fade begins to lift.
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
                double detected = -1.0;
                if (startsOpaque)
                {
                    for (double probe = 0.25; probe <= maxProbe + 0.01; probe += 0.25)
                    {
                        camDir.time = probe;
                        camDir.Evaluate();
                        if (!IsPostEffectOpaqueFade(_mainPlayer.postEffect))
                        {
                            detected = Math.Max(0.0, probe - 0.25);
                            break;
                        }
                    }
                }
                _mainPlayer.postEffect.Reset();
                camDir.time = 0.0;
                camDir.Evaluate();

                if (detected >= 0.5)
                {
                    _autoStartReason = "auto_fade";
                    return detected;
                }
            }
        }

        // Signal 2: If LightTimeline clips all start after 1.0s (e.g. Tell Your World at 6.0s, MainCamera at 5.73s),
        // start at the earliest MainCamera/Light clip start.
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
            if (minLight < double.MaxValue && minLight >= 1.0 && minLight < maxProbe)
            {
                double startPick = (minMainCam < minLight && minMainCam >= 1.0) ? minMainCam : minLight;
                _autoStartReason = "auto_clips";
                return startPick;
            }
        }

        _autoStartReason = "filler-3.5s";
        return Math.Max(0.0, _cfg.fillerSec - 3.5);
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
            if (_renderMode && _recordRT != null && next.cam != null)
                next.cam.targetTexture = _recordRT;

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
        if (_renderMode && _recordRT != null && p.cam != null && p.cam.targetTexture != _recordRT)
            p.cam.targetTexture = _recordRT;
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

    // =========================================================================
    // Deterministic MP4 Export (FFmpeg rawvideo + optional AAC song audio mux)
    // =========================================================================
    private void BeginRender()
    {
        int w = Mathf.Clamp(_cfg.width, 320, 3840);
        int h = Mathf.Clamp(_cfg.height, 180, 2160);
        int fps = Mathf.Clamp(_cfg.fps, 15, 60);
        int crf = Mathf.Clamp(_cfg.crf, 12, 35);

        _renderStartSec = DefaultStartSec();
        double maxDur = _cfg.maxDurationSec > 0.1f ? _cfg.maxDurationSec : (_timelineDuration - _renderStartSec);
        _renderEndSec = Math.Min(_timelineDuration, _renderStartSec + maxDur);
        if (_renderEndSec <= _renderStartSec + 0.05)
            _renderEndSec = _renderStartSec + Math.Max(1.0, _timelineDuration);

        _totalRenderFrames = Math.Max(1, (int)Math.Ceiling((_renderEndSec - _renderStartSec) * fps));
        _renderedFrames = 0;
        _renderFinished = false;

        Time.captureFramerate = fps;
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = -1;
        Application.runInBackground = true;

        _recordRT = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
        _recordRT.Create();
        _readTex = new Texture2D(w, h, TextureFormat.RGB24, false);
        if (_activePlayer != null && _activePlayer.cam != null)
            _activePlayer.cam.targetTexture = _recordRT;

        string outPath = _cfg.outputMp4Path;
        Directory.CreateDirectory(Path.GetDirectoryName(outPath));

        bool muxAudio = !_cfg.muteAudio && !string.IsNullOrEmpty(_cfg.audioWavPath) && File.Exists(_cfg.audioWavPath);
        double audioStart = Math.Max(0.0, _renderStartSec + _audioOffsetSec);

        string args;
        if (muxAudio)
        {
            args = string.Format(
                CultureInfo.InvariantCulture,
                "-y -f rawvideo -pix_fmt rgb24 -s {0}x{1} -r {2} -i - -ss {3:F3} -i \"{4}\" -vf vflip -af apad -map 0:v:0 -map 1:a:0 -c:v libx264 -preset fast -crf {5} -pix_fmt yuv420p -c:a aac -b:a 192k -movflags +faststart -shortest \"{6}\"",
                w, h, fps, audioStart, _cfg.audioWavPath, crf, outPath
            );
        }
        else
        {
            args = string.Format(
                CultureInfo.InvariantCulture,
                "-y -f rawvideo -pix_fmt rgb24 -s {0}x{1} -r {2} -i - -vf vflip -c:v libx264 -preset fast -crf {3} -pix_fmt yuv420p -movflags +faststart \"{4}\"",
                w, h, fps, crf, outPath
            );
        }

        Debug.Log($"[MvViewer] SETUP Starting FFmpeg ({w}x{h} @ {fps}fps, {_totalRenderFrames} frames, audio={muxAudio}): {outPath}");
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
            Name = "MvFfmpegWriter",
        };
        _ffmpegWriterThread.Start();

        EvaluateAll(_renderStartSec);
        SyncActiveCameraPostEffect();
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

        var hookGo = new GameObject("RenderEndHook");
        hookGo.transform.SetParent(_root.transform, false);
        hookGo.AddComponent<RenderEndHook>().Owner = this;
    }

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

    private void FfmpegWriterLoop()
    {
        try
        {
            foreach (byte[] frame in _ffmpegQueue.GetConsumingEnumerable())
            {
                if (_ffmpegIn == null) break;
                _ffmpegIn.Write(frame, 0, frame.Length);
            }
        }
        catch (Exception ex)
        {
            _ffmpegWriteError = ex;
        }
    }

    private bool CaptureCurrentRenderFrame(double t)
    {
        SyncActiveCameraPostEffect();
        Camera activeCam = _activePlayer != null ? _activePlayer.cam : null;
        if (activeCam == null) return false;

        var prevTarget = activeCam.targetTexture;
        var prevActive = RenderTexture.active;
        activeCam.targetTexture = _recordRT;
        activeCam.Render();
        if (_cutInTransAlpha > 0.001f)
            DrawTransitionOverlayToRT(_recordRT, _cutInTransColor, _cutInTransAlpha);
        RenderTexture.active = _recordRT;
        _readTex.ReadPixels(new Rect(0, 0, _recordRT.width, _recordRT.height), 0, 0, false);
        RenderTexture.active = prevActive;
        activeCam.targetTexture = prevTarget;

        byte[] raw = _readTex.GetRawTextureData();
        if (_ffmpegWriteError != null) return false;
        if (_ffmpegQueue != null)
            _ffmpegQueue.Add(raw);
        else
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
        return true;
    }

    private void StepRenderCapture()
    {
        if (_renderFinished || _renderedFrames >= _totalRenderFrames) return;

        CaptureCurrentRenderFrame(_pendingRenderTime);

        if (_renderedFrames >= _totalRenderFrames || _ffmpegWriteError != null)
        {
            FinishRender();
        }
    }

    private void DrawTransitionOverlayToRT(RenderTexture rt, Color col, float alpha)
    {
        if (alpha <= 0.001f) return;
        if (_transitionMat == null)
        {
            var shader = Shader.Find("Hidden/Internal-Colored");
            if (shader == null) return;
            _transitionMat = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            _transitionMat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            _transitionMat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            _transitionMat.SetInt("_Cull", (int)CullMode.Off);
            _transitionMat.SetInt("_ZWrite", 0);
            _transitionMat.SetInt("_ZTest", (int)CompareFunction.Always);
        }
        Color drawCol = new Color(col.r, col.g, col.b, Mathf.Clamp01(alpha));
        _transitionMat.SetColor("_Color", drawCol);
        RenderTexture.active = rt;
        GL.PushMatrix();
        GL.LoadOrtho();
        _transitionMat.SetPass(0);
        GL.Begin(GL.QUADS);
        GL.Color(Color.white);
        GL.Vertex3(0f, 0f, 0f);
        GL.Vertex3(0f, 1f, 0f);
        GL.Vertex3(1f, 1f, 0f);
        GL.Vertex3(1f, 0f, 0f);
        GL.End();
        GL.PopMatrix();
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
        if (_ffmpegQueue != null)
        {
            try { _ffmpegQueue.CompleteAdding(); } catch { }
        }
        if (_ffmpegWriterThread != null)
        {
            try { _ffmpegWriterThread.Join(30000); } catch { }
            _ffmpegWriterThread = null;
        }
        if (_ffmpegQueue != null)
        {
            try { _ffmpegQueue.Dispose(); } catch { }
            _ffmpegQueue = null;
        }
        if (_ffmpegWriteError != null)
        {
            Debug.LogError("[MvViewer] FFmpeg pipe write failed: " + _ffmpegWriteError.Message);
            code = 1;
        }
        try { _ffmpegIn?.Flush(); _ffmpegIn?.Close(); } catch { }
        _ffmpegIn = null;
        if (_ffmpeg != null)
        {
            try
            {
                if (!_ffmpeg.WaitForExit(60000)) _ffmpeg.Kill();
                if (_ffmpeg.ExitCode != 0) code = _ffmpeg.ExitCode;
            }
            catch { code = 1; }
            _ffmpeg.Dispose();
            _ffmpeg = null;
        }
        if (_recordRT != null)
        {
            for (int i = 0; i < _players.Count; i++)
            {
                var cam = _players[i]?.cam;
                if (cam != null && cam.targetTexture == _recordRT) cam.targetTexture = null;
            }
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
    // Interactive On-Screen HUD & Cut-In Flash (Live Mode)
    // =========================================================================
    private void OnGUI()
    {
        if (!_ready || _renderMode) return;

        if (_cutInTransAlpha > 0.001f)
        {
            GUI.color = new Color(_cutInTransColor.r, _cutInTransColor.g, _cutInTransColor.b, Mathf.Clamp01(_cutInTransAlpha));
            GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), Texture2D.whiteTexture);
            GUI.color = Color.white;
        }

        if (!_showHud) return;

        float barH = 66f;
        float margin = 16f;
        float barW = Screen.width - margin * 2f;
        float barY = Screen.height - barH - margin;

        GUI.color = new Color(0.05f, 0.07f, 0.11f, 0.84f);
        GUI.DrawTexture(new Rect(margin, barY, barW, barH), Texture2D.whiteTexture);
        GUI.color = Color.white;

        float x = margin + 12f;
        float y = barY + 8f;

        string cutTag = (_activePlayer != null && _activePlayer.isCutIn) ? $" [CUT-IN {_activePlayer.mvId}]" : "";
        string timeStr = $"{FormatTime(_currentTime)} / {FormatTime(_timelineDuration)}";
        GUI.Label(new Rect(x, y, 480f, 22f), $"<b>{_cfg.mvId} — {_cfg.title}{cutTag}</b>   |   {timeStr}   |   {_fpsSmooth:F0} fps");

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
    // Runtime AssetBundle Loader & Desktop Shader Rebinding
    // =========================================================================
    private void InitRuntimeBundles()
    {
        CleanupRuntimeBundles();
        if (_cfg.bundleFiles == null || _cfg.bundleFiles.Length == 0)
        {
            _useRuntimeBundles = false;
            return;
        }

        _useRuntimeBundles = true;
        LoadDesktopShaders();

        // Pass 1: shader/* bundles first so material PPtr<Shader> references resolve their real names
        var shaderFiles = new List<string>();
        var otherFiles = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _cfg.bundleFiles.Length; i++)
        {
            string p = _cfg.bundleFiles[i];
            if (string.IsNullOrEmpty(p) || !File.Exists(p)) continue;
            string full = Path.GetFullPath(p);
            if (!seenPaths.Add(full)) continue;
            string norm = full.Replace('\\', '/').ToLowerInvariant();
            if (norm.Contains("/shader/")) shaderFiles.Add(full);
            else otherFiles.Add(full);
        }

        var nonShaderBundles = new List<AssetBundle>();
        foreach (string f in shaderFiles)
        {
            var ab = AssetBundle.LoadFromFile(f);
            if (ab != null)
            {
                _loadedBundles.Add(ab);
                IndexBundleAssets(ab);
            }
            else
            {
                Debug.LogWarning($"[MvViewer] Failed to load shader bundle: {f}");
            }
        }
        foreach (string f in otherFiles)
        {
            var ab = AssetBundle.LoadFromFile(f);
            if (ab != null)
            {
                _loadedBundles.Add(ab);
                nonShaderBundles.Add(ab);
                IndexBundleAssets(ab);
            }
            else
            {
                Debug.LogWarning($"[MvViewer] Failed to load bundle: {f}");
            }
        }

        int rebound = 0;
        int unmatched = 0;
        var unmatchedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ab in nonShaderBundles)
        {
            try
            {
                var mats = ab.LoadAllAssets<Material>();
                for (int i = 0; i < mats.Length; i++)
                {
                    if (RebindMaterialShader(mats[i], unmatchedNames)) rebound++;
                    else if (mats[i] != null && mats[i].shader != null && !mats[i].shader.isSupported) unmatched++;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MvViewer] Material rebind warning: {ex.Message}");
            }
        }

        var dofSh = Shader.Find("Hidden/Sekai/V2/SekaiDepthOfField");
        Debug.Log($"[MvViewer] BUNDLES loaded={_loadedBundles.Count}, indexedAssets={_bundleAssetIndex.Count}, desktopShaders={_desktopShaders.Count}, matsRebound={rebound}, matsUnmatched={unmatched}, dofShaderSupported={(dofSh != null && dofSh.isSupported)}, enableDof={_cfg.enableDof}");
        if (unmatchedNames.Count > 0)
            Debug.LogWarning("[MvViewer] Unmatched shaders: " + string.Join(", ", unmatchedNames));
    }

    private static void LoadDesktopShaders()
    {
        _desktopShaders.Clear();
        var reg = Resources.Load<SekaiShaderRegistry>("SekaiShaderRegistry");
        if (reg != null && reg.shaders != null)
        {
            for (int i = 0; i < reg.shaders.Length; i++)
            {
                var s = reg.shaders[i];
                if (s != null && !string.IsNullOrEmpty(s.name) && !_desktopShaders.ContainsKey(s.name))
                    _desktopShaders[s.name] = s;
            }
        }
        if (_desktopShaders.Count == 0)
        {
            foreach (string sub in new[] { "tutorial/shader", "ondemand/shader", "shaders", "shader" })
            {
                var arr = Resources.LoadAll<Shader>(sub);
                for (int i = 0; i < arr.Length; i++)
                {
                    var s = arr[i];
                    if (s != null && !string.IsNullOrEmpty(s.name) && !_desktopShaders.ContainsKey(s.name))
                        _desktopShaders[s.name] = s;
                }
            }
        }
    }

    private static void IndexBundleAssets(AssetBundle ab)
    {
        string[] names = ab.GetAllAssetNames();
        for (int i = 0; i < names.Length; i++)
        {
            string exact = names[i];
            string key = exact.Replace('\\', '/').ToLowerInvariant();
            if (!_bundleAssetIndex.ContainsKey(key))
                _bundleAssetIndex[key] = new BundleAssetEntry { bundle = ab, exactName = exact };
        }
    }

    private static bool RebindMaterialShader(Material mat, HashSet<string> unmatchedNames = null)
    {
        if (mat == null || mat.shader == null) return false;
        string sn = mat.shader.name;
        if (string.IsNullOrEmpty(sn) || sn == "Hidden/InternalErrorShader")
        {
            unmatchedNames?.Add(sn ?? "NULL");
            return false;
        }
        Shader target = null;
        if (!_desktopShaders.TryGetValue(sn, out target) || target == null)
        {
            target = Shader.Find(sn);
            if (target != null && target.isSupported)
                _desktopShaders[sn] = target;
        }
        if (target != null && target != mat.shader)
        {
            int prevShaderQueue = mat.shader != null ? mat.shader.renderQueue : -1;
            int prevMatQueue = mat.renderQueue;
            bool hasCustomQueue = prevShaderQueue >= 0 && prevMatQueue != prevShaderQueue;
            string[] kws = mat.shaderKeywords;
            mat.shader = target;
            mat.renderQueue = hasCustomQueue ? prevMatQueue : -1;
            if (kws != null && kws.Length > 0) mat.shaderKeywords = kws;
            return true;
        }
        if (target == null && !mat.shader.isSupported)
            unmatchedNames?.Add(sn);
        return false;
    }

    private static void RebindMaterialsInHierarchy(GameObject rootObj)
    {
        if (rootObj == null) return;
        foreach (var r in rootObj.GetComponentsInChildren<Renderer>(true))
        {
            var mats = r.sharedMaterials;
            if (mats == null) continue;
            for (int i = 0; i < mats.Length; i++)
                RebindMaterialShader(mats[i]);
        }
    }

    private static void CleanupRuntimeBundles()
    {
        _bundleAssetIndex.Clear();
        _loadedBundles.Clear();
        if (_useRuntimeBundles)
        {
            try { AssetBundle.UnloadAllAssetBundles(true); } catch { }
            _useRuntimeBundles = false;
        }
    }

    private static string NormalizeBundleKey(string path)
    {
        return (path ?? string.Empty).Replace('\\', '/').ToLowerInvariant();
    }

    private static string NormalizeBundleFolderPrefix(string folderPath)
    {
        return NormalizeBundleKey(folderPath).TrimEnd('/') + "/";
    }

    // =========================================================================
    // Asset & WAV Helpers
    // =========================================================================
    private static T LoadAsset<T>(string assetPath) where T : UnityEngine.Object
    {
        if (_useRuntimeBundles)
        {
            string key = NormalizeBundleKey(assetPath);
            if (_bundleAssetIndex.TryGetValue(key, out var entry))
            {
                var obj = entry.bundle.LoadAsset<T>(entry.exactName);
                if (obj != null) return obj;
            }
            if (key.EndsWith(".asset", StringComparison.Ordinal))
            {
                string playableKey = key.Substring(0, key.Length - 6) + ".playable";
                if (_bundleAssetIndex.TryGetValue(playableKey, out var pEntry))
                {
                    var obj = pEntry.bundle.LoadAsset<T>(pEntry.exactName);
                    if (obj != null) return obj;
                }
            }
            string dir = Path.GetDirectoryName(key)?.Replace('\\', '/').TrimEnd('/') + "/";
            string stem = Path.GetFileNameWithoutExtension(key);
            if (!string.IsNullOrEmpty(dir) && !string.IsNullOrEmpty(stem))
            {
                foreach (var kv in _bundleAssetIndex)
                {
                    if (!kv.Key.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(Path.GetFileNameWithoutExtension(kv.Key), stem, StringComparison.OrdinalIgnoreCase))
                    {
                        var obj = kv.Value.bundle.LoadAsset<T>(kv.Value.exactName);
                        if (obj != null) return obj;
                    }
                }
            }
            return null;
        }
#if UNITY_EDITOR
        return AssetDatabase.LoadAssetAtPath<T>(assetPath);
#else
        return null;
#endif
    }

    private static T FindFirstAssetInFolder<T>(string folderPath) where T : UnityEngine.Object
    {
        if (_useRuntimeBundles)
        {
            string prefix = NormalizeBundleFolderPrefix(folderPath);
            bool wantPrefab = typeof(T) == typeof(GameObject);
            foreach (var kv in _bundleAssetIndex)
            {
                if (!kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (wantPrefab && !kv.Key.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) continue;
                var obj = kv.Value.bundle.LoadAsset<T>(kv.Value.exactName);
                if (obj != null) return obj;
            }
            if (wantPrefab)
            {
                foreach (var kv in _bundleAssetIndex)
                {
                    if (!kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var obj = kv.Value.bundle.LoadAsset<T>(kv.Value.exactName);
                    if (obj != null) return obj;
                }
            }
            return null;
        }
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
        if (_useRuntimeBundles)
        {
            string prefix = NormalizeBundleFolderPrefix(folderPath);
            string stemLower = (stem ?? string.Empty).ToLowerInvariant();
            string[] bundleExts = { ".png", ".tga", ".jpg", ".psd", ".asset" };
            foreach (string ext in bundleExts)
            {
                if (_bundleAssetIndex.TryGetValue(prefix + stemLower + ext, out var entry))
                {
                    var tex = entry.bundle.LoadAsset<Texture2D>(entry.exactName);
                    if (tex != null) return tex;
                }
            }
            foreach (var kv in _bundleAssetIndex)
            {
                if (!kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(Path.GetFileNameWithoutExtension(kv.Key), stemLower, StringComparison.OrdinalIgnoreCase))
                {
                    var tex = kv.Value.bundle.LoadAsset<Texture2D>(kv.Value.exactName);
                    if (tex != null) return tex;
                }
            }
            return null;
        }
#if UNITY_EDITOR
        string[] exts = { ".png", ".tga", ".jpg", ".asset" };
        foreach (string ext in exts)
        {
            var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(folderPath + stem + ext);
            if (tex != null) return tex;
            tex = AssetDatabase.LoadAssetAtPath<Texture2D>(folderPath + stem.ToLowerInvariant() + ext);
            if (tex != null) return tex;
        }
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
