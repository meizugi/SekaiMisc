using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Sekai;
using Sekai.Core;
using Sekai.Core.Graphics;
using Sekai.Core.Live;
using Sekai.Core.Rendering;
using Sekai.Live;
using Sekai.Live.Model;
using Sekai.Timeline.Common;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Timeline;
using UTJ;

/// <summary>
/// Interactive Offline Virtual Live & Connect Live Free-Roam Viewer (v1.4.0).
/// Plays Classic MCs, Modern MCTimelines, Special Messages, Virtual Live & Solo Live Music,
/// and Paid Connect Live stage shows with WASD/mouse free-roam camera, stage presets,
/// timeline scrubbing, chapter jumping, and synced concert/voice audio.
/// </summary>
[DefaultExecutionOrder(-500)]
public partial class VirtualLiveViewer : MonoBehaviour
{
    [Serializable]
    public class VlMusicItemConfig
    {
        public int id;
        public bool useNonDefaultShader;
    }

    [Serializable]
    public class VlCharConfig
    {
        public int character3dId;
        public int characterId;
        public string name;
        public float heightCm = 158f;
        public bool isMale;
        public string bodyType = "ladies_m";
        public string skinColor = "#fff5e8";
        public string skinShadow1 = "#f4b6cd";
        public string skinShadow2 = "#e982a5";
        public string bodyName;
        public string bodyColorBundle;
        public string faceName;
        public string headName;
        public string headColorBundle;
        public int prefabType;
        public bool isHeelOffset;
        public VlMusicItemConfig[] musicItems;
    }

    [Serializable]
    public class VlMcEvent
    {
        public string kind; // spawn, unspawn, move, rotate, motion, talk, bgm, se, fade, stage_object, lookat, light
        public float time;
        public float duration;
        public int char3dId;
        public int charId;
        public float x;
        public float y;
        public float z;
        public float rotY;
        public string targetPosition;
        public string direction;
        public bool hasDirectionPos;
        public float dirX;
        public float dirZ;
        public string motionKey;
        public string moveKey;
        public string facialKey;
        public string motionBundle;
        public string moveBundle;
        public string facialBundle;
        public string voiceKey;
        public string serif;
        public string bgmKey;
        public string seKey;
        public string wavPath;
        public string objectKey;
        public string objectBundle;
        public float objectScale = 1f;
        public int lookAtType; // 0=Position, 1=Angle, 2=Character, 3=Player, -1=Stop
        public int targetChar3dId;
        public float angleX;
        public float angleY;
        public float speedRate = 1f;
        public bool continuous;
        public int lightTarget; // 0=Stage, 1=Character
        public float intensity = 1f;
        public float rimR = 0.5f;
        public float rimG = 0.5f;
        public float rimB = 0.5f;
        public bool useFade;
        public bool stop;
        public bool fadeIn;
        public string fadeStyle; // "event" or "clip"
        public float fadeTransition;
        public float colorR;
        public float colorG;
        public float colorB;
        public float colorA;
    }

    [Serializable]
    public class VlChapterConfig
    {
        public string kind; // mc, music, connect_music
        public string title;
        public string subtitle;
        public float duration = 60f;
        public int stageId;
        public string stageName;
        public string stageBundle;
        public string[] decorationBundles;
        public string stageOverrideTextureBundle;
        public string stageOverrideTextureFolder;
        public string musicExtensionBundle;
        public string timelineBundle;
        public string[] timelineBundles;
        public string mvDataBundle;
        public string[] stageDeps;
        public string audioPath;
        public string audienceAudioPath;
        public VlCharConfig[] characters;
        public VlMcEvent[] events;
    }

    [Serializable]
    public class VlConfig
    {
        public string appMode = "virtuallive";
        public int virtualLiveId;
        public string liveName;
        public string liveType;
        public int startChapter;
        public float captureAtSec = -1f;
        public string capturePath;
        public bool captureStageCam;
        public float[] captureTimes;
        public string captureDir;
        public bool captureQuitAfter;
        public string[] coreBundleFiles;
        public string[] allBundleFiles;
        public VlChapterConfig[] chapters;
    }

    private struct BundleAssetEntry
    {
        public AssetBundle bundle;
        public string exactName;
    }

    private const string OnDemandRoot = "Assets/Sekai/assetbundle/resources/ondemand/";

