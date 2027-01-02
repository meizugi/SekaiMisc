using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.Timeline;

/// <summary>
/// Interactive MySEKAI Chibi & Interactive Furniture Studio Viewport.
/// Runs inside SekaiMvPlayer.exe (appMode = "mysekai"), controlled via loopback HTTP IPC.
/// Loads MySEKAI SD chibi models (mdl_sd_*), plays signature Idle/Walk/Run + Solo/Emote clips
/// with real NPCAvatar eye/mouth UV presets & auto-blinking, and dynamically spawns/despawns
/// interactive furniture synced via official TimelineAssets.
/// </summary>
public partial class MysekaiViewer : MonoBehaviour
{
    [Serializable]
    public class MysekaiConfig
    {
        public string appMode = "mysekai";
        public int ipcPort;
        public string ipcToken;
        public int unitId = 1;
        public int characterId = 1;
        public bool isMale;
        public string name = "Hoshino Ichika";
        public string modelBundle;
        public string[] depBundles;
        public string motionBundle;
        public string settingsBundle;
        public string idleMotion = "mov_cw_normal_idle001";
        public string backdrop = "light";
        public string grassTexPath;
        public string roomTexPath;
        public string cameraPreset = "front";
        public bool autoRotate;
        // Optional automated verification capture fields
        public string capturePath;
        public float captureAtSec;
        public string captureFixtureBundle;
        public string captureTimelineBundle;
        public string captureTimelineName;
        public bool captureQuitAfter;
    }

    [Serializable]
    public class MotionCommand
    {
        public string clipBase;
        public string eyePreset = "normal";
        public string mouthPreset = "normal01";
        public bool loop = true;
    }

    [Serializable]
    public class CompanionSpec
    {
        public int unitId;
        public int characterId;
        public bool isMale;
        public string name;
        public string modelBundle;
    }

    [Serializable]
    public class EmoticonBundleEntry
    {
        public string name;
        public string path;
    }

    [Serializable]
    public class SeAudioEntry
    {
        public string key;
        public string path;
    }

    [Serializable]
    public class FixtureCommand
    {
        public string fixtureName;
        public string fixtureBundle;
        public string timelineBundle;
        public string timelineName;
        public string[] depBundles;
        public EmoticonBundleEntry[] emoticonBundles;
        public SeAudioEntry[] seAudioMap;
        public CompanionSpec[] companions;
        public int desiredSlots = 1;
        public string surface; // "ground" (default), "low" (0.22m), "table" (0.35m)
        public bool loop;
    }

    [Serializable]
    public class CameraCommand
    {
        public string preset;
        public int autoRotate = -1;
    }

    [Serializable]
    public class BackdropCommand
    {
        public string backdrop;
        public string texturePath;
    }

    [Serializable]
    public class SnapshotCommand
    {
        public string outputPath;
        public int width = 1280;
        public int height = 720;
        public bool transparent;
    }

    private struct EyePreset
    {
        public int openIdx;
        public int closeIdx;
        public bool blinkEnabled;
    }

    private struct MouthPreset
    {
        public int closeIdx;
        public int middleIdx;
        public int openIdx;
    }

    private struct TimeWindow
    {
        public double start;
        public double end;
    }

    private struct EmoticonCue
    {
        public double start;
        public double end;
        public string emoticonName;
        public GameObject instance;
    }

    private struct SeCue
    {
        public double start;
        public double end;
        public string cueName;
        public bool stopOnExit;
        public bool triggered;
        public bool stopped;
    }

    private struct IntTextureCue
    {
        public double time;
        public int texIndex;
    }

    private struct EyeCue
    {
        public double time;
        public EyePreset preset;
    }

    private struct MouthCue
    {
        public double time;
        public MouthPreset preset;
    }

    private MysekaiConfig _cfg;
    private readonly ConcurrentQueue<Action> _mainQueue = new ConcurrentQueue<Action>();
    private HttpListener _http;
    private Thread _httpThread;
    private volatile bool _httpRunning;
    private string _ipcToken = "";

