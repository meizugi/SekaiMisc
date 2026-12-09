using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using Sekai;
using Sekai.Constants;
using Sekai.Core;
using Sekai.Core.Graphics;
using Sekai.Core.Live;
using Sekai.Core.Rendering;
using Sekai.Live;
using Sekai.Live.Model;
using Sekai.Rendering;
using Sekai.Scripts.Live.Common;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UTJ;
using Debug = UnityEngine.Debug;

#if UNITY_EDITOR
using UnityEditor;
#endif

/// <summary>
/// Interactive 3D Costume & Character Viewer for SekaiRender (v1.3.0).
/// Keeps core shaders and shared character assets resident in memory and exposes a loopback HTTP IPC
/// server so the desktop UI can swap characters, bodies, accessories, hairstyles, color variants,
/// studio backdrops, camera presets, and take crisp HD PNG snapshots without restarting Unity.
/// </summary>
public class CostumeViewer : MonoBehaviour
{
    private const string OnDemandRoot = "Assets/Sekai/assetbundle/resources/ondemand/";

    [Serializable]
    public class CostumeLoadRequest
    {
        public string appMode = "costume";
        public string mode = "live"; // "live" or "snapshot"
        public int ipcPort;
        public int characterId = 21;
        public float heightCm = 158f;
        public bool isMale;
        public string skinColor = "#fff5e8";
        public string skinShadow1 = "#f4b6cd";
        public string skinShadow2 = "#e982a5";
        public string bodyName = "21/0001";
        public string bodyType = "ladies_m";
        public string bodyColorBundle = "";
        public string faceName = "21/0001";
        public string headName = "";
        public string headColorBundle = "";
        public bool isHeelOffset = true;
        public bool useHairShadow = true;
        public bool enableSpringBones = true;
        public bool playReaction = true;
        public string backdrop = "light";
        public string cameraPreset = "full";
        public bool autoRotate;
        public string motionBundlePath = "";
        public string[] coreBundleFiles;
        public string[] bundleFiles;
        public string snapshotPath = "";
        public int width = 1280;
        public int height = 720;
        public bool transparent;
    }

    [Serializable]
    public class CameraCommand
    {
        public string preset = "";
        public int autoRotate = -1;
        public string backdrop = "";
        public int enableSpringBones = -1;
        public bool playReaction;
        public bool pauseMotion;
        public int motionPaused = -1;
    }

    [Serializable]
    public class SnapshotCommand
    {
        public string outputPath = "";
        public int width = 1920;
        public int height = 1080;
        public bool transparent;
    }

    private struct BundleAssetEntry
    {
        public AssetBundle bundle;
        public string exactName;
    }

    private CostumeLoadRequest _cfg;
    private bool _snapshotMode;
    private bool _snapshotDone;
    private int _snapshotWarmupFrames;

    // Core persistent bundles (shaders + face/common + water_eye_preset)
    private readonly Dictionary<string, Shader> _desktopShaders = new Dictionary<string, Shader>(StringComparer.Ordinal);
    private readonly Dictionary<string, AssetBundle> _coreBundlesByPath = new Dictionary<string, AssetBundle>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AssetBundle> _charBundlesByPath = new Dictionary<string, AssetBundle>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, BundleAssetEntry> _assetIndex = new Dictionary<string, BundleAssetEntry>(StringComparer.OrdinalIgnoreCase);

    // Scene & lighting
    private Camera _cam;
    private Transform _lightRoot;
    private CharacterLightData _charLightData;
    private Transform _stageRoot;
    private GameObject _floorDisc;
    private Material _floorMat;
    private string _currentBackdrop = "light";
    private MethodInfo _charaUpdateMethod;
    private bool _waterEyeLoaded;

    // Active character state
    private CharacterModel _character;
    private readonly List<SpringManager> _springManagers = new List<SpringManager>();
    private readonly List<SekaiCharacterHair> _hairs = new List<SekaiCharacterHair>();
    private bool _enableSpringBones = true;
    private float _currentHeightMeters = 1.58f;
    private int _currentCharacterId;

    // Official two-layer costume_setting animation playback (motion -> motion_loop, face -> face_loop)
    private PlayableGraph _animGraph;
    private bool _animGraphValid;
    private AnimationClipPlayable _motionPlayable;
    private AnimationClipPlayable _facePlayable;
    private AnimationClip _clipMotionIntro;
    private AnimationClip _clipMotionLoop;
    private AnimationClip _clipFaceIntro;
    private AnimationClip _clipFaceLoop;
    private bool _playingMotionIntro;
    private bool _playingFaceIntro;
    private double _motionIntroElapsed;
    private double _faceIntroElapsed;
    private bool _resumeExistingAnim;
    private bool _savedPlayingMotionIntro;
    private bool _savedPlayingFaceIntro;
    private double _savedMotionTime;
    private double _savedFaceTime;
    private double _savedMotionIntroElapsed;
    private double _savedFaceIntroElapsed;
    private bool _motionPaused;
    private int _springCalmFrames;

    // Interactive orbit / pan / zoom camera state
    private float _yawDeg = 180f; // Front of character (character faces +Z in Sekai V2)
    private float _pitchDeg = 4f;
    private float _distance = 2.65f;
    private Vector3 _target = new Vector3(0f, 0.88f, 0f);
    private float _targetYawDeg = 180f;
    private float _targetPitchDeg = 4f;
    private float _targetDistance = 2.65f;
    private Vector3 _targetFocus = new Vector3(0f, 0.88f, 0f);
    private bool _autoRotate;
    private Vector3 _lastMousePos;
    private bool _draggingOrbit;
    private bool _draggingPan;
    private float _lastClickTime;

    // Loopback HTTP IPC
    private HttpListener _http;
    private Thread _httpThread;
    private volatile bool _httpRunning;
    private readonly ConcurrentQueue<Action> _mainQueue = new ConcurrentQueue<Action>();
    private volatile bool _isSwapping;