    private VlConfig _cfg;
    private readonly Dictionary<string, Shader> _desktopShaders = new Dictionary<string, Shader>(StringComparer.Ordinal);
    private readonly Dictionary<string, AssetBundle> _loadedBundles = new Dictionary<string, AssetBundle>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, BundleAssetEntry> _assetIndex = new Dictionary<string, BundleAssetEntry>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AudioClip> _chapterWavCache = new Dictionary<string, AudioClip>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AnimationClip> _clipCache = new Dictionary<string, AnimationClip>(StringComparer.OrdinalIgnoreCase);

    private GameObject _worldRoot;
    private GameObject _chapterRoot;
    private GameObject _stageRoot;
    private GameObject _charRoot;
    private GameObject _lightRoot;
    private Camera _freeCam;
    private PostEffectV2 _freePostEffect;
    private Camera _directorCam;
    private PostEffectV2 _directorPostEffect;
    private bool _useDirectorCam;

    private AudioSource _musicSource;
    private AudioSource _audienceSource;
    private AudioSource _bgmSource;
    private AudioSource _voiceSource;
    private AudioSource _seSource;

    private int _chapterIndex;
    private int _pendingChapterLoad = -1;
    private VlChapterConfig _chapter;
    private float _time;
    private float _duration = 60f;
    private bool _paused;
    private bool _muted;
    private float _volume = 0.85f;
    private bool _showHud = true;
    private bool _showSubtitles = true;
    private bool _showCrowdPenlights = false;
    private GameObject _crowdPenlightsRoot;
    private Material _crowdPenlightMat;
    private readonly List<Transform> _crowdPenlightSticks = new List<Transform>();
    private SekaiGlobalFlipBookProjector _waterCaustics;
    private bool _showChapterDrawer;
    private Vector2 _drawerScroll;
    private bool _waterEyeLoaded;
    private bool _captureDone;

    private string _activeSpeaker = "";
    private string _activeSerif = "";
    private Color _fadeColor = new Color(0f, 0f, 0f, 0f);
    private float _voiceRms;
    private readonly float[] _audioSampleBuf = new float[256];

    private MethodInfo _charaUpdateMethod;
    private MethodInfo _musicItemStartMethod;
    private MethodInfo _musicItemLateUpdateMethod;
    private MethodInfo _copyTransformLateUpdateMethod;
    private FieldInfo _copyTransformParentNameField;
    private FieldInfo _copyTransformTargetField;
    private FieldInfo _copyTransformInitField;
    private FieldInfo _meshBehaviourGoField;
    private Font _jpFontRegular;
    private Font _jpFontBold;
    private GUIStyle _boxStyle;
    private GUIStyle _subBoxStyle;
    private GUIStyle _titleStyle;
    private GUIStyle _labelStyle;
    private GUIStyle _btnStyle;
    private GUIStyle _btnActiveStyle;
    private GUIStyle _subNameStyle;
    private GUIStyle _subNameShadowStyle;
    private GUIStyle _subTextStyle;
    private GUIStyle _subTextShadowStyle;
    private Texture2D _solidTex;
    private Texture2D _hudBgTex;
    private Texture2D _subBgTex;
    private readonly List<Rect> _hudRects = new List<Rect>();