    // Shared AssetBundles (kept alive across character & fixture swaps)
    private readonly Dictionary<string, AssetBundle> _loadedBundles = new Dictionary<string, AssetBundle>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AnimationClip> _motionClips = new Dictionary<string, AnimationClip>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, EyePreset> _eyePresets = new Dictionary<string, EyePreset>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MouthPreset> _mouthPresets = new Dictionary<string, MouthPreset>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, (string eye, string mouth)> _defaultFacialByUnit = new Dictionary<int, (string, string)>();
    private readonly Dictionary<string, Shader> _desktopShaders = new Dictionary<string, Shader>(StringComparer.Ordinal);

    // Scene & camera state
    private Transform _stageRoot;
    private Transform _lightRoot;
    private Camera _cam;
    private AudioSource _seAudioSource;
    private GameObject _floorDisc;
    private Material _floorMat;
    private GameObject _roomFloor;
    private Material _roomFloorMat;
    private Texture2D _loadedRoomTex;
    private string _loadedRoomTexPath;
    private GameObject _grassFloor;
    private Material _grassFloorMat;
    private Texture2D _loadedGrassTex;
    private string _loadedGrassTexPath;
    private string _currentBackdrop = "light";

    private float _yawDeg = 180f;
    private float _pitchDeg = 9f;
    private float _distance = 2.05f;
    private Vector3 _target = new Vector3(0f, 0.44f, 0f);
    private float _targetYawDeg = 180f;
    private float _targetPitchDeg = 9f;
    private float _targetDistance = 2.05f;
    private Vector3 _targetFocus = new Vector3(0f, 0.44f, 0f);
    private bool _autoRotate;
    private bool _draggingOrbit;
    private bool _draggingPan;
    private Vector3 _lastMousePos;
    private float _lastClickTime;

    // Active chibi state
    private int _currentUnitId;
    private bool _currentIsMale;
    private string _currentIdleClip = "mov_cw_normal_idle001";
    private MotionCommand _lastMotionCmd;
    private TimelineAsset _syntheticTimeline;
    private GameObject _chibiRoot;
    private Animator _chibiAnimator;
    private readonly List<Material> _eyeMats = new List<Material>();
    private readonly List<Material> _mouthMats = new List<Material>();
    private readonly List<string> _chibiBundleKeys = new List<string>();
    private readonly List<Material> _chibiClonedMaterials = new List<Material>();
    private readonly List<Material> _fixtureClonedMaterials = new List<Material>();