    private void Start()
    {
        string cfgPath = Environment.GetEnvironmentVariable("SEKAI_MV_CONFIG");
        if (string.IsNullOrEmpty(cfgPath))
            cfgPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "costume_config.json"));

        if (!File.Exists(cfgPath))
        {
            Debug.LogError($"[CostumeViewer] Config not found: {cfgPath}");
            QuitWithCode(1);
            return;
        }

        _cfg = JsonUtility.FromJson<CostumeLoadRequest>(File.ReadAllText(cfgPath));
        if (_cfg == null)
        {
            Debug.LogError("[CostumeViewer] Failed to parse costume config JSON.");
            QuitWithCode(1);
            return;
        }

        _snapshotMode = string.Equals(_cfg.mode, "snapshot", StringComparison.OrdinalIgnoreCase);
        _enableSpringBones = _cfg.enableSpringBones;
        _autoRotate = _cfg.autoRotate;
        Application.runInBackground = true;
        Application.targetFrameRate = 60;
        QualitySettings.vSyncCount = 1;

        try
        {
            LoadDesktopShaders();
            SetupStudioScene();
            LoadCoreBundles(_cfg.coreBundleFiles);
            ApplyBackdrop(_cfg.backdrop);
            LoadCharacterFromRequest(_cfg);
            ApplyCameraPreset(_cfg.cameraPreset, immediate: true);

            if (!_snapshotMode && _cfg.ipcPort > 0)
                StartIpcServer(_cfg.ipcPort);
        }
        catch (Exception ex)
        {
            Debug.LogError($"[CostumeViewer] Startup failed: {ex}");
            if (_snapshotMode)
            {
                QuitWithCode(1);
                return;
            }
        }
    }

    private void Update()
    {
        while (_mainQueue.TryDequeue(out var act))
        {
            try { act?.Invoke(); }
            catch (Exception ex) { Debug.LogError($"[CostumeViewer] IPC action error: {ex}"); }
        }

        float dt = Mathf.Min(Time.unscaledDeltaTime, 0.05f);
        UpdateAnimationState(dt);

        if (_snapshotMode)
        {
            _snapshotWarmupFrames++;
            if (!_snapshotDone && _snapshotWarmupFrames >= 12)
            {
                _snapshotDone = true;
                try
                {
                    CaptureSnapshotToFile(_cfg.snapshotPath, _cfg.width, _cfg.height, _cfg.transparent);
                    Debug.Log($"[CostumeViewer] Snapshot saved -> {_cfg.snapshotPath}");
                    QuitWithCode(0);
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[CostumeViewer] Snapshot failed: {ex}");
                    QuitWithCode(1);
                }
            }
            return;
        }

        HandleMouseAndKeyboardInput(dt);
        UpdateCameraTransform(dt);
    }

    private void LateUpdate()
    {
        if (_character == null) return;

        // Tick CharacterModel internal Update (shader property blocks / skin / ambient), hair shading & SpringBones
        if (_charaUpdateMethod != null)
        {
            try { _charaUpdateMethod.Invoke(_character, null); } catch { }
        }
        for (int i = 0; i < _hairs.Count; i++)
        {
            if (_hairs[i] != null && _hairs[i].gameObject.activeInHierarchy)
            {
                try { _hairs[i].OnUpdate(); } catch { }
            }
        }

        if (_springCalmFrames > 0)
        {
            _springCalmFrames--;
            try { _character.CalmDownSpringBone(); } catch { }
        }
        else if (_enableSpringBones)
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
    }

    private void OnDestroy()
    {
        StopIpcServer();
        UnloadCurrentCharacter();
        foreach (var ab in _coreBundlesByPath.Values)
        {
            if (ab != null)
            {
                try { ab.Unload(true); } catch { }
            }
        }
        _coreBundlesByPath.Clear();
        _assetIndex.Clear();
        if (_floorMat != null) Destroy(_floorMat);
    }

    // =========================================================================
    // Studio Scene, Lighting & Backdrops
    // =========================================================================
    private void SetupStudioScene()
    {
        foreach (var c in FindObjectsOfType<Camera>())
            c.enabled = false;
        foreach (var l in FindObjectsOfType<Light>())
            l.enabled = false;

        _charaUpdateMethod = typeof(CharacterModel).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _stageRoot = new GameObject("CostumeStageRoot").transform;
        _lightRoot = new GameObject("StudioLightRoot").transform;

        // Main studio camera (perspective, 32° FOV = flattering character proportions like official dressroom)
        var camGo = new GameObject("CostumeStudioCamera");
        _cam = camGo.AddComponent<Camera>();
        _cam.fieldOfView = 32f;
        _cam.nearClipPlane = 0.05f;
        _cam.farClipPlane = 50f;
        _cam.clearFlags = CameraClearFlags.SolidColor;
        _cam.backgroundColor = new Color(0.93f, 0.95f, 0.97f, 1f);
        _cam.cullingMask = (1 << LayerID.LiveMV) | (1 << 0);
        _cam.allowHDR = false;
        _cam.allowMSAA = true;

        var urpCam = camGo.GetComponent<UniversalAdditionalCameraData>() ?? camGo.AddComponent<UniversalAdditionalCameraData>();
        urpCam.renderPostProcessing = false;
        urpCam.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
        urpCam.antialiasingQuality = AntialiasingQuality.High;

        // Official Project SEKAI dressroom lighting rig (mirrors ModelRenderStudioBase.Initialize + MvViewer)
        try
        {
            var globalSettings = GraphicsUtility.CreateGlobalSettings(_lightRoot);
            if (globalSettings != null)
                globalSettings.Quality = SekaiGlobalSettings.GraphicsQuality.High;
        }
        catch (Exception ex) { Debug.LogWarning($"[CostumeViewer] GlobalSettings warning: {ex.Message}"); }

        try
        {
            var ambient = GraphicsUtility.CreateAmbientLight(_lightRoot);
            if (ambient != null)
            {
                // SekaiAmbientLight.Reset() uses 0.5 as 1x neutral exposure (1.0 overexposes skin by 2x)
                ambient.AmbientColor = new Color(0.5f, 0.5f, 0.5f, 1f);
                ambient.Intensity = 1f;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[CostumeViewer] AmbientLight warning: {ex.Message}"); }

        SekaiDirectionalLight sekaiDirLight = null;
        try
        {
            sekaiDirLight = GraphicsUtility.CreateDirectionalLight(_lightRoot);
            if (sekaiDirLight != null)
                sekaiDirLight.transform.localEulerAngles = CharacterLightConstants.DIRECTIONAL_LIGHT_ROTATION;
        }
        catch (Exception ex) { Debug.LogWarning($"[CostumeViewer] DirectionalLight warning: {ex.Message}"); }

        try
        {
            var charAmbient = GraphicsUtility.CreateCharacterAmbientLight(0, _lightRoot);
            if (charAmbient != null)
            {
                charAmbient.FormationId = 0;
                charAmbient.Color = CharacterLightConstants.CHARACTER_AMBIENT_LIGHT_COLOR;
                charAmbient.Intensity = 1f;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[CostumeViewer] CharAmbient warning: {ex.Message}"); }

        try
        {
            var charRim = GraphicsUtility.CreateCharacterRimLight(_lightRoot);
            if (charRim != null)
            {
                charRim.Setup(0, _cam, CharacterLightConstants.CHARACTER_RIM_LIGHT_RANGE);
                charRim.Color = CharacterLightConstants.CHARACTER_RIM_LIGHT_COLOR;
                charRim.transform.localEulerAngles = CharacterLightConstants.CHARACTER_RIM_LIGHT_ROTATION;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[CostumeViewer] CharRim warning: {ex.Message}"); }

        try { GraphicsUtility.CreateGlobalSpotLight(_lightRoot); } catch { }

        _charLightData = sekaiDirLight != null ? new CharacterLightData(sekaiDirLight) : null;

        RenderSettings.ambientMode = AmbientMode.Flat;
        RenderSettings.ambientLight = new Color(0.5f, 0.5f, 0.5f, 1f);

        // Subtle soft shadow disc beneath the character's feet
        _floorDisc = GameObject.CreatePrimitive(PrimitiveType.Quad);
        _floorDisc.name = "StudioFloorShadow";
        var col = _floorDisc.GetComponent<Collider>();
        if (col != null) Destroy(col);
        _floorDisc.transform.position = new Vector3(0f, 0.002f, 0f);
        _floorDisc.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
        _floorDisc.transform.localScale = new Vector3(0.92f, 0.92f, 1f);
        _floorDisc.layer = LayerID.LiveMV;

        var discTex = BuildSoftDiscTexture(128);
        Shader discShader = Shader.Find("Sprites/Default") ?? Shader.Find("Unlit/Transparent");
        _floorMat = new Material(discShader)
        {
            mainTexture = discTex,
            color = new Color(0.08f, 0.14f, 0.24f, 0.18f),
        };
        var floorMr = _floorDisc.GetComponent<MeshRenderer>();
        floorMr.sharedMaterial = _floorMat;
        floorMr.shadowCastingMode = ShadowCastingMode.Off;
        floorMr.receiveShadows = false;
    }

    private static Texture2D BuildSoftDiscTexture(int size)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
        tex.wrapMode = TextureWrapMode.Clamp;
        float half = size * 0.5f;
        var pixels = new Color32[size * size];
        for (int y = 0; y < size; y++)
        {
            float dy = (y + 0.5f - half) / half;
            for (int x = 0; x < size; x++)
            {
                float dx = (x + 0.5f - half) / half;
                float r = Mathf.Sqrt(dx * dx + dy * dy);
                float a = Mathf.Clamp01(1f - Mathf.SmoothStep(0.18f, 0.98f, r));
                pixels[y * size + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(a * a * 255f));
            }
        }
        tex.SetPixels32(pixels);
        tex.Apply(false, true);
        return tex;
    }

    private void ApplyBackdrop(string name)
    {
        string key = string.IsNullOrEmpty(name) ? "light" : name.Trim().ToLowerInvariant();
        _currentBackdrop = key;
        if (_cam == null) return;

        switch (key)
        {
            case "dark":
                _cam.backgroundColor = new Color(0.082f, 0.106f, 0.157f, 1f);
                if (_floorDisc != null) _floorDisc.SetActive(true);
                if (_floorMat != null) _floorMat.color = new Color(0f, 0f, 0f, 0.36f);
                break;
            case "pastel":
            case "pink":
                _cam.backgroundColor = new Color(0.955f, 0.925f, 0.965f, 1f);
                if (_floorDisc != null) _floorDisc.SetActive(true);
                if (_floorMat != null) _floorMat.color = new Color(0.35f, 0.20f, 0.38f, 0.15f);
                break;
            case "teal":
                _cam.backgroundColor = new Color(0.86f, 0.95f, 0.945f, 1f);
                if (_floorDisc != null) _floorDisc.SetActive(true);
                if (_floorMat != null) _floorMat.color = new Color(0.0f, 0.28f, 0.26f, 0.16f);
                break;
            case "green":
                _cam.backgroundColor = new Color(0f, 1f, 0f, 1f);
                if (_floorDisc != null) _floorDisc.SetActive(false);
                break;
            default:
                _cam.backgroundColor = new Color(0.925f, 0.949f, 0.973f, 1f);
                if (_floorDisc != null) _floorDisc.SetActive(true);
                if (_floorMat != null) _floorMat.color = new Color(0.08f, 0.14f, 0.24f, 0.17f);
                break;
        }
    }

    // =========================================================================
    // AssetBundle & Desktop Shader Management
    // =========================================================================
    private void LoadDesktopShaders()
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
    }

    private void LoadCoreBundles(string[] coreFiles)
    {
        if (coreFiles == null || coreFiles.Length == 0) return;

        var shaderFiles = new List<string>();
        var otherFiles = new List<string>();
        foreach (string raw in coreFiles)
        {
            if (string.IsNullOrEmpty(raw) || !File.Exists(raw)) continue;
            string full = Path.GetFullPath(raw);
            if (_coreBundlesByPath.ContainsKey(full)) continue;
            if (full.Replace('\\', '/').ToLowerInvariant().Contains("/shader/")) shaderFiles.Add(full);
            else otherFiles.Add(full);
        }

        foreach (string f in shaderFiles)
        {
            var ab = AssetBundle.LoadFromFile(f);
            if (ab != null) _coreBundlesByPath[f] = ab;
        }
        foreach (string f in otherFiles)
        {
            var ab = AssetBundle.LoadFromFile(f);
            if (ab != null)
            {
                _coreBundlesByPath[f] = ab;
                RebindBundleMaterials(ab);
            }
        }
        RebuildAssetIndex();
        if (!_waterEyeLoaded)
        {
            try
            {
                var waterEyeTable = LoadAsset<WaterEyePresetTable>($"{OnDemandRoot}live_pv/model/character_settings/water_eye_preset/watereyepresettable.asset");
                if (waterEyeTable != null)
                {
                    WaterEyePresetSettings.Setup(waterEyeTable);
                    _waterEyeLoaded = true;
                }
            }
            catch { }
        }
    }

    private void RebuildAssetIndex()
    {
        _assetIndex.Clear();
        IndexBundles(_coreBundlesByPath.Values);
        IndexBundles(_charBundlesByPath.Values);
    }

    private void IndexBundles(IEnumerable<AssetBundle> bundles)
    {
        foreach (var ab in bundles)
        {
            if (ab == null) continue;
            string[] names = ab.GetAllAssetNames();
            for (int i = 0; i < names.Length; i++)
            {
                string exact = names[i];
                string key = exact.Replace('\\', '/').ToLowerInvariant();
                if (!_assetIndex.ContainsKey(key))
                    _assetIndex[key] = new BundleAssetEntry { bundle = ab, exactName = exact };
            }
        }
    }

    private void RebindBundleMaterials(AssetBundle ab)
    {
        if (ab == null) return;
        try
        {
            var mats = ab.LoadAllAssets<Material>();
            for (int i = 0; i < mats.Length; i++)
            {
                var mat = mats[i];
                if (mat == null || mat.shader == null) continue;
                string shName = mat.shader.name;
                if (string.IsNullOrEmpty(shName)) continue;
                if (_desktopShaders.TryGetValue(shName, out var desktopSh) && desktopSh != null && desktopSh.isSupported)
                {
                    int rq = mat.renderQueue;
                    mat.shader = desktopSh;
                    mat.renderQueue = rq;
                }
                else
                {
                    var found = Shader.Find(shName);
                    if (found != null && found.isSupported && found != mat.shader)
                    {
                        int rq = mat.renderQueue;
                        mat.shader = found;
                        mat.renderQueue = rq;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[CostumeViewer] RebindBundleMaterials warning: {ex.Message}");
        }
    }

    private T LoadAsset<T>(string assetPath) where T : UnityEngine.Object
    {
        string key = assetPath.Replace('\\', '/').ToLowerInvariant();
        if (_assetIndex.TryGetValue(key, out var entry) && entry.bundle != null)
            return entry.bundle.LoadAsset<T>(entry.exactName);
        return null;
    }

    private Texture2D LoadTextureByStem(string folder, string stem)
    {
        string prefix = folder.Replace('\\', '/').ToLowerInvariant();
        string needle = "/" + stem.ToLowerInvariant() + ".";
        foreach (var kv in _assetIndex)
        {
            if (kv.Key.StartsWith(prefix, StringComparison.Ordinal) && kv.Key.Contains(needle))
                return kv.Value.bundle.LoadAsset<Texture2D>(kv.Value.exactName);
        }
        return null;
    }

    // =========================================================================
    // Live Character Assembly & Official Costume-Setting Animation
    // =========================================================================
    private void UnloadCurrentCharacter()
    {
        if (_animGraphValid)
        {
            try { _animGraph.Destroy(); } catch { }
            _animGraphValid = false;
        }
        _clipMotionIntro = _clipMotionLoop = _clipFaceIntro = _clipFaceLoop = null;
        _playingMotionIntro = _playingFaceIntro = false;
        _springManagers.Clear();
        _hairs.Clear();

        if (_character != null)
        {
            try { _character.DisposeSpringManagers(); } catch { }
            Destroy(_character.gameObject);
            _character = null;
        }

        // Destroy any leftover children under stageRoot
        if (_stageRoot != null)
        {
            for (int i = _stageRoot.childCount - 1; i >= 0; i--)
                Destroy(_stageRoot.GetChild(i).gameObject);
        }
    }

    private void SyncCharacterBundles(string[] desiredFiles)
    {
        var desired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (desiredFiles != null)
        {
            foreach (string raw in desiredFiles)
            {
                if (string.IsNullOrEmpty(raw) || !File.Exists(raw)) continue;
                string full = Path.GetFullPath(raw);
                if (_coreBundlesByPath.ContainsKey(full)) continue;
                desired.Add(full);
            }
        }

        // Unload only character bundles no longer needed by the new outfit
        var toUnload = new List<string>();
        foreach (var kv in _charBundlesByPath)
        {
            if (!desired.Contains(kv.Key))
                toUnload.Add(kv.Key);
        }
        foreach (string path in toUnload)
        {
            var ab = _charBundlesByPath[path];
            _charBundlesByPath.Remove(path);
            if (ab != null)
            {
                try { ab.Unload(true); } catch { }
            }
        }

        // Load newly needed character/costume/motion bundles
        foreach (string path in desired)
        {
            if (_charBundlesByPath.ContainsKey(path)) continue;
            var ab = AssetBundle.LoadFromFile(path);
            if (ab != null)
            {
                _charBundlesByPath[path] = ab;
                RebindBundleMaterials(ab);
            }
            else
            {
                Debug.LogWarning($"[CostumeViewer] Failed to load bundle: {path}");
            }
        }

        RebuildAssetIndex();
        if (!_waterEyeLoaded)
        {
            try
            {
                var waterEyeTable = LoadAsset<WaterEyePresetTable>($"{OnDemandRoot}live_pv/model/character_settings/water_eye_preset/watereyepresettable.asset");
                if (waterEyeTable != null)
                {
                    WaterEyePresetSettings.Setup(waterEyeTable);
                    _waterEyeLoaded = true;
                }
            }
            catch { }
        }
    }

    private void LoadCharacterFromRequest(CostumeLoadRequest req)
    {
        if (req == null) return;
        _isSwapping = true;
        try
        {
            bool charChanged = _currentCharacterId != req.characterId;
            if (!charChanged && !req.playReaction && _animGraphValid)
            {
                _resumeExistingAnim = true;
                _savedPlayingMotionIntro = _playingMotionIntro;
                _savedPlayingFaceIntro = _playingFaceIntro;
                _savedMotionTime = _motionPlayable.IsValid() ? _motionPlayable.GetTime() : 0.0;
                _savedFaceTime = _facePlayable.IsValid() ? _facePlayable.GetTime() : 0.0;
                _savedMotionIntroElapsed = _motionIntroElapsed;
                _savedFaceIntroElapsed = _faceIntroElapsed;
            }
            else
            {
                _resumeExistingAnim = false;
                _savedPlayingMotionIntro = false;
                _savedPlayingFaceIntro = false;
                _savedMotionTime = 0.0;
                _savedFaceTime = 0.0;
                _savedMotionIntroElapsed = 0.0;
                _savedFaceIntroElapsed = 0.0;
            }
            _currentCharacterId = req.characterId;
            _enableSpringBones = req.enableSpringBones;

            if (req.coreBundleFiles != null && req.coreBundleFiles.Length > 0)
                LoadCoreBundles(req.coreBundleFiles);

            UnloadCurrentCharacter();

            var allCharFiles = new List<string>();
            if (req.bundleFiles != null) allCharFiles.AddRange(req.bundleFiles);
            if (!string.IsNullOrEmpty(req.motionBundlePath)) allCharFiles.Add(req.motionBundlePath);
            SyncCharacterBundles(allCharFiles.ToArray());

            float heightMeters = Mathf.Max(1.0f, req.heightCm) * 0.01f;
            _currentHeightMeters = heightMeters;

            string bodyDir = $"{OnDemandRoot}live_pv/model/characterv2/body/{req.bodyName}/{req.bodyType}/";
            GameObject bodyPrefab = LoadAsset<GameObject>(bodyDir + "body.prefab");
            string facePath = $"{OnDemandRoot}live_pv/model/characterv2/face/{req.faceName}/face.prefab";
            GameObject facePrefab = LoadAsset<GameObject>(facePath);

            if (bodyPrefab == null || facePrefab == null)
            {
                Debug.LogError($"[CostumeViewer] Missing prefab body={bodyPrefab != null} ({bodyDir}) face={facePrefab != null} ({facePath})");
                return;
            }

            var partsGroup = new CharacterModelPartsGroup
            {
                AssetBundleNames = new List<string>
                {
                    $"live_pv/model/characterv2/face/{req.faceName}",
                    $"live_pv/model/characterv2/body/{req.bodyName}/{req.bodyType}",
                },
                Face = new CharacterModelParts { Prefab = facePrefab },
                Body = new CharacterModelParts { Prefab = bodyPrefab },
            };

            if (!string.IsNullOrEmpty(req.bodyColorBundle))
            {
                string colDir = OnDemandRoot + req.bodyColorBundle + "/";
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
            if (!string.IsNullOrEmpty(req.headName))
            {
                string headPath = $"{OnDemandRoot}live_pv/model/characterv2/head_optional/{req.headName}/optional.prefab";
                var headPrefab = LoadAsset<GameObject>(headPath);
                if (headPrefab != null)
                {
                    partsGroup.Accessory = new CharacterModelParts { Prefab = headPrefab };
                    string[] segs = req.headName.Split('/');
                    accessoryPart = segs.Length > 0 ? segs[segs.Length - 1] : "";
                    if (!string.IsNullOrEmpty(req.headColorBundle))
                    {
                        string hColDir = OnDemandRoot + req.headColorBundle + "/";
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

            var faceGo = Instantiate(facePrefab, _stageRoot);
            var bodyGo = Instantiate(bodyPrefab, _stageRoot);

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

            Color skin0 = ParseHexColor(req.skinColor, new Color(1f, 0.96f, 0.91f));
            Color skin1 = ParseHexColor(req.skinShadow1, new Color(0.95f, 0.71f, 0.80f));
            Color skin2 = ParseHexColor(req.skinShadow2, new Color(0.91f, 0.51f, 0.65f));

            cm.Setup(
                req.characterId,
                new CharacterSetupSignals(req.isHeelOffset),
                heightMeters,
                _charLightData,
                new[] { skin0, skin1, skin2 }
            );
            cm.SetupFormation(0);
            cm.SetupHairShadow(req.useHairShadow);
            if (req.isHeelOffset)
            {
                try { cm.SetupHeelOffset(); } catch { }
            }
            try { cm.SetupRenderQueueAndStencil(); } catch { }
            try { cm.UpdateMeshView(true); } catch { }

            SetLayerRecursive(cm.gameObject, LayerID.LiveMV);
            _character = cm;

            foreach (var h in cm.GetComponentsInChildren<SekaiCharacterHair>(true))
            {
                if (h != null) _hairs.Add(h);
            }
            foreach (var sm in cm.GetComponentsInChildren<SpringManager>(true))
            {
                if (sm != null)
                {
                    sm.enabled = false;
                    _springManagers.Add(sm);
                }
            }

            SetupCostumeSettingAnimations(anim, req.motionBundlePath, req.playReaction);
            _springCalmFrames = 3;

            if (charChanged && !string.IsNullOrEmpty(req.cameraPreset))
                ApplyCameraPreset(req.cameraPreset, immediate: false);

            Debug.Log($"[CostumeViewer] Loaded char={req.characterId} body={req.bodyName} face={req.faceName} head={req.headName} springs={_springManagers.Count}");
        }
        finally
        {
            _isSwapping = false;
        }
    }

    private void SetupCostumeSettingAnimations(Animator anim, string motionBundlePath, bool playReaction)
    {
        if (anim == null || string.IsNullOrEmpty(motionBundlePath) || !File.Exists(motionBundlePath))
            return;

        string full = Path.GetFullPath(motionBundlePath);
        if (!_charBundlesByPath.TryGetValue(full, out var ab) || ab == null)
            return;

        var clips = ab.LoadAllAssets<AnimationClip>();
        if (clips == null || clips.Length == 0) return;

        _clipMotionIntro = _clipMotionLoop = _clipFaceIntro = _clipFaceLoop = null;
        for (int i = 0; i < clips.Length; i++)
        {
            var c = clips[i];
            if (c == null) continue;
            string n = c.name.ToLowerInvariant();
            if (n == "motion") _clipMotionIntro = c;
            else if (n == "motion_loop") _clipMotionLoop = c;
            else if (n == "face") _clipFaceIntro = c;
            else if (n == "face_loop") _clipFaceLoop = c;
        }

        if (_clipMotionLoop == null) _clipMotionLoop = _clipMotionIntro;
        if (_clipFaceLoop == null) _clipFaceLoop = _clipFaceIntro;
        if (_clipMotionLoop == null && _clipFaceLoop == null) return;

        // PlayableGraph with 2 layers:
        // Layer 0 = full-body costume_setting motion (override)
        // Layer 1 = facial blendshapes (additive so it never resets Layer 0 body bones to A-pose)
        anim.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        _animGraph = PlayableGraph.Create("CostumeSettingGraph");
        _animGraph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
        var mixer = AnimationLayerMixerPlayable.Create(_animGraph, 2);

        bool wantMotionIntro = _resumeExistingAnim ? _savedPlayingMotionIntro : playReaction;
        var startMotion = (wantMotionIntro && _clipMotionIntro != null) ? _clipMotionIntro : _clipMotionLoop;
        if (startMotion != null)
        {
            _motionPlayable = AnimationClipPlayable.Create(_animGraph, startMotion);
            _motionPlayable.SetApplyFootIK(false);
            if (_resumeExistingAnim && _savedMotionTime > 0.0 && startMotion.length > 0.01f)
            {
                double tM = wantMotionIntro ? Math.Min(_savedMotionTime, startMotion.length - 0.02) : (_savedMotionTime % startMotion.length);
                _motionPlayable.SetTime(Math.Max(0.0, tM));
            }
            _animGraph.Connect(_motionPlayable, 0, mixer, 0);
            mixer.SetInputWeight(0, 1f);
            _playingMotionIntro = wantMotionIntro && _clipMotionIntro != null && _clipMotionIntro != _clipMotionLoop;
            _motionIntroElapsed = (_resumeExistingAnim && _playingMotionIntro) ? _savedMotionIntroElapsed : 0.0;
        }

        bool wantFaceIntro = _resumeExistingAnim ? _savedPlayingFaceIntro : playReaction;
        var startFace = (wantFaceIntro && _clipFaceIntro != null) ? _clipFaceIntro : _clipFaceLoop;
        if (startFace != null)
        {
            _facePlayable = AnimationClipPlayable.Create(_animGraph, startFace);
            _facePlayable.SetApplyFootIK(false);
            if (_resumeExistingAnim && _savedFaceTime > 0.0 && startFace.length > 0.01f)
            {
                double tF = wantFaceIntro ? Math.Min(_savedFaceTime, startFace.length - 0.02) : (_savedFaceTime % startFace.length);
                _facePlayable.SetTime(Math.Max(0.0, tF));
            }
            _animGraph.Connect(_facePlayable, 0, mixer, 1);
            mixer.SetLayerAdditive(1, true);
            mixer.SetInputWeight(1, 1f);
            _playingFaceIntro = wantFaceIntro && _clipFaceIntro != null && _clipFaceIntro != _clipFaceLoop;
            _faceIntroElapsed = (_resumeExistingAnim && _playingFaceIntro) ? _savedFaceIntroElapsed : 0.0;
        }

        var output = AnimationPlayableOutput.Create(_animGraph, "CostumeAnimOutput", anim);
        output.SetSourcePlayable(mixer);
        _animGraph.Play();
        _animGraph.Evaluate(_resumeExistingAnim ? 0.0f : 0.05f);
        _animGraphValid = true;
    }

    private void ResetAllBlendShapes()
    {
        if (_character == null) return;
        foreach (var smr in _character.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (smr == null || smr.sharedMesh == null) continue;
            int cnt = smr.sharedMesh.blendShapeCount;
            for (int i = 0; i < cnt; i++)
                smr.SetBlendShapeWeight(i, 0f);
        }
    }

    private void ReplayReactionMotion()
    {
        if (_character == null) return;
        var anim = _character.GetComponent<Animator>();
        if (anim == null || (_clipMotionIntro == null && _clipMotionLoop == null)) return;

        if (_animGraphValid)
        {
            try { _animGraph.Destroy(); } catch { }
            _animGraphValid = false;
        }

        // Clear any stale mid-blink / facial blendshape weights from face_loop before starting face intro
        ResetAllBlendShapes();
        anim.Rebind();
        anim.Update(0f);

        anim.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        _animGraph = PlayableGraph.Create("CostumeSettingGraph");
        _animGraph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
        var mixer = AnimationLayerMixerPlayable.Create(_animGraph, 2);

        var mClip = _clipMotionIntro ?? _clipMotionLoop;
        if (mClip != null)
        {
            _motionPlayable = AnimationClipPlayable.Create(_animGraph, mClip);
            _motionPlayable.SetApplyFootIK(false);
            _animGraph.Connect(_motionPlayable, 0, mixer, 0);
            mixer.SetInputWeight(0, 1f);
            _playingMotionIntro = _clipMotionIntro != null && _clipMotionIntro != _clipMotionLoop;
            _motionIntroElapsed = 0.0;
        }

        var fClip = _clipFaceIntro ?? _clipFaceLoop;
        if (fClip != null)
        {
            _facePlayable = AnimationClipPlayable.Create(_animGraph, fClip);
            _facePlayable.SetApplyFootIK(false);
            _animGraph.Connect(_facePlayable, 0, mixer, 1);
            mixer.SetLayerAdditive(1, true);
            mixer.SetInputWeight(1, 1f);
            _playingFaceIntro = _clipFaceIntro != null && _clipFaceIntro != _clipFaceLoop;
            _faceIntroElapsed = 0.0;
        }

        var output = AnimationPlayableOutput.Create(_animGraph, "CostumeAnimOutput", anim);
        output.SetSourcePlayable(mixer);
        _animGraph.Play();
        _animGraph.Evaluate(0.05f);
        _animGraphValid = true;
        _motionPaused = false;
    }

    private void UpdateAnimationState(float dt)
    {
        if (!_animGraphValid || _motionPaused) return;

        if (_playingMotionIntro && _clipMotionIntro != null && _clipMotionLoop != null)
        {
            _motionIntroElapsed += dt;
            if (_motionIntroElapsed >= _clipMotionIntro.length)
            {
                SwitchGraphLayerClip(0, _clipMotionLoop, ref _motionPlayable);
                _playingMotionIntro = false;
            }
        }
        else if (!_playingMotionIntro && _clipMotionLoop != null && _motionPlayable.IsValid() && _clipMotionLoop.length > 0.01f)
        {
            double t = _motionPlayable.GetTime();
            if (t >= _clipMotionLoop.length)
                _motionPlayable.SetTime(t % _clipMotionLoop.length);
        }

        if (_playingFaceIntro && _clipFaceIntro != null && _clipFaceLoop != null)
        {
            _faceIntroElapsed += dt;
            if (_faceIntroElapsed >= _clipFaceIntro.length)
            {
                SwitchGraphLayerClip(1, _clipFaceLoop, ref _facePlayable);
                _playingFaceIntro = false;
            }
        }
        else if (!_playingFaceIntro && _clipFaceLoop != null && _facePlayable.IsValid() && _clipFaceLoop.length > 0.01f)
        {
            double t = _facePlayable.GetTime();
            if (t >= _clipFaceLoop.length)
                _facePlayable.SetTime(t % _clipFaceLoop.length);
        }

        _animGraph.Evaluate(dt);
    }

    private void SwitchGraphLayerClip(int layerIndex, AnimationClip newClip, ref AnimationClipPlayable slot)
    {
        if (!_animGraphValid || newClip == null) return;
        var output = (AnimationPlayableOutput)_animGraph.GetOutput(0);
        var mixer = (AnimationLayerMixerPlayable)output.GetSourcePlayable();
        if (slot.IsValid())
        {
            _animGraph.Disconnect(mixer, layerIndex);
            slot.Destroy();
        }
        slot = AnimationClipPlayable.Create(_animGraph, newClip);
        slot.SetApplyFootIK(false);
        _animGraph.Connect(slot, 0, mixer, layerIndex);
        mixer.SetInputWeight(layerIndex, 1f);
    }

    // =========================================================================
    // Orbit / Pan / Zoom Camera Controls
    // =========================================================================
    private void ApplyCameraPreset(string preset, bool immediate)
    {
        float h = _currentHeightMeters > 0.5f ? _currentHeightMeters : 1.58f;
        string p = (preset ?? "full").Trim().ToLowerInvariant();
        switch (p)
        {
            case "face":
                _targetYawDeg = 180f;
                _targetPitchDeg = 2f;
                _targetDistance = 0.98f;
                _targetFocus = new Vector3(0f, h * 0.87f, 0f);
                break;
            case "upper":
                _targetYawDeg = 180f;
                _targetPitchDeg = 3f;
                _targetDistance = Mathf.Max(1.65f, h * 1.12f);
                _targetFocus = new Vector3(0f, h * 0.72f, 0f);
                break;
            case "back":
                _targetYawDeg = 0f;
                _targetPitchDeg = 4f;
                _targetDistance = Mathf.Max(3.25f, h * 2.22f);
                _targetFocus = new Vector3(0f, h * 0.51f, 0f);
                break;
            case "reset":
            case "full":
            default:
                _targetYawDeg = 180f;
                _targetPitchDeg = 4f;
                _targetDistance = Mathf.Max(3.25f, h * 2.22f);
                _targetFocus = new Vector3(0f, h * 0.51f, 0f);
                break;
        }

        if (immediate)
        {
            _yawDeg = _targetYawDeg;
            _pitchDeg = _targetPitchDeg;
            _distance = _targetDistance;
            _target = _targetFocus;
            UpdateCameraTransform(1f);
        }
    }

    private void HandleMouseAndKeyboardInput(float dt)
    {
        if (Input.GetKeyDown(KeyCode.R))
            ApplyCameraPreset("full", immediate: false);
        if (Input.GetKeyDown(KeyCode.Space))
            _motionPaused = !_motionPaused;

        if (Input.GetMouseButtonDown(0))
        {
            float now = Time.unscaledTime;
            if (now - _lastClickTime < 0.28f)
                ApplyCameraPreset("full", immediate: false);
            _lastClickTime = now;
            _draggingOrbit = true;
            _lastMousePos = Input.mousePosition;
        }
        if (Input.GetMouseButtonUp(0))
            _draggingOrbit = false;

        if (Input.GetMouseButtonDown(1) || Input.GetMouseButtonDown(2))
        {
            _draggingPan = true;
            _lastMousePos = Input.mousePosition;
        }
        if (Input.GetMouseButtonUp(1) || Input.GetMouseButtonUp(2))
            _draggingPan = false;

        if (_draggingOrbit)
        {
            Vector3 delta = Input.mousePosition - _lastMousePos;
            _lastMousePos = Input.mousePosition;
            _targetYawDeg += delta.x * 0.42f;
            _targetPitchDeg = Mathf.Clamp(_targetPitchDeg - delta.y * 0.30f, -35f, 55f);
            _autoRotate = false;
        }
        else if (_draggingPan && _cam != null)
        {
            Vector3 delta = Input.mousePosition - _lastMousePos;
            _lastMousePos = Input.mousePosition;
            float panScale = _targetDistance * 0.00145f;
            Vector3 right = _cam.transform.right;
            Vector3 up = _cam.transform.up;
            _targetFocus -= (right * delta.x + up * delta.y) * panScale;
            _targetFocus.y = Mathf.Clamp(_targetFocus.y, 0.12f, _currentHeightMeters + 0.35f);
            _targetFocus.x = Mathf.Clamp(_targetFocus.x, -0.8f, 0.8f);
            _targetFocus.z = Mathf.Clamp(_targetFocus.z, -0.8f, 0.8f);
        }

        float scroll = Input.mouseScrollDelta.y;
        if (Mathf.Abs(scroll) > 0.001f)
        {
            _targetDistance = Mathf.Clamp(_targetDistance * Mathf.Pow(0.88f, scroll), 0.55f, 5.8f);
        }

        if (_autoRotate && !_draggingOrbit)
            _targetYawDeg += 24f * dt;
    }

    private void UpdateCameraTransform(float dt)
    {
        if (_cam == null) return;
        float k = Mathf.Min(1f, dt * 12f);
        _yawDeg = Mathf.Lerp(_yawDeg, _targetYawDeg, k);
        _pitchDeg = Mathf.Lerp(_pitchDeg, _targetPitchDeg, k);
        _distance = Mathf.Lerp(_distance, _targetDistance, k);
        _target = Vector3.Lerp(_target, _targetFocus, k);

        Quaternion rot = Quaternion.Euler(_pitchDeg, _yawDeg, 0f);
        Vector3 pos = _target + rot * new Vector3(0f, 0f, -_distance);
        _cam.transform.position = pos;
        _cam.transform.LookAt(_target, Vector3.up);
        if (_lightRoot != null)
            _lightRoot.rotation = Quaternion.Euler(0f, _yawDeg - 180f, 0f);
    }

    // =========================================================================
    // Crisp HD Snapshot Capture (Opaque or Transparent PNG)
    // =========================================================================
    private void CaptureSnapshotToFile(string outPath, int width, int height, bool transparent)
    {
        if (_cam == null || string.IsNullOrEmpty(outPath)) return;
        int w = Mathf.Clamp(width > 0 ? width : 1920, 256, 3840);
        int h = Mathf.Clamp(height > 0 ? height : 1080, 256, 2160);

        var prevBg = _cam.backgroundColor;
        var prevRt = _cam.targetTexture;
        var prevActive = RenderTexture.active;
        bool prevFloor = _floorDisc != null && _floorDisc.activeSelf;

        var rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32) { antiAliasing = 4 };
        rt.Create();
        try
        {
            if (transparent)
            {
                _cam.backgroundColor = new Color(0f, 0f, 0f, 0f);
                if (_floorDisc != null) _floorDisc.SetActive(false);
            }
            _cam.targetTexture = rt;
            _cam.Render();

            RenderTexture.active = rt;
            var tex = new Texture2D(w, h, transparent ? TextureFormat.RGBA32 : TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            tex.Apply();
            byte[] png = tex.EncodeToPNG();
            Destroy(tex);

            string dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(outPath, png);
        }
        finally
        {
            _cam.targetTexture = prevRt;
            _cam.backgroundColor = prevBg;
            if (_floorDisc != null) _floorDisc.SetActive(prevFloor);
            RenderTexture.active = prevActive;
            rt.Release();
            Destroy(rt);
        }
    }

    // =========================================================================
    // Loopback HTTP IPC Server (127.0.0.1 only)
    // =========================================================================
    private void StartIpcServer(int port)
    {
        try
        {
            _http = new HttpListener();
            _http.Prefixes.Add($"http://127.0.0.1:{port}/");
            _http.Start();
            _httpRunning = true;
            _httpThread = new Thread(IpcListenLoop) { IsBackground = true, Name = "CostumeViewerIPC" };
            _httpThread.Start();
            Debug.Log($"[CostumeViewer] IPC listening on http://127.0.0.1:{port}/");
        }
        catch (Exception ex)
        {
            Debug.LogError($"[CostumeViewer] Failed to start IPC on port {port}: {ex}");
        }
    }

    private void StopIpcServer()
    {
        _httpRunning = false;
        try { _http?.Stop(); } catch { }
        try { _http?.Close(); } catch { }
        _http = null;
    }

    private void IpcListenLoop()
    {
        while (_httpRunning && _http != null && _http.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = _http.GetContext();
            }
            catch
            {
                break;
            }
            HandleHttpRequest(ctx);
        }
    }

    private void HandleHttpRequest(HttpListenerContext ctx)
    {
        string path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/').ToLowerInvariant();
        string body = "";
        if (ctx.Request.HasEntityBody)
        {
            using (var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                body = sr.ReadToEnd();
        }

        string respJson = "{\"ok\":true}";
        int status = 200;

        try
        {
            if (path == "/health" || path == "")
            {
                respJson = $"{{\"ok\":true,\"ready\":true,\"characterId\":{_currentCharacterId},\"swapping\":{(_isSwapping ? "true" : "false")}}}";
            }
            else if (path == "/load")
            {
                var req = JsonUtility.FromJson<CostumeLoadRequest>(body);
                if (req == null)
                {
                    status = 400;
                    respJson = "{\"ok\":false,\"error\":\"invalid JSON\"}";
                }
                else
                {
                    var done = new ManualResetEventSlim(false);
                    string err = null;
                    _mainQueue.Enqueue(() =>
                    {
                        try { LoadCharacterFromRequest(req); }
                        catch (Exception ex) { err = ex.Message; }
                        finally { done.Set(); }
                    });
                    done.Wait(TimeSpan.FromSeconds(15));
                    if (err != null)
                    {
                        status = 500;
                        respJson = $"{{\"ok\":false,\"error\":\"{EscapeJson(err)}\"}}";
                    }
                }
            }
            else if (path == "/camera")
            {
                var cmd = JsonUtility.FromJson<CameraCommand>(body);
                if (cmd != null)
                {
                    _mainQueue.Enqueue(() =>
                    {
                        if (!string.IsNullOrEmpty(cmd.preset))
                            ApplyCameraPreset(cmd.preset, immediate: false);
                        if (cmd.autoRotate >= 0)
                            _autoRotate = cmd.autoRotate != 0;
                        if (!string.IsNullOrEmpty(cmd.backdrop))
                            ApplyBackdrop(cmd.backdrop);
                        if (cmd.enableSpringBones >= 0)
                        {
                            _enableSpringBones = cmd.enableSpringBones != 0;
                            if (_enableSpringBones) _springCalmFrames = 2;
                        }
                        if (cmd.motionPaused >= 0)
                            _motionPaused = cmd.motionPaused != 0;
                        if (cmd.playReaction)
                            ReplayReactionMotion();
                    });
                }
            }
            else if (path == "/screenshot")
            {
                var cmd = JsonUtility.FromJson<SnapshotCommand>(body);
                if (cmd == null || string.IsNullOrEmpty(cmd.outputPath))
                {
                    status = 400;
                    respJson = "{\"ok\":false,\"error\":\"missing outputPath\"}";
                }
                else
                {
                    var done = new ManualResetEventSlim(false);
                    string err = null;
                    _mainQueue.Enqueue(() =>
                    {
                        try { CaptureSnapshotToFile(cmd.outputPath, cmd.width, cmd.height, cmd.transparent); }
                        catch (Exception ex) { err = ex.Message; }
                        finally { done.Set(); }
                    });
                    done.Wait(TimeSpan.FromSeconds(10));
                    if (err != null)
                    {
                        status = 500;
                        respJson = $"{{\"ok\":false,\"error\":\"{EscapeJson(err)}\"}}";
                    }
                    else
                    {
                        respJson = $"{{\"ok\":true,\"outputPath\":\"{EscapeJson(cmd.outputPath)}\"}}";
                    }
                }
            }
            else if (path == "/quit")
            {
                _mainQueue.Enqueue(() => QuitWithCode(0));
            }
            else
            {
                status = 404;
                respJson = "{\"ok\":false,\"error\":\"not found\"}";
            }
        }
        catch (Exception ex)
        {
            status = 500;
            respJson = $"{{\"ok\":false,\"error\":\"{EscapeJson(ex.Message)}\"}}";
        }

        try
        {
            byte[] buf = Encoding.UTF8.GetBytes(respJson);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.ContentLength64 = buf.Length;
            ctx.Response.OutputStream.Write(buf, 0, buf.Length);
            ctx.Response.OutputStream.Close();
        }
        catch { }
    }

    private static string EscapeJson(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", " ");
    }

    private static void SetLayerRecursive(GameObject go, int layer)
    {
        if (go == null) return;
        go.layer = layer;
        var tr = go.transform;
        for (int i = 0; i < tr.childCount; i++)
            SetLayerRecursive(tr.GetChild(i).gameObject, layer);
    }

    private static Color ParseHexColor(string hex, Color fallback)
    {
        if (!string.IsNullOrEmpty(hex) && UnityEngine.ColorUtility.TryParseHtmlString(hex, out var c))
            return c;
        return fallback;
    }

    private static void QuitWithCode(int code)
    {
#if UNITY_EDITOR
        if (Application.isBatchMode) EditorApplication.Exit(code);
        else EditorApplication.isPlaying = false;
#else
        Application.Quit(code);
#endif
    }
}
