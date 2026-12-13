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
public partial class MvViewer : MonoBehaviour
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
        public float[] captureTimes;
        public string captureDir;
        public bool captureQuitAfter;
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
        public SekaiGlobalFlipBookProjector waterCaustics;
        public bool enableWaterCaustics;
        public bool enablePlanarReflection;
        public bool enablePlanarReflectionSorting;
        public bool enableEffectDistortion;
        public double timelineDuration;
        public bool isWarming;

        public void SetVisualActive(bool active, bool suppressing = false)
        {
            if (contentRoot != null && contentRoot.activeSelf != active)
                contentRoot.SetActive(active);
            if (effectRoot != null && effectRoot.activeSelf != active)
                effectRoot.SetActive(active);
            if (effectTimelineManager != null)
                effectTimelineManager.SetTimelineActive(active);
            var targetState = active
                ? CharacterModel.ModelState.Normal
                : (suppressing ? CharacterModel.ModelState.Suppressing : CharacterModel.ModelState.Disable);
            for (int i = 0; i < characters.Count; i++)
            {
                var cm = characters[i];
                if (cm != null)
                {
                    try { cm.UpdateModelState(targetState); } catch { }
                }
            }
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
    private FfmpegPipeRecorder _recorder;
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

        if (string.Equals(_cfg.appMode, "story", StringComparison.OrdinalIgnoreCase))
        {
            Debug.Log("[MvViewer] Dispatching to StoryViewer (appMode=story)");
            var storyGo = new GameObject("StoryViewer");
            storyGo.AddComponent<StoryViewer>();
            enabled = false;
            return;
        }

        if (string.Equals(_cfg.appMode, "costume", StringComparison.OrdinalIgnoreCase))
        {
            Debug.Log("[MvViewer] Dispatching to CostumeViewer (appMode=costume)");
            var costumeGo = new GameObject("CostumeViewer");
            costumeGo.AddComponent<CostumeViewer>();
            enabled = false;
            return;
        }

        if (string.Equals(_cfg.appMode, "virtuallive", StringComparison.OrdinalIgnoreCase))
        {
            Debug.Log("[MvViewer] Dispatching to VirtualLiveViewer (appMode=virtuallive)");
            var vlGo = new GameObject("VirtualLiveViewer");
            vlGo.AddComponent<VirtualLiveViewer>();
            enabled = false;
            return;
        }

        if (string.Equals(_cfg.appMode, "mysekai", StringComparison.OrdinalIgnoreCase))
        {
            Debug.Log("[MvViewer] Dispatching to MysekaiViewer (appMode=mysekai)");
            var msGo = new GameObject("MysekaiViewer");
            msGo.AddComponent<MysekaiViewer>();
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
        else if (_cfg.captureTimes != null && _cfg.captureTimes.Length > 0 && !string.IsNullOrEmpty(_cfg.captureDir))
        {
            _showHud = false;
            _paused = true;
            Application.targetFrameRate = -1;
            QualitySettings.vSyncCount = 0;
            StartCoroutine(CaptureAuditFramesCoroutine());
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

    private System.Collections.IEnumerator CaptureAuditFramesCoroutine()
    {
        Directory.CreateDirectory(_cfg.captureDir);
        double baseStart = DefaultStartSec();
        for (int i = 0; i < _cfg.captureTimes.Length; i++)
        {
            double reqT = _cfg.captureTimes[i];
            double t = reqT < 0 ? baseStart : Math.Min(Math.Max(0.0, reqT), Math.Max(0.5, _timelineDuration - 0.5));
            _currentTime = t;
            EvaluateAll(t);
            SyncActiveCameraPostEffect();
            yield return null;
            EvaluateAll(t);
            SyncActiveCameraPostEffect();
            yield return new WaitForEndOfFrame();
            try
            {
                int w = Mathf.Max(320, Screen.width);
                int h = Mathf.Max(180, Screen.height);
                var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                tex.Apply(false, false);
                string outFile = Path.Combine(_cfg.captureDir, $"f{i}_{t:F0}s.png");
                File.WriteAllBytes(outFile, tex.EncodeToPNG());
                Destroy(tex);
                Debug.Log($"[MvViewer] CAPTURE {i} t={t:F2}s -> {outFile}");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MvViewer] CAPTURE {i} failed: {ex.Message}");
            }
        }
        Debug.Log("[MvViewer] CAPTURE_DONE");
        if (_cfg.captureQuitAfter)
        {
#if UNITY_EDITOR
            EditorApplication.isPlaying = false;
#else
            Application.Quit(0);
#endif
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
}