    private static void DestroyTrackedMaterials(List<Material> list)
    {
        if (list == null) return;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] != null)
                Destroy(list[i]);
        }
        list.Clear();
    }

    // Facial & blink state
    private EyePreset _activeEye = new EyePreset { openIdx = 1, closeIdx = 5, blinkEnabled = true };
    private MouthPreset _activeMouth = new MouthPreset { closeIdx = 1, middleIdx = -1, openIdx = 3 };
    private float _blinkTimer = 3.2f;
    private float _blinkHold;
    private bool _isBlinking;
    private bool _blinkSuppressed;
    private int _activeMouthAppliedIdx = -1;

    // Motion PlayableGraph state (_S -> _L -> _E chain or single looping clip)
    private PlayableGraph _motionGraph;
    private AnimationMixerPlayable _motionMixer;
    private AnimationClipPlayable _curClipPlayable;
    private AnimationClipPlayable _prevClipPlayable;
    private float _blendTimer;
    private float _blendDuration;
    private readonly Queue<AnimationClip> _clipQueue = new Queue<AnimationClip>();
    private AnimationClip _activeClip;
    private bool _loopActiveClip = true;
    private float _clipElapsed;

    private sealed class CompanionActor
    {
        public int unitId;
        public GameObject root;
        public Animator animator;
        public readonly List<Material> eyeMats = new List<Material>();
        public readonly List<Material> mouthMats = new List<Material>();
        public readonly ChibiSkirtSolver skirtSolver = new ChibiSkirtSolver();
        public EyePreset activeEye = new EyePreset { openIdx = 1, closeIdx = 5, blinkEnabled = true };
        public MouthPreset activeMouth = new MouthPreset { closeIdx = 1, openIdx = 3 };
        public float blinkTimer = 3.4f;
        public float blinkHold;
        public bool isBlinking;
        public bool blinkSuppressed;
        public int activeMouthAppliedIdx = -1;
        public readonly List<EyeCue> eyeCues = new List<EyeCue>();
        public readonly List<MouthCue> mouthCues = new List<MouthCue>();
        public readonly List<TimeWindow> lipSyncWindows = new List<TimeWindow>();
        public readonly List<TimeWindow> blinkWindows = new List<TimeWindow>();
        public readonly List<EmoticonCue> emoticonCues = new List<EmoticonCue>();
        public int lastEyeCueIdx = -1;
        public int lastMouthCueIdx = -1;
        public string boundTrackName;
        public Transform headBone;
        public Vector3 anchorPos;
        public Quaternion anchorRot = Quaternion.identity;
    }

    // Active interactive furniture state (auto-spawned on fixture click, auto-despawned when done or switching back)
    private GameObject _fixtureRoot;
    private GameObject _fixturePedestal;
    private PlayableDirector _fixtureDirector;
    private readonly List<string> _fixtureBundleKeys = new List<string>();
    private readonly Dictionary<string, GameObject> _emoticonPrefabs = new Dictionary<string, GameObject>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AudioClip> _seAudioClips = new Dictionary<string, AudioClip>(StringComparer.OrdinalIgnoreCase);
    private readonly List<CompanionActor> _companions = new List<CompanionActor>();
    private readonly List<string> _companionBundleKeys = new List<string>();
    private bool _fixtureActive;
    private bool _fixtureFinished;
    private bool _fixtureHasChibiTrack;
    private bool _fixtureLooping;
    private bool _fixtureHasLoopWindow;
    private double _fixtureLoopStart;
    private double _fixtureLoopEnd;
    private double _fixtureDuration;
    private float _fixtureAnchorRadius = 0.65f;
    private Vector3 _primaryAnchorPos;
    private Quaternion _primaryAnchorRot = Quaternion.identity;
    private Transform _primaryHeadBone;
    private readonly List<EyeCue> _fixtureEyeCues = new List<EyeCue>();
    private readonly List<MouthCue> _fixtureMouthCues = new List<MouthCue>();
    private readonly List<TimeWindow> _fixtureLipSyncWindows = new List<TimeWindow>();
    private readonly List<TimeWindow> _fixtureBlinkWindows = new List<TimeWindow>();
    private readonly List<EmoticonCue> _fixtureEmoticonCues = new List<EmoticonCue>();
    private readonly List<SeCue> _fixtureSeCues = new List<SeCue>();
    private readonly List<Material> _fixtureCharEyeMats = new List<Material>();
    private readonly List<Material> _fixtureCharMouthMats = new List<Material>();
    private readonly List<IntTextureCue> _fixtureCharEyeCues = new List<IntTextureCue>();
    private readonly List<IntTextureCue> _fixtureCharMouthCues = new List<IntTextureCue>();
    private int _lastFixtureCharEyeIdx = -1;
    private int _lastFixtureCharMouthIdx = -1;
    private int _lastEyeCueIdx = -1;
    private int _lastMouthCueIdx = -1;

    // Automated verification capture state
    private float _captureElapsed;
    private bool _captureTriggered;

    private void Start()
    {
        Application.runInBackground = true;
        QualitySettings.vSyncCount = 1;
        Application.targetFrameRate = 60;

        string cfgPath = Environment.GetEnvironmentVariable("SEKAI_MV_CONFIG");
        if (string.IsNullOrEmpty(cfgPath) || !File.Exists(cfgPath))
        {
            Debug.LogError($"[MysekaiViewer] Config not found: {cfgPath}");
            return;
        }

        _cfg = JsonUtility.FromJson<MysekaiConfig>(File.ReadAllText(cfgPath));
        if (_cfg == null)
        {
            Debug.LogError("[MysekaiViewer] Failed to parse mysekai_config.json");
            return;
        }

        LoadDesktopShaders();
        SetupStudioScene();
        ApplyBackdrop(_cfg.backdrop);
        _autoRotate = _cfg.autoRotate;

        LoadSharedBundles(_cfg.motionBundle, _cfg.settingsBundle);
        LoadChibiFromConfig(_cfg);

        if (_cfg.ipcPort > 0)
            StartIpcServer(_cfg.ipcPort);

        if (!string.IsNullOrEmpty(_cfg.captureFixtureBundle) && !string.IsNullOrEmpty(_cfg.captureTimelineBundle))
        {
            try
            {
                PlayFixtureFromCommand(new FixtureCommand
                {
                    fixtureName = "CaptureFixture",
                    fixtureBundle = _cfg.captureFixtureBundle,
                    timelineBundle = _cfg.captureTimelineBundle,
                    timelineName = _cfg.captureTimelineName,
                    depBundles = _cfg.depBundles,
                    loop = false,
                });
            }
            catch (Exception ex)
            {
                Debug.LogError($"[MysekaiViewer] CaptureFixture failed: {ex}");
            }
        }
    }

    private void Update()
    {
        while (_mainQueue.TryDequeue(out var act))
        {
            try { act(); }
            catch (Exception ex) { Debug.LogError($"[MysekaiViewer] IPC action error: {ex}"); }
        }

        float dt = Mathf.Min(Time.unscaledDeltaTime, 0.05f);
        HandleMouseAndKeyboardInput(dt);
        UpdateCameraTransform(dt);
        UpdateMotionPlayback(dt);
        UpdateFixturePlayback(dt);
        UpdateBlinkAndFacial(dt);

        if (!_captureTriggered && !string.IsNullOrEmpty(_cfg?.capturePath))
        {
            _captureElapsed += dt;
            if (_captureElapsed >= Mathf.Max(0.4f, _cfg.captureAtSec))
            {
                _captureTriggered = true;
                try
                {
                    CaptureSnapshotToFile(_cfg.capturePath, 1280, 720, false);
                    Debug.Log($"[MysekaiViewer] Captured verification frame: {_cfg.capturePath}");
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[MysekaiViewer] Capture failed: {ex}");
                }
                if (_cfg.captureQuitAfter)
                    Application.Quit();
            }
        }
    }

    private void LateUpdate()
    {
        // Keep chibi anchored cleanly on the turntable during Walk/Run/Emote clips (when no furniture timeline is moving them)
        if (_chibiRoot != null && !_fixtureActive)
        {
            _chibiRoot.transform.localPosition = Vector3.zero;
            _chibiRoot.transform.localRotation = Quaternion.identity;
        }
        UpdateSkirtPhysics();
    }

    private void OnDestroy()
    {
        StopIpcServer();
        ClearActiveFixture(returnToIdle: false);
        DestroyMotionGraph();
        if (_chibiRoot != null) Destroy(_chibiRoot);
        DestroyTrackedMaterials(_chibiClonedMaterials);
        if (_floorMat != null) Destroy(_floorMat);
        if (_roomFloorMat != null) Destroy(_roomFloorMat);
        if (_grassFloorMat != null) Destroy(_grassFloorMat);
        if (_loadedRoomTex != null) Destroy(_loadedRoomTex);
        if (_loadedGrassTex != null) Destroy(_loadedGrassTex);
        foreach (var c in _seAudioClips.Values)
            if (c != null) Destroy(c);
        _seAudioClips.Clear();
        foreach (var kv in _loadedBundles)
        {
            if (kv.Value != null)
                try { kv.Value.Unload(true); } catch { }
        }
        _loadedBundles.Clear();
    }

    // =========================================================================
    // Shared Bundles (character_motion + character_settings)
    // =========================================================================
    private AssetBundle GetOrLoadBundle(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
            return null;
        string key = Path.GetFullPath(fullPath);
        if (_loadedBundles.TryGetValue(key, out var cached) && cached != null)
            return cached;
        var ab = AssetBundle.LoadFromFile(key);
        if (ab != null)
            _loadedBundles[key] = ab;
        return ab;
    }

    private void LoadSharedBundles(string motionBundlePath, string settingsBundlePath)
    {
        if (_motionClips.Count == 0 && !string.IsNullOrEmpty(motionBundlePath))
        {
            var ab = GetOrLoadBundle(motionBundlePath);
            if (ab != null)
            {
                var clips = ab.LoadAllAssets<AnimationClip>();
                foreach (var c in clips)
                {
                    if (c != null && !string.IsNullOrEmpty(c.name))
                        _motionClips[c.name] = c;
                }
                Debug.Log($"[MysekaiViewer] Indexed {_motionClips.Count} chibi AnimationClips.");
            }
        }

        if (_eyePresets.Count == 0 && !string.IsNullOrEmpty(settingsBundlePath))
        {
            var ab = GetOrLoadBundle(settingsBundlePath);
            if (ab != null)
                ParseCharacterSettings(ab);
        }
    }

    private void ParseCharacterSettings(AssetBundle settingsAb)
    {
        // Always seed safe defaults first
        _eyePresets["normal"] = new EyePreset { openIdx = 1, closeIdx = 5, blinkEnabled = true };
        _mouthPresets["normal01"] = new MouthPreset { closeIdx = 1, openIdx = 3 };
        _mouthPresets["smile01"] = new MouthPreset { closeIdx = 2, openIdx = 4 };

        try
        {
            var all = settingsAb.LoadAllAssets<UnityEngine.Object>();
            foreach (var obj in all)
            {
                if (obj == null) continue;
                var t = obj.GetType();
                string nm = obj.name ?? "";

                if (nm.IndexOf("NPCAvatarEyeData", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var list = GetFieldOrPropValue(obj, "EyeDataList") as IEnumerable;
                    if (list == null) continue;
                    foreach (var item in list)
                    {
                        string pName = GetFieldOrPropValue(item, "PatternName") as string;
                        if (string.IsNullOrEmpty(pName)) continue;
                        int openIdx = ConvertToInt(GetFieldOrPropValue(item, "OpenEyeIndex"), 1);
                        int closeIdx = ConvertToInt(GetFieldOrPropValue(item, "CloseEyeIndex"), 5);
                        bool blink = ConvertToInt(GetFieldOrPropValue(item, "BlinkEnabled"), 1) != 0;
                        _eyePresets[pName] = new EyePreset { openIdx = openIdx, closeIdx = closeIdx, blinkEnabled = blink };
                    }
                }
                else if (nm.IndexOf("NPCAvatarLipSyncData", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var list = GetFieldOrPropValue(obj, "LipSyncDataList") as IEnumerable;
                    if (list == null) continue;
                    foreach (var item in list)
                    {
                        string mName = GetFieldOrPropValue(item, "Name") as string;
                        if (string.IsNullOrEmpty(mName)) continue;
                        int closeIdx = ConvertToInt(GetFieldOrPropValue(item, "CloseLipSyncIndex"), 1);
                        int midIdx = ConvertToInt(GetFieldOrPropValue(item, "MiddleLipSyncIndex"), -1);
                        int openIdx = ConvertToInt(GetFieldOrPropValue(item, "OpenLipSyncIndex"), 3);
                        _mouthPresets[mName] = new MouthPreset { closeIdx = closeIdx, middleIdx = midIdx, openIdx = openIdx };
                    }
                }
                else if (nm.IndexOf("NPCAvatarDefaultFacialData", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var list = GetFieldOrPropValue(obj, "NPCAvatarDefaultFacialData") as IEnumerable;
                    if (list == null) continue;
                    foreach (var item in list)
                    {
                        int uid = ConvertToInt(GetFieldOrPropValue(item, "CharacterUnitId"), 0);
                        if (uid <= 0) continue;
                        string eName = GetFieldOrPropValue(item, "EyePatternName") as string ?? "normal";
                        string mName = GetFieldOrPropValue(item, "MouthPatternName") as string ?? "smile01";
                        _defaultFacialByUnit[uid] = (eName, mName);
                    }
                }
            }
            Debug.Log($"[MysekaiViewer] Loaded {_eyePresets.Count} eye presets, {_mouthPresets.Count} mouth presets, {_defaultFacialByUnit.Count} default faces.");
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[MysekaiViewer] Character settings parse warning: {ex.Message}");
        }
    }

    private static object GetFieldOrPropValue(object target, string name)
    {
        if (target == null) return null;
        var t = target.GetType();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var f = t.GetField(name, flags);
        if (f != null) return f.GetValue(target);
        var p = t.GetProperty(name, flags);
        if (p != null && p.CanRead) return p.GetValue(target);
        return null;
    }

    private static int ConvertToInt(object val, int fallback)
    {
        if (val == null) return fallback;
        if (val is bool b) return b ? 1 : 0;
        try { return Convert.ToInt32(val); }
        catch { return fallback; }
    }

    // =========================================================================
    // Chibi Loading & Facial Setup
    // =========================================================================
    private void LoadChibiFromConfig(MysekaiConfig req)
    {
        ClearActiveFixture(returnToIdle: false);
        DestroyMotionGraph();

        if (_chibiRoot != null)
        {
            ClearSkirtSolver();
            Destroy(_chibiRoot);
            _chibiRoot = null;
            _chibiAnimator = null;
        }
        _eyeMats.Clear();
        _mouthMats.Clear();
        DestroyTrackedMaterials(_chibiClonedMaterials);

        // Unload previous character-only bundles to keep RAM tiny
        foreach (string key in _chibiBundleKeys)
        {
            if (_loadedBundles.TryGetValue(key, out var oldAb) && oldAb != null)
            {
                try { oldAb.Unload(true); } catch { }
            }
            _loadedBundles.Remove(key);
        }
        _chibiBundleKeys.Clear();

        LoadSharedBundles(req.motionBundle, req.settingsBundle);

        if (req.depBundles != null)
        {
            foreach (string dep in req.depBundles)
            {
                if (string.IsNullOrEmpty(dep) || !File.Exists(dep)) continue;
                string full = Path.GetFullPath(dep);
                if (!_loadedBundles.ContainsKey(full))
                {
                    if (GetOrLoadBundle(full) != null)
                        _chibiBundleKeys.Add(full);
                }
            }
        }

        AssetBundle modelAb = GetOrLoadBundle(req.modelBundle);
        if (modelAb == null)
            throw new Exception($"Could not load chibi model bundle: {req.modelBundle}");
        string modelKey = Path.GetFullPath(req.modelBundle);
        if (!_chibiBundleKeys.Contains(modelKey))
            _chibiBundleKeys.Add(modelKey);

        string chibiPrefabPath = modelAb.GetAllAssetNames()
            .FirstOrDefault(n => n.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase));
        GameObject prefab = !string.IsNullOrEmpty(chibiPrefabPath)
            ? modelAb.LoadAsset<GameObject>(chibiPrefabPath)
            : null;
        if (prefab == null)
        {
            var prefabs = modelAb.LoadAllAssets<GameObject>();
            prefab = prefabs.FirstOrDefault(p => p != null && p.GetComponentInChildren<SkinnedMeshRenderer>(true) != null)
                     ?? prefabs.FirstOrDefault(p => p != null);
        }
        if (prefab == null)
            throw new Exception($"No prefab found inside chibi bundle: {req.modelBundle}");

        _chibiRoot = Instantiate(prefab, _stageRoot);
        _chibiRoot.name = $"Chibi_{req.unitId}";
        _chibiRoot.transform.localPosition = Vector3.zero;
        _chibiRoot.transform.localRotation = Quaternion.identity;
        _chibiRoot.transform.localScale = Vector3.one;

        DisableProblematicChibiComponents(_chibiRoot);
        RebindChibiMaterials(_chibiRoot);

        foreach (var anim in _chibiRoot.GetComponentsInChildren<Animator>(true))
        {
            if (anim == null) continue;
            // Clear baked prefab AnimatorController so it never overwrites PlayableGraph motions in Update/LateUpdate
            anim.runtimeAnimatorController = null;
            anim.applyRootMotion = false;
            anim.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            anim.enabled = true;
        }
        _chibiAnimator = _chibiRoot.GetComponentInChildren<Animator>(true);
        BuildSkirtSolver(_chibiRoot);

        _currentUnitId = req.unitId;
        _currentIsMale = req.isMale ||
                         req.characterId == 11 || req.characterId == 12 ||
                         req.characterId == 13 || req.characterId == 16 ||
                         req.characterId == 23 || req.characterId == 26;
        _currentIdleClip = string.IsNullOrEmpty(req.idleMotion) ? "mov_cw_normal_idle001" : req.idleMotion;

        // Apply authentic default facial expression for this character unit
        string defEye = "normal";
        string defMouth = "smile01";
        if (_defaultFacialByUnit.TryGetValue(_currentUnitId, out var defFace))
        {
            defEye = defFace.eye;
            defMouth = defFace.mouth;
        }
        ApplyFacialPreset(defEye, defMouth);

        // Start signature Idle motion right away
        PlayMotionFromCommand(new MotionCommand
        {
            clipBase = _currentIdleClip,
            eyePreset = defEye,
            mouthPreset = defMouth,
            loop = true,
        });

        ApplyCameraPreset(string.IsNullOrEmpty(req.cameraPreset) ? "front" : req.cameraPreset, immediate: true);
        Debug.Log($"[MysekaiViewer] Loaded chibi unit={req.unitId} ({req.name}) eyeMats={_eyeMats.Count} mouthMats={_mouthMats.Count}");
    }

    private static void DisableProblematicChibiComponents(GameObject root)
    {
        // Disable stubbed runtime MySEKAI NPC controllers so they never spam errors or fight Playables.
        // Keep real MagicaCloth v1.12.13 components (MagicaBoneCloth, MagicaBoneSpring, colliders) enabled!
        foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(true))
        {
            if (mb == null) continue;
            string tn = mb.GetType().FullName ?? mb.GetType().Name;
            if (tn.StartsWith("MagicaCloth.", StringComparison.OrdinalIgnoreCase))
                continue;
            if (tn.IndexOf("Mysekai", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tn.IndexOf("NPCAvatar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tn.IndexOf("Shadow", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                mb.enabled = false;
            }
        }
    }

    // =========================================================================
    // Motion Playback (Idle / Walk / Run / Solo / Emote) — auto-despawns furniture
    // =========================================================================
    private void PlayMotionFromCommand(MotionCommand cmd)
    {
        if (_chibiAnimator == null) return;
        _lastMotionCmd = cmd;

        // Switching to any chibi motion immediately despawns active furniture!
        ClearActiveFixture(returnToIdle: false);
        _chibiAnimator.runtimeAnimatorController = null;
        _chibiAnimator.applyRootMotion = false;

        if (_chibiRoot != null)
        {
            _chibiRoot.transform.localPosition = Vector3.zero;
            _chibiRoot.transform.localRotation = Quaternion.identity;
        }
        ResetAllChibiCloth();

        string eyeP = string.IsNullOrEmpty(cmd.eyePreset) ? "normal" : cmd.eyePreset;
        string mouthP = string.IsNullOrEmpty(cmd.mouthPreset) ? "normal01" : cmd.mouthPreset;
        if (eyeP == "normal" && mouthP == "normal01" && _defaultFacialByUnit.TryGetValue(_currentUnitId, out var df))
        {
            eyeP = df.eye;
            mouthP = df.mouth;
        }
        ApplyFacialPreset(eyeP, mouthP);

        _clipQueue.Clear();
        string baseName = (cmd.clipBase ?? "").Trim();
        AnimationClip exact = FindClip(baseName);
        AnimationClip cS = FindClip(baseName + "_S");
        AnimationClip cL = FindClip(baseName + "_L");
        AnimationClip cE = FindClip(baseName + "_E");

        if (cS != null || cL != null)
        {
            if (cS != null) _clipQueue.Enqueue(cS);
            if (cL != null) _clipQueue.Enqueue(cL);
            if (!cmd.loop && cE != null) _clipQueue.Enqueue(cE);
            _loopActiveClip = cmd.loop || cE == null;
        }
        else if (exact != null)
        {
            _clipQueue.Enqueue(exact);
            _loopActiveClip = true;
        }
        else
        {
            AnimationClip fallback = FindClip(_currentIdleClip) ?? _motionClips.Values.FirstOrDefault();
            if (fallback != null) _clipQueue.Enqueue(fallback);
            _loopActiveClip = true;
        }

        if (_clipQueue.Count > 0)
            PlayNextQueuedClip(crossfadeSec: 0.16f);
    }

    private AnimationClip FindClip(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (_motionClips.TryGetValue(name, out var clip)) return clip;
        return null;
    }

    private void EnsureMotionGraph()
    {
        if (_chibiAnimator == null) return;
        if (_motionGraph.IsValid()) return;
        _motionGraph = PlayableGraph.Create("MysekaiMotionGraph");
        _motionGraph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
        _motionMixer = AnimationMixerPlayable.Create(_motionGraph, 2);
        var output = AnimationPlayableOutput.Create(_motionGraph, "ChibiAnim", _chibiAnimator);
        output.SetSourcePlayable(_motionMixer);
        _motionGraph.Play();
    }

    private void DestroyMotionGraph()
    {
        if (_motionGraph.IsValid())
        {
            try { _motionGraph.Destroy(); } catch { }
        }
        _curClipPlayable = default;
        _prevClipPlayable = default;
        _activeClip = null;
        _clipQueue.Clear();
    }

    private void PlayNextQueuedClip(float crossfadeSec)
    {
        if (_clipQueue.Count == 0 || _chibiAnimator == null) return;
        EnsureMotionGraph();

        var nextClip = _clipQueue.Dequeue();
        bool hasMore = _clipQueue.Count > 0;

        if (_prevClipPlayable.IsValid())
        {
            _motionMixer.DisconnectInput(1);
            _prevClipPlayable.Destroy();
        }
        if (_curClipPlayable.IsValid())
        {
            _motionMixer.DisconnectInput(0);
            _prevClipPlayable = _curClipPlayable;
            _motionGraph.Connect(_prevClipPlayable, 0, _motionMixer, 1);
            _blendDuration = Mathf.Max(0.05f, crossfadeSec);
            _blendTimer = 0f;
            _motionMixer.SetInputWeight(0, 0f);
            _motionMixer.SetInputWeight(1, 1f);
        }
        else
        {
            _blendDuration = 0f;
            _blendTimer = 0f;
            _motionMixer.SetInputWeight(0, 1f);
            _motionMixer.SetInputWeight(1, 0f);
        }

        _curClipPlayable = AnimationClipPlayable.Create(_motionGraph, nextClip);
        _curClipPlayable.SetApplyFootIK(false);
        _curClipPlayable.SetTime(0.0);
        _motionGraph.Connect(_curClipPlayable, 0, _motionMixer, 0);

        _activeClip = nextClip;
        _clipElapsed = 0f;
        if (!hasMore && _loopActiveClip)
        {
            // Keep looping final clip smoothly
        }
        _motionGraph.Evaluate(0f);
    }

    private void UpdateMotionPlayback(float dt)
    {
        if ((_fixtureActive && _fixtureHasChibiTrack) || !_motionGraph.IsValid() || _activeClip == null) return;

        _clipElapsed += dt;
        if (_blendDuration > 0f)
        {
            _blendTimer += dt;
            float t = Mathf.Clamp01(_blendTimer / _blendDuration);
            _motionMixer.SetInputWeight(0, t);
            _motionMixer.SetInputWeight(1, 1f - t);
            if (t >= 1f) _blendDuration = 0f;
        }

        float len = Mathf.Max(0.05f, _activeClip.length);
        bool wrapped = false;
        if (_clipElapsed >= len - 0.04f)
        {
            if (_clipQueue.Count > 0)
            {
                PlayNextQueuedClip(0.12f);
                return;
            }
            if (_loopActiveClip)
            {
                _clipElapsed %= len;
                _curClipPlayable.SetTime(_clipElapsed);
                wrapped = true;
            }
        }
        _motionGraph.Evaluate(wrapped ? 0f : dt);
    }
}
