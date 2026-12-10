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
        public int unitId = 1;
        public int characterId = 1;
        public string name = "Hoshino Ichika";
        public string modelBundle;
        public string[] depBundles;
        public string motionBundle;
        public string settingsBundle;
        public string idleMotion = "mov_cw_normal_idle001";
        public string backdrop = "light";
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
    public class FixtureCommand
    {
        public string fixtureName;
        public string fixtureBundle;
        public string timelineBundle;
        public string timelineName;
        public string[] depBundles;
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
        public int openIdx;
    }

    private MysekaiConfig _cfg;
    private readonly ConcurrentQueue<Action> _mainQueue = new ConcurrentQueue<Action>();
    private HttpListener _http;
    private Thread _httpThread;
    private volatile bool _httpRunning;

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
    private GameObject _floorDisc;
    private Material _floorMat;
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
    private string _currentIdleClip = "mov_cw_normal_idle001";
    private GameObject _chibiRoot;
    private Animator _chibiAnimator;
    private readonly List<Material> _eyeMats = new List<Material>();
    private readonly List<Material> _mouthMats = new List<Material>();
    private readonly List<string> _chibiBundleKeys = new List<string>();

    // Facial & blink state
    private EyePreset _activeEye = new EyePreset { openIdx = 1, closeIdx = 5, blinkEnabled = true };
    private MouthPreset _activeMouth = new MouthPreset { closeIdx = 1, openIdx = 3 };
    private float _blinkTimer = 3.2f;
    private float _blinkHold;
    private bool _isBlinking;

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

    // Active interactive furniture state (auto-spawned on fixture click, auto-despawned when done or switching back)
    private GameObject _fixtureRoot;
    private PlayableDirector _fixtureDirector;
    private readonly List<string> _fixtureBundleKeys = new List<string>();
    private bool _fixtureActive;
    private bool _fixtureLooping;
    private double _fixtureDuration;
    private float _fixtureHoldTimer;
    private float _fixtureAnchorRadius = 0.65f;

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
    }

    private void OnDestroy()
    {
        StopIpcServer();
        ClearActiveFixture(returnToIdle: false);
        DestroyMotionGraph();
        if (_chibiRoot != null) Destroy(_chibiRoot);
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
                        int openIdx = ConvertToInt(GetFieldOrPropValue(item, "OpenLipSyncIndex"), 3);
                        _mouthPresets[mName] = new MouthPreset { closeIdx = closeIdx, openIdx = openIdx };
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
            Destroy(_chibiRoot);
            _chibiRoot = null;
            _chibiAnimator = null;
        }
        _eyeMats.Clear();
        _mouthMats.Clear();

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

        _chibiAnimator = _chibiRoot.GetComponentInChildren<Animator>(true);
        if (_chibiAnimator != null)
        {
            _chibiAnimator.applyRootMotion = false;
            _chibiAnimator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            _chibiAnimator.enabled = true;
        }

        _currentUnitId = req.unitId;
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
        // Disable stubbed MagicaCloth or runtime MySEKAI NPC controllers so they never spam errors or fight Playables
        foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(true))
        {
            if (mb == null) continue;
            string tn = mb.GetType().FullName ?? mb.GetType().Name;
            if (tn.IndexOf("Magica", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tn.IndexOf("Mysekai", StringComparison.OrdinalIgnoreCase) >= 0 ||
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

        // Switching to any chibi motion immediately despawns active furniture!
        ClearActiveFixture(returnToIdle: false);

        if (_chibiRoot != null)
        {
            _chibiRoot.transform.localPosition = Vector3.zero;
            _chibiRoot.transform.localRotation = Quaternion.identity;
        }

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
        if (_fixtureActive || !_motionGraph.IsValid() || _activeClip == null) return;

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
            }
        }
        _motionGraph.Evaluate(dt);
    }

    // =========================================================================
    // Interactive Furniture Spawning, Timeline Sync & Automatic Despawning
    // =========================================================================
    private void PlayFixtureFromCommand(FixtureCommand cmd)
    {
        if (_chibiRoot == null || _chibiAnimator == null)
            throw new Exception("No chibi loaded yet.");

        ClearActiveFixture(returnToIdle: false);
        DestroyMotionGraph();

        // Load dependencies first (shared fixture textures / models)
        if (cmd.depBundles != null)
        {
            foreach (string dep in cmd.depBundles)
            {
                if (string.IsNullOrEmpty(dep) || !File.Exists(dep)) continue;
                string full = Path.GetFullPath(dep);
                if (!_loadedBundles.ContainsKey(full))
                {
                    if (GetOrLoadBundle(full) != null)
                        _fixtureBundleKeys.Add(full);
                }
            }
        }

        AssetBundle fixAb = GetOrLoadBundle(cmd.fixtureBundle);
        AssetBundle tlAb = GetOrLoadBundle(cmd.timelineBundle);
        if (fixAb == null) throw new Exception($"Failed to load fixture bundle: {cmd.fixtureBundle}");
        if (tlAb == null) throw new Exception($"Failed to load timeline bundle: {cmd.timelineBundle}");

        string fixKey = Path.GetFullPath(cmd.fixtureBundle);
        string tlKey = Path.GetFullPath(cmd.timelineBundle);
        if (!_fixtureBundleKeys.Contains(fixKey)) _fixtureBundleKeys.Add(fixKey);
        if (!_fixtureBundleKeys.Contains(tlKey)) _fixtureBundleKeys.Add(tlKey);

        // Load the actual Unity .prefab (which contains loc_startXXX anchors & Animator), NOT the raw .fbx mesh!
        string fixPrefabPath = fixAb.GetAllAssetNames()
            .FirstOrDefault(n => n.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase));
        GameObject fixPrefab = !string.IsNullOrEmpty(fixPrefabPath)
            ? fixAb.LoadAsset<GameObject>(fixPrefabPath)
            : null;
        if (fixPrefab == null)
        {
            var fixPrefabs = fixAb.LoadAllAssets<GameObject>();
            fixPrefab = fixPrefabs.FirstOrDefault(p => p != null && p.GetComponentInChildren<Renderer>(true) != null)
                        ?? fixPrefabs.FirstOrDefault(p => p != null);
        }
        if (fixPrefab == null)
            throw new Exception($"No prefab found in fixture bundle: {cmd.fixtureBundle}");

        _fixtureRoot = Instantiate(fixPrefab, _stageRoot);
        _fixtureRoot.name = $"Fixture_{cmd.fixtureName}";
        _fixtureRoot.transform.localPosition = Vector3.zero;
        _fixtureRoot.transform.localRotation = Quaternion.identity;
        _fixtureRoot.transform.localScale = Vector3.one;

        DisableProblematicChibiComponents(_fixtureRoot);
        RebindFixtureMaterials(_fixtureRoot);

        // Compute fixture bounds so camera & floor disc frame both furniture + chibi nicely
        Bounds b = ComputeCombinedBounds(_fixtureRoot);
        _fixtureAnchorRadius = Mathf.Clamp(Mathf.Max(b.extents.x, b.extents.z) + 0.45f, 0.75f, 2.8f);
        UpdateFloorScale(_fixtureAnchorRadius * 1.9f);

        // Locate the requested TimelineAsset (exact match, else best real TimelineAsset with non-null character clips)
        var timelines = tlAb.LoadAllAssets<TimelineAsset>();
        TimelineAsset chosen = null;
        if (!string.IsNullOrEmpty(cmd.timelineName))
        {
            chosen = timelines.FirstOrDefault(t => t != null && string.Equals(t.name, cmd.timelineName, StringComparison.OrdinalIgnoreCase));
        }
        if (chosen == null && timelines.Length > 0)
        {
            chosen = PickBestFixtureTimeline(timelines);
        }

        // Reset chibi to fixture origin before resolving exact loc_startXXX action point
        _chibiRoot.transform.localPosition = Vector3.zero;
        _chibiRoot.transform.localRotation = Quaternion.identity;
        _chibiAnimator.applyRootMotion = true;

        if (chosen != null)
        {
            _fixtureDirector = _fixtureRoot.GetComponent<PlayableDirector>() ?? _fixtureRoot.AddComponent<PlayableDirector>();
            _fixtureDirector.playableAsset = chosen;
            _fixtureDirector.timeUpdateMode = DirectorUpdateMode.GameTime;
            _fixtureDirector.extrapolationMode = DirectorWrapMode.Hold;

            Animator fixAnim = _fixtureRoot.GetComponentInChildren<Animator>(true);
            if (fixAnim != null) fixAnim.cullingMode = AnimatorCullingMode.AlwaysAnimate;

            int boundChibiTracks = 0;
            bool hasLoopTrack = false;
            double maxAnimEnd = 0.0;
            AnimationTrack primaryChibiTrack = null;
            string detectedActionCode = null;

            foreach (var track in chosen.GetOutputTracks())
            {
                if (track == null) continue;
                string tn = track.name ?? "";
                string typeName = track.GetType().Name;

                if (typeName.IndexOf("LoopFlag", StringComparison.OrdinalIgnoreCase) >= 0)
                    hasLoopTrack = true;

                if (track is AnimationTrack animTrack)
                {
                    foreach (var clip in track.GetClips())
                    {
                        if (clip == null) continue;
                        if (clip.end > maxAnimEnd) maxAnimEnd = clip.end;
                        if (detectedActionCode == null && clip.asset is AnimationPlayableAsset apa && apa.clip != null)
                        {
                            string code = ExtractActionPointCode(apa.clip.name);
                            if (!string.IsNullOrEmpty(code))
                                detectedActionCode = code;
                        }
                    }
                    if (tn.IndexOf("Fixture", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (fixAnim != null) _fixtureDirector.SetGenericBinding(track, fixAnim);
                    }
                    else if (boundChibiTracks == 0 ||
                             tn.IndexOf("Character", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             tn == _currentUnitId.ToString())
                    {
                        if (boundChibiTracks == 0 || tn == _currentUnitId.ToString())
                        {
                            _fixtureDirector.SetGenericBinding(track, _chibiAnimator);
                            primaryChibiTrack = animTrack;
                            boundChibiTracks++;
                        }
                    }
                }
                else
                {
                    // Mute non-Animation custom tracks (Emoticon/SE/Camera) so stubbed tracks stay silent
                    try { track.muted = true; } catch { }
                }
            }

            // Place chibi & CharacterAnimator AnimationTrack at the fixture's exact loc_startXXX anchor point!
            Transform startLoc = FindFixtureStartLoc(_fixtureRoot, detectedActionCode);
            Vector3 anchorPos = startLoc != null ? startLoc.position : Vector3.zero;
            Quaternion anchorRot = startLoc != null ? startLoc.rotation : Quaternion.identity;
            _chibiRoot.transform.SetPositionAndRotation(anchorPos, anchorRot);
            if (primaryChibiTrack != null)
            {
                primaryChibiTrack.trackOffset = TrackOffset.ApplyTransformOffsets;
                primaryChibiTrack.position = anchorPos;
                primaryChibiTrack.rotation = anchorRot;
            }

            double tlDur = 0.0;
            try { tlDur = chosen.duration; } catch { }
            _fixtureDuration = Math.Max(1.0, Math.Max(maxAnimEnd, tlDur));
            _fixtureLooping = cmd.loop;
            _fixtureHoldTimer = 0f;
            _fixtureActive = true;

            _fixtureDirector.time = 0.0;
            _fixtureDirector.Play();
            _fixtureDirector.Evaluate();

            // Sample mid-clip pose briefly to discover which way the chibi faces on this fixture, then rewind cleanly to 0
            double probeT = Math.Min(_fixtureDuration * 0.50, 3.6);
            _fixtureDirector.time = probeT;
            _fixtureDirector.Evaluate();
            float faceYaw = DetectChibiFacingYaw();
            _fixtureDirector.time = 0.0;
            _fixtureDirector.Evaluate();

            bool snapCam = !string.IsNullOrEmpty(_cfg?.capturePath);
            FrameFixtureBounds(b, faceYaw, snapCam);

            Debug.Log($"[MysekaiViewer] Playing fixture '{cmd.fixtureName}' timeline='{chosen.name}' dur={_fixtureDuration:F2}s chibiTracks={boundChibiTracks} startLoc={(startLoc != null ? startLoc.name : "origin")} pos={anchorPos} faceYaw={faceYaw:F1}");
        }
        else
        {
            // Fallback: some fixtures store act_*_S / act_*_L clips without a TimelineAsset
            var actClips = tlAb.LoadAllAssets<AnimationClip>();
            if (actClips.Length > 0)
            {
                _chibiAnimator.applyRootMotion = false;
                _clipQueue.Clear();
                foreach (var c in actClips.OrderBy(x => x.name))
                    if (c != null) _clipQueue.Enqueue(c);
                _loopActiveClip = false;
                _fixtureActive = false;
                PlayNextQueuedClip(0.12f);
                Debug.Log($"[MysekaiViewer] Fixture '{cmd.fixtureName}' using {actClips.Length} AnimationClip fallback(s).");
            }
            FrameFixtureBounds(b, 180f, !string.IsNullOrEmpty(_cfg?.capturePath));
        }
    }

    private static TimelineAsset PickBestFixtureTimeline(TimelineAsset[] timelines)
    {
        TimelineAsset best = null;
        int bestScore = -1;
        double bestDur = -1.0;

        foreach (var tl in timelines)
        {
            if (tl == null) continue;
            int realClipCount = 0;
            double maxEnd = 0.0;
            foreach (var track in tl.GetOutputTracks())
            {
                if (!(track is AnimationTrack)) continue;
                string tn = track.name ?? "";
                if (tn.IndexOf("Fixture", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                foreach (var clip in track.GetClips())
                {
                    if (clip == null) continue;
                    if (clip.end > maxEnd) maxEnd = clip.end;
                    if (clip.asset is AnimationPlayableAsset apa && apa.clip != null && !string.IsNullOrEmpty(apa.clip.name))
                        realClipCount++;
                }
            }
            int score = (realClipCount > 0 ? 100 : 0)
                        + (tl.name.StartsWith("tl_", StringComparison.OrdinalIgnoreCase) ? 20 : 0)
                        + (tl.name.IndexOf("loop", StringComparison.OrdinalIgnoreCase) >= 0 ? 10 : 0)
                        + Math.Min(realClipCount, 10);
            if (score > bestScore || (score == bestScore && maxEnd > bestDur))
            {
                bestScore = score;
                bestDur = maxEnd;
                best = tl;
            }
        }
        return best ?? timelines[0];
    }

    private static string ExtractActionPointCode(string clipName)
    {
        if (string.IsNullOrEmpty(clipName)) return null;
        // Match "..._013_S" / "..._011_L" / "..._013_E" -> "013" / "011"
        string[] parts = clipName.Split('_');
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            string p = parts[i];
            if (p.Length == 3 && char.IsDigit(p[0]) && char.IsDigit(p[1]) && char.IsDigit(p[2]))
                return p;
        }
        return null;
    }

    private static Transform FindFixtureStartLoc(GameObject fixtureRoot, string actionCode)
    {
        if (fixtureRoot == null) return null;
        var all = fixtureRoot.GetComponentsInChildren<Transform>(true);
        if (!string.IsNullOrEmpty(actionCode))
        {
            string exact = "loc_start" + actionCode;
            foreach (var t in all)
            {
                if (t != null && string.Equals(t.name, exact, StringComparison.OrdinalIgnoreCase))
                    return t;
            }
            foreach (var t in all)
            {
                if (t != null && t.name.StartsWith(exact, StringComparison.OrdinalIgnoreCase))
                    return t;
            }
        }
        // Fallback priority: loc_start013 (front center) -> loc_start011 -> any loc_start*
        foreach (string pref in new[] { "loc_start013", "loc_start011", "loc_start012", "loc_start014" })
        {
            foreach (var t in all)
            {
                if (t != null && string.Equals(t.name, pref, StringComparison.OrdinalIgnoreCase))
                    return t;
            }
        }
        foreach (var t in all)
        {
            if (t != null && t.name.StartsWith("loc_start", StringComparison.OrdinalIgnoreCase))
                return t;
        }
        return null;
    }

    private float DetectChibiFacingYaw()
    {
        if (_chibiRoot == null) return 180f;
        Vector3 fwd = _chibiAnimator != null ? _chibiAnimator.transform.forward : _chibiRoot.transform.forward;
        // If root stayed unrotated, check head/neck/chest child orientation
        if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.forward;
        if (Vector3.Dot(fwd, Vector3.forward) > 0.999f && _chibiAnimator != null)
        {
            var head = _chibiAnimator.GetBoneTransform(HumanBodyBones.Head) ?? _chibiAnimator.GetBoneTransform(HumanBodyBones.Chest);
            if (head != null)
            {
                Vector3 hf = head.forward;
                hf.y = 0f;
                if (hf.sqrMagnitude > 0.01f) fwd = hf.normalized;
            }
        }
        fwd.y = 0f;
        if (fwd.sqrMagnitude < 0.001f) return 180f;
        fwd.Normalize();
        return Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg + 180f;
    }

    private void UpdateFixturePlayback(float dt)
    {
        if (!_fixtureActive || _fixtureDirector == null) return;

        if (_fixtureDirector.time >= _fixtureDuration - 0.02)
        {
            if (_fixtureLooping)
            {
                _fixtureDirector.time = 0.0;
                _fixtureDirector.Evaluate();
                return;
            }
            _fixtureHoldTimer += dt;
            if (_fixtureHoldTimer >= 0.45f)
            {
                Debug.Log("[MysekaiViewer] Fixture interaction finished — automatically despawning furniture and returning to Idle.");
                ClearActiveFixture(returnToIdle: true);
            }
        }
    }

    private void ClearActiveFixture(bool returnToIdle)
    {
        bool hadFixture = _fixtureRoot != null || _fixtureActive;
        _fixtureActive = false;
        _fixtureHoldTimer = 0f;

        if (_fixtureDirector != null)
        {
            try { _fixtureDirector.Stop(); } catch { }
            _fixtureDirector = null;
        }
        if (_fixtureRoot != null)
        {
            Destroy(_fixtureRoot);
            _fixtureRoot = null;
        }
        foreach (string key in _fixtureBundleKeys)
        {
            if (_loadedBundles.TryGetValue(key, out var ab) && ab != null)
            {
                try { ab.Unload(true); } catch { }
            }
            _loadedBundles.Remove(key);
        }
        _fixtureBundleKeys.Clear();

        if (_chibiAnimator != null)
            _chibiAnimator.applyRootMotion = false;
        if (_chibiRoot != null)
        {
            _chibiRoot.transform.localPosition = Vector3.zero;
            _chibiRoot.transform.localRotation = Quaternion.identity;
        }
        UpdateFloorScale(0.95f);

        if (hadFixture && returnToIdle && _chibiAnimator != null)
        {
            string defEye = "normal";
            string defMouth = "smile01";
            if (_defaultFacialByUnit.TryGetValue(_currentUnitId, out var df))
            {
                defEye = df.eye;
                defMouth = df.mouth;
            }
            PlayMotionFromCommand(new MotionCommand
            {
                clipBase = _currentIdleClip,
                eyePreset = defEye,
                mouthPreset = defMouth,
                loop = true,
            });
            ApplyCameraPreset("front", immediate: false);
        }
    }

    private static Bounds ComputeCombinedBounds(GameObject root)
    {
        var rends = root.GetComponentsInChildren<Renderer>(true);
        Bounds b = new Bounds(new Vector3(0f, 0.45f, 0f), new Vector3(0.9f, 0.9f, 0.9f));
        bool init = false;
        foreach (var r in rends)
        {
            if (r == null || !r.enabled) continue;
            string n = r.gameObject.name.ToLowerInvariant();
            if (n.Contains("shadow") || n.Contains("collider")) continue;
            if (!init) { b = r.bounds; init = true; }
            else b.Encapsulate(r.bounds);
        }
        return b;
    }
}
