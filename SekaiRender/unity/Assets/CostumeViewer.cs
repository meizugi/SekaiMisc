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
public partial class CostumeViewer : MonoBehaviour
{
    private const string OnDemandRoot = "Assets/Sekai/assetbundle/resources/ondemand/";

    [Serializable]
    public class CostumeLoadRequest
    {
        public string appMode = "costume";
        public string mode = "live"; // "live" or "snapshot"
        public int ipcPort;
        public string ipcToken;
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
    private GameObject _dressroomPedestal;
    private Material _dressroomPedestalMat;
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
    private string _ipcToken = "";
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
        if (_dressroomPedestalMat != null) Destroy(_dressroomPedestalMat);
    }

}