    private void Start()
    {
        string cfgPath = Environment.GetEnvironmentVariable("SEKAI_MV_CONFIG");
        if (string.IsNullOrEmpty(cfgPath))
            cfgPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "vl_config.json"));

        if (!File.Exists(cfgPath))
        {
            Debug.LogError($"[VirtualLiveViewer] Config not found: {cfgPath}");
            return;
        }

        _cfg = JsonUtility.FromJson<VlConfig>(File.ReadAllText(cfgPath));
        if (_cfg == null || _cfg.chapters == null || _cfg.chapters.Length == 0)
        {
            Debug.LogError("[VirtualLiveViewer] Invalid or empty vl_config.json");
            return;
        }

        Application.runInBackground = true;
        Application.targetFrameRate = 60;
        QualitySettings.vSyncCount = 1;

        _charaUpdateMethod = typeof(CharacterModel).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _musicItemStartMethod = typeof(MusicItemModel).GetMethod("Start", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _musicItemLateUpdateMethod = typeof(MusicItemModel).GetMethod("LateUpdate", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _copyTransformLateUpdateMethod = typeof(CopyTransform).GetMethod("LateUpdate", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _copyTransformParentNameField = typeof(CopyTransform).GetField("parentNodeName", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _copyTransformTargetField = typeof(CopyTransform).GetField("target", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _copyTransformInitField = typeof(CopyTransform).GetField("isInitialized", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _meshBehaviourGoField = typeof(Sekai.LivePerformance.MeshBehaviour).GetField("go", BindingFlags.Instance | BindingFlags.NonPublic);
        InitMusicVideoModelType();

        try
        {
            LoadDesktopShaders();
            SetupBaseRig();
            LoadAllBundles(_cfg.coreBundleFiles, _cfg.allBundleFiles);
            int startIdx = Mathf.Clamp(_cfg.startChapter, 0, _cfg.chapters.Length - 1);
            LoadChapter(startIdx);
        }
        catch (Exception ex)
        {
            Debug.LogError($"[VirtualLiveViewer] Startup failed: {ex}");
        }
    }

    private static void InitMusicVideoModelType()
    {
        try
        {
            var mvModel = new MusicVideoModel(0);
            var instProp = typeof(MusicVideoModel).GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
            if (instProp != null && instProp.CanWrite)
                instProp.SetValue(null, mvModel);
            var typeProp = typeof(MusicVideoModel).GetProperty("current3DType", BindingFlags.Public | BindingFlags.Instance);
            if (typeProp != null && typeProp.CanWrite)
                typeProp.SetValue(mvModel, Sekai.Rendering.Setup3DUtility.SetupType.Setup3DType.MusicVideo);
        }
        catch { }
    }

    private void Update()
    {
        if (_pendingChapterLoad >= 0)
        {
            int next = _pendingChapterLoad;
            _pendingChapterLoad = -1;
            LoadChapter(next);
            return;
        }

        if (_chapter == null) return;

        float dt = Mathf.Min(Time.unscaledDeltaTime, 0.05f);
        HandleShortcuts();
        UpdateFreeCamera(dt);

        if (!_paused)
        {
            _time += dt;
            if (_time >= _duration)
            {
                if (_chapterIndex + 1 < _cfg.chapters.Length)
                {
                    LoadChapter(_chapterIndex + 1);
                    return;
                }
                _time = _duration;
                _paused = true;
                SyncAudioPauseState();
            }
        }

        Shader.SetGlobalFloat("_PerformanceElapsedTime", _time);
        try { Shader.SetGlobalFloat(ShaderPropertyID.PERFORMANCE_ELAPSED_TIME_ID, _time); } catch { }

        if (_chapter.kind == "mc")
            UpdateMcPlayback(_time, dt, isSeek: false);
        else
            UpdateTimelinePlayback(_time, dt, isSeek: false);

        if (!_captureDone && _cfg != null && _cfg.captureTimes != null && _cfg.captureTimes.Length > 0 && !string.IsNullOrEmpty(_cfg.captureDir))
        {
            _captureDone = true;
            _showHud = false;
            StartCoroutine(CaptureMultiFramesCoroutine());
        }
        else if (!_captureDone && _cfg != null && _cfg.captureAtSec >= 0f && !string.IsNullOrEmpty(_cfg.capturePath))
        {
            if (_cfg.captureStageCam && _directorCam != null && !_useDirectorCam)
            {
                _useDirectorCam = true;
                ApplyActiveCamera();
            }
            if (_time < _cfg.captureAtSec)
            {
                SeekTo(_cfg.captureAtSec);
                return;
            }
            _captureDone = true;
            StartCoroutine(CaptureFrameCoroutine(_cfg.capturePath, _cfg.captureQuitAfter));
        }

        UpdateVoiceRms();
    }

    private System.Collections.IEnumerator CaptureMultiFramesCoroutine()
    {
        Directory.CreateDirectory(_cfg.captureDir);
        for (int i = 0; i < _cfg.captureTimes.Length; i++)
        {
            float t = Mathf.Clamp(_cfg.captureTimes[i], 0f, Mathf.Max(0.5f, _duration - 0.5f));
            SeekTo(t);
            yield return null;
            yield return null;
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
                Debug.Log($"[VirtualLiveViewer] CAPTURE {i} t={_time:F2}s -> {outFile}");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[VirtualLiveViewer] CAPTURE {i} failed: {ex.Message}");
            }
        }
        Debug.Log("[VirtualLiveViewer] CAPTURE_DONE");
        if (_cfg.captureQuitAfter)
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit(0);
#endif
        }
    }

    private System.Collections.IEnumerator CaptureFrameCoroutine(string outPath, bool quitAfter)
    {
        yield return null;
        yield return null;
        yield return new WaitForEndOfFrame();
        try
        {
            var cam = (_useDirectorCam && _directorCam != null) ? _directorCam : _freeCam;
            int w = Mathf.Max(640, Screen.width);
            int h = Mathf.Max(360, Screen.height);
            var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            tex.Apply(false, false);
            byte[] png = tex.EncodeToPNG();
            Destroy(tex);
            string dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(outPath, png);
            Debug.Log($"[VirtualLiveViewer] Captured verification frame ({w}x{h}) at t={_time:F2}s -> {outPath}");
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[VirtualLiveViewer] CaptureFrame failed: {ex.Message}");
        }
        if (quitAfter)
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
        }
    }

    private void LateUpdate()
    {
        // Tick CharacterModel internal Update (eyelash/skin/rim/ambient shader blocks)
        if (_charaUpdateMethod != null)
        {
            foreach (var act in _mcActors.Values)
            {
                if (act.model != null && act.model.gameObject.activeInHierarchy)
                {
                    try { _charaUpdateMethod.Invoke(act.model, null); } catch { }
                }
            }
            for (int i = 0; i < _musicChars.Count; i++)
            {
                var cm = _musicChars[i];
                if (cm != null && cm.gameObject.activeInHierarchy)
                {
                    try { _charaUpdateMethod.Invoke(cm, null); } catch { }
                }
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

        if (!_paused)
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

        if (_musicItemLateUpdateMethod != null)
        {
            for (int i = 0; i < _musicItems.Count; i++)
            {
                var mim = _musicItems[i];
                if (mim != null && mim.gameObject.activeInHierarchy)
                {
                    try { _musicItemLateUpdateMethod.Invoke(mim, null); } catch { }
                }
            }
        }

        if (_copyTransformLateUpdateMethod != null)
        {
            for (int i = 0; i < _copyTransforms.Count; i++)
            {
                var ct = _copyTransforms[i];
                if (ct != null && ct.gameObject.activeInHierarchy)
                {
                    try { _copyTransformLateUpdateMethod.Invoke(ct, null); } catch { }
                }
            }
        }

        if (_waterCaustics != null)
        {
            try
            {
                SekaiGlobalFlipBookProjector.SetFlipBookActive(true);
                SekaiGlobalFlipBookProjector.SetTime(_time);
            }
            catch { }
        }
        UpdateCrowdPenlights(_time);
    }

    private void BuildCrowdPenlights()
    {
        if (_crowdPenlightsRoot != null) return;
        _crowdPenlightsRoot = new GameObject("VLCrowdPenlights");
        _crowdPenlightsRoot.transform.SetParent(_worldRoot.transform, false);
        Shader penSh = FindDesktopShaderOrFallback("Universal Render Pipeline/Unlit", "Unlit/Color");
        _crowdPenlightMat = new Material(penSh);
        if (_crowdPenlightMat.HasProperty("_BaseColor")) _crowdPenlightMat.SetColor("_BaseColor", new Color(0.28f, 0.92f, 0.88f, 1f));
        if (_crowdPenlightMat.HasProperty("_Color")) _crowdPenlightMat.SetColor("_Color", new Color(0.28f, 0.92f, 0.88f, 1f));

        // Lightweight semi-circular audience penlight sea behind the front rail (toggleable with [P])
        var rng = new System.Random(2026);
        int rows = 5;
        int perRow = 26;
        for (int r = 0; r < rows; r++)
        {
            float radius = 8.4f + r * 1.45f;
            float baseY = 0.22f + r * 0.08f;
            for (int c = 0; c < perRow; c++)
            {
                float frac = (c + 0.5f) / perRow;
                float angle = Mathf.Lerp(-54f, 54f, frac) * Mathf.Deg2Rad;
                float jitterR = (float)(rng.NextDouble() - 0.5) * 0.50f;
                float jitterA = (float)(rng.NextDouble() - 0.5) * 0.04f;
                float x = Mathf.Sin(angle + jitterA) * (radius + jitterR);
                float z = -Mathf.Cos(angle + jitterA) * (radius + jitterR) - 2.0f;

                var stick = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                stick.name = $"Penlight_{r}_{c}";
                var col = stick.GetComponent<Collider>();
                if (col != null) Destroy(col);
                stick.transform.SetParent(_crowdPenlightsRoot.transform, false);
                stick.transform.localPosition = new Vector3(x, baseY + (float)(rng.NextDouble() * 0.12), z);
                stick.transform.localScale = new Vector3(0.022f, 0.11f, 0.022f);
                var mr = stick.GetComponent<MeshRenderer>();
                mr.sharedMaterial = _crowdPenlightMat;
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
                _crowdPenlightSticks.Add(stick.transform);
            }
        }
        _crowdPenlightsRoot.SetActive(_showCrowdPenlights);
    }

    private Shader FindDesktopShaderOrFallback(string primary, string fallback) => SekaiViewerUtils.FindDesktopShader(_desktopShaders, primary, fallback);

    private void UpdateCrowdPenlights(float t)
    {
        if (_crowdPenlightsRoot == null || !_crowdPenlightsRoot.activeSelf) return;
        for (int i = 0; i < _crowdPenlightSticks.Count; i++)
        {
            var tr = _crowdPenlightSticks[i];
            if (tr == null) continue;
            float phase = t * 5.2f + (i % 13) * 0.28f;
            float sway = Mathf.Sin(phase) * 26f;
            tr.localRotation = Quaternion.Euler(sway * 0.5f, 0f, sway);
        }
        if (_crowdPenlightMat != null)
        {
            float pulse = 0.88f + 0.12f * Mathf.Sin(t * 5.2f);
            Color col = Color.HSVToRGB(Mathf.Repeat(0.49f + 0.04f * Mathf.Sin(t * 0.35f), 1f), 0.72f, pulse);
            if (_crowdPenlightMat.HasProperty("_BaseColor")) _crowdPenlightMat.SetColor("_BaseColor", col);
            if (_crowdPenlightMat.HasProperty("_Color")) _crowdPenlightMat.SetColor("_Color", col);
        }
    }

    private void OnDestroy()
    {
        CleanupChapter();
        foreach (var ab in _loadedBundles.Values)
        {
            try { if (ab != null) ab.Unload(true); } catch { }
        }
        _loadedBundles.Clear();
        _assetIndex.Clear();
        if (_solidTex != null) Destroy(_solidTex);
        if (_hudBgTex != null) Destroy(_hudBgTex);
        if (_subBgTex != null) Destroy(_subBgTex);
        if (_crowdPenlightMat != null) Destroy(_crowdPenlightMat);
    }

    private void HandleShortcuts()
    {
        if (Input.GetKeyDown(KeyCode.Escape))
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
            return;
        }
        if (Input.GetKeyDown(KeyCode.Space))
        {
            _paused = !_paused;
            SyncAudioPauseState();
        }
        if (Input.GetKeyDown(KeyCode.H))
            _showHud = !_showHud;
        if (Input.GetKeyDown(KeyCode.T))
            _showSubtitles = !_showSubtitles;
        if (Input.GetKeyDown(KeyCode.P))
        {
            _showCrowdPenlights = !_showCrowdPenlights;
            if (_crowdPenlightsRoot != null) _crowdPenlightsRoot.SetActive(_showCrowdPenlights);
        }
        if (Input.GetKeyDown(KeyCode.M))
        {
            _muted = !_muted;
            ApplyAudioVolumes();
        }
        if (Input.GetKeyDown(KeyCode.C) && _directorCam != null)
        {
            _useDirectorCam = !_useDirectorCam;
            ApplyActiveCamera();
        }
        if (Input.GetKeyDown(KeyCode.RightArrow))
            SeekTo(Mathf.Min(_duration, _time + 5f));
        if (Input.GetKeyDown(KeyCode.LeftArrow))
            SeekTo(Mathf.Max(0f, _time - 5f));
        if (Input.GetKeyDown(KeyCode.PageDown) && _chapterIndex + 1 < _cfg.chapters.Length)
            _pendingChapterLoad = _chapterIndex + 1;
        if (Input.GetKeyDown(KeyCode.PageUp) && _chapterIndex > 0)
            _pendingChapterLoad = _chapterIndex - 1;
        if (Input.GetKeyDown(KeyCode.Alpha1)) ApplyCameraPreset(0);
        if (Input.GetKeyDown(KeyCode.Alpha2)) ApplyCameraPreset(1);
        if (Input.GetKeyDown(KeyCode.Alpha3)) ApplyCameraPreset(2);
        if (Input.GetKeyDown(KeyCode.Alpha4)) ApplyCameraPreset(3);
        if (Input.GetKeyDown(KeyCode.Alpha5)) ApplyCameraPreset(4);
        if (Input.GetKeyDown(KeyCode.R)) ApplyCameraPreset(0);
    }

    private void SeekTo(float targetTime)
    {
        _time = Mathf.Clamp(targetTime, 0f, _duration);
        if (_chapter == null) return;
        if (_chapter.kind == "mc")
            UpdateMcPlayback(_time, 0f, isSeek: true);
        else
            UpdateTimelinePlayback(_time, 0f, isSeek: true);

        // Settle SpringBones cleanly after large scrub jumps
        foreach (var act in _mcActors.Values)
            if (act.model != null) { try { act.model.CalmDownSpringBone(); } catch { } }
        for (int i = 0; i < _musicChars.Count; i++)
            if (_musicChars[i] != null) { try { _musicChars[i].CalmDownSpringBone(); } catch { } }
    }

    private void SetupBaseRig()
    {
        _worldRoot = new GameObject("VirtualLiveWorld");

        foreach (var c in FindObjectsOfType<Camera>())
            c.gameObject.SetActive(false);

        var camPrefab = Resources.Load<GameObject>("Core/Common/Camera/MainCamera_MV");
        GameObject camGo;
        if (camPrefab != null)
        {
            camGo = Instantiate(camPrefab, _worldRoot.transform, false);
            camGo.name = "VLFreeRoamCamera";
            camGo.transform.localPosition = Vector3.zero;
            camGo.transform.localRotation = Quaternion.identity;
            _freeCam = camGo.GetComponentInChildren<Camera>(true);
            _freePostEffect = camGo.GetComponentInChildren<PostEffectV2>(true);
            foreach (var adj in camGo.GetComponentsInChildren<Sekai.Core.CameraAdjustment>(true))
                adj.enabled = false;
        }
        else
        {
            camGo = new GameObject("VLFreeRoamCamera");
            camGo.transform.SetParent(_worldRoot.transform, false);
            _freeCam = camGo.AddComponent<Camera>();
            _freePostEffect = null;
        }
        if (_freeCam == null) _freeCam = camGo.AddComponent<Camera>();
        _freeCam.clearFlags = CameraClearFlags.SolidColor;
        _freeCam.backgroundColor = new Color(0.03f, 0.04f, 0.08f, 1f);
        _freeCam.nearClipPlane = 0.05f;
        _freeCam.farClipPlane = 500f;
        _freeCam.fieldOfView = 45f;
        _freeCam.cullingMask = ~0;
        _freeCam.depth = 10f;
        if (_freeCam.GetComponent<AudioListener>() == null)
            _freeCam.gameObject.AddComponent<AudioListener>();

        var urpData = _freeCam.GetComponent<UniversalAdditionalCameraData>();
        if (urpData == null) urpData = _freeCam.gameObject.AddComponent<UniversalAdditionalCameraData>();
        urpData.renderPostProcessing = false;
        urpData.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
        urpData.antialiasingQuality = AntialiasingQuality.High;
        urpData.requiresDepthTexture = false;
        if (_freePostEffect != null)
        {
            try
            {
                urpData.SetRenderer(5); // SekaiRendererLive (requires initialized PostEffectV2)
                _freePostEffect.Setup(default, RenderingQuality.High);
                _freePostEffect.Reset();
                _freePostEffect.SetAntiAliasing(AntialiasingMode.SubpixelMorphologicalAntiAliasing);
                _freePostEffect.enabled = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[VirtualLiveViewer] FreeCam PostEffectV2.Setup warning: {ex.Message}");
                try { urpData.SetRenderer(0); } catch { }
            }
        }
        BuildCrowdPenlights();

        _musicSource = CreateAudioSource("Audio_Music", false);
        _audienceSource = CreateAudioSource("Audio_Audience", false);
        _bgmSource = CreateAudioSource("Audio_Bgm", true);
        _voiceSource = CreateAudioSource("Audio_Voice", false);
        _seSource = CreateAudioSource("Audio_SE", false);
        ApplyAudioVolumes();

        ApplyCameraPreset(0);
    }

}
