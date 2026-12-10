using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using Sekai;
using UnityEngine;
using UnityEngine.UI;
using Debug = UnityEngine.Debug;

#if UNITY_EDITOR
using UnityEditor;
#endif

/// <summary>
/// Project SEKAI Story Reader (Live Interactive Player & Deterministic 60fps MP4 Exporter).
/// Plays real JP ScenarioSceneData episodes with Live2D Cubism models, body/facial motions,
/// physics, blinking, breathing, voice-driven lip-sync, backgrounds, screen effects, BGM/SE/voices,
/// and official Project SEKAI Japanese typography (fot-rodinntlgpro-db / eb).
/// Works identically in Unity Editor Play Mode and Standalone Win64 SekaiMvPlayer.exe.
/// </summary>
[DefaultExecutionOrder(-500)]
public partial class StoryViewer : MonoBehaviour
{
    [DefaultExecutionOrder(20000)]
    public class StoryRenderEndHook : MonoBehaviour
    {
        public StoryViewer Owner;
        private void LateUpdate()
        {
            Owner?.OnLateRenderTick();
        }
    }

    [Serializable]
    public class KeyPathPair
    {
        public string key;
        public string path;
    }

    [Serializable]
    public class TranslationEntry
    {
        public int index;
        public string speaker;
        public string body;
    }

    [Serializable]
    public class StoryConfig
    {
        public string appMode = "story";
        public string mode = "live"; // "live" or "render"
        public string scenarioId = "";
        public string title = "Story";
        public string scenarioBundlePath = "";
        public string fallbackBackground = "";
        public string[] bundleFiles;
        public KeyPathPair[] audioMap;
        public TranslationEntry[] translationMap;
        public int width = 1280;
        public int height = 720;
        public int fps = 60;
        public int crf = 18;
        public bool muteAudio;
        public bool muteVoices;
        public bool muteBgm;
        public bool autoAdvance = true;
        public bool hideUi;
        public float textSpeed = 16.67f; // Exact Project SEKAI TalkWindow wordInterval = 0.06s/char
        public float autoHoldPadSec = 0.55f;
        public float maxDurationSec;
        public string ffmpegPath = "";
        public string outputMp4Path = "";
        public string audioEventsJsonPath = "";
    }

    [Serializable]
    public class AudioTimelineEvent
    {
        public string kind; // "bgm", "bgm_stop", "se", "voice"
        public string key;
        public string path;
        public double startSec;
        public double endSec;
        public float volume;
        public bool loop;
    }

    [Serializable]
    private class AudioTimelineManifest
    {
        public string scenarioId;
        public double durationSec;
        public AudioTimelineEvent[] events;
    }

    private StoryConfig _cfg;
    private bool _renderMode;
    private bool _ready;
    private bool _storyFinished;

    // Unified camera & world layers (Background Quads + Live2D Models + ScreenSpaceCamera UI Canvas)
    private Camera _cam;
    private Vector3 _camBasePos = new Vector3(0f, 0f, -10f);
    private float _camBaseOrtho = 1.5f;
    private float _camCurrentOrtho = 1.5f;
    private float _camTargetOrtho = 1.5f;
    private Vector2 _camPanCurrent = Vector2.zero;
    private Vector2 _camPanTarget = Vector2.zero;
    private float _camLerpSpeed = 4f;

    // Background / CG quads
    private GameObject _bgPrimaryGo;
    private MeshRenderer _bgPrimaryMr;
    private Material _bgPrimaryMat;
    private GameObject _bgFadeGo;
    private MeshRenderer _bgFadeMr;
    private Material _bgFadeMat;
    private float _bgFadeAlpha;
    private float _bgFadeSpeed = 3f;

    // Audio playback (live mode) & timeline tracking (render mode)
    private AudioSource _bgmSource;
    private AudioSource _seSource;
    private AudioSource _voiceSource;
    private readonly Dictionary<string, string> _audioPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AudioClip> _audioClipCache = new Dictionary<string, AudioClip>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, float[]> _voiceEnvelopeCache = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, TranslationEntry> _translations = new Dictionary<int, TranslationEntry>();
    private readonly List<AudioTimelineEvent> _audioEvents = new List<AudioTimelineEvent>();
    private AudioTimelineEvent _activeBgmEvent;
    private float _bgmBaseVolume = 0.55f;
    private float _bgmCurrentVolume = 0.55f;
    private float _bgmTargetVolume = 0.55f;
    private float _bgmFadeSpeed = 2f;

    // Active voice tracking (drives lip-sync in both Live and Render modes)
    private string _activeVoiceKey;
    private float _activeVoiceElapsed;
    private float _activeVoiceDuration;

    // Loaded bundles owned by StoryViewer
    private readonly List<AssetBundle> _loadedBundles = new List<AssetBundle>();
    private readonly Dictionary<string, AssetBundle> _bundleByRelKey = new Dictionary<string, AssetBundle>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Texture2D> _bgTextures = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);

    // Master clock
    private double _storyTimeSec;
    private float _liveDtClamp = 0.05f;
    private bool _muted;

    private void Start()
    {
        string cfgPath = Environment.GetEnvironmentVariable("SEKAI_MV_CONFIG");
        if (string.IsNullOrEmpty(cfgPath))
        {
            cfgPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "story_config.json"));
        }
        if (!File.Exists(cfgPath))
        {
            Debug.LogError($"[StoryViewer] Config not found: {cfgPath}");
            QuitWithCode(1);
            return;
        }

        _cfg = JsonUtility.FromJson<StoryConfig>(File.ReadAllText(cfgPath));
        if (_cfg == null)
        {
            Debug.LogError("[StoryViewer] Failed to parse story config JSON.");
            QuitWithCode(1);
            return;
        }

        _renderMode = string.Equals(_cfg.mode, "render", StringComparison.OrdinalIgnoreCase);
        _muted = _cfg.muteAudio;
        Application.runInBackground = true;

        if (_cfg.audioMap != null)
        {
            foreach (var kv in _cfg.audioMap)
            {
                if (kv != null && !string.IsNullOrEmpty(kv.key) && !string.IsNullOrEmpty(kv.path))
                    _audioPaths[kv.key] = kv.path;
            }
        }
        if (_cfg.translationMap != null)
        {
            foreach (var tr in _cfg.translationMap)
            {
                if (tr != null)
                    _translations[tr.index] = tr;
            }
        }

        Debug.Log($"[StoryViewer] SETUP scenario={_cfg.scenarioId} ({_cfg.title}) mode={_cfg.mode} bundles={(_cfg.bundleFiles != null ? _cfg.bundleFiles.Length : 0)} audio={_audioPaths.Count}");

        try
        {
            SetupCameraAndBackground();
            SetupAudioSources();
            SetupUiCanvas();
            LoadStoryBundles();
            InitializeScenario();
        }
        catch (Exception ex)
        {
            Debug.LogError($"[StoryViewer] Initialization failed: {ex}");
            QuitWithCode(1);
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
        }
    }

    private void Update()
    {
        if (!_ready) return;

        if (_renderMode)
        {
            StepRenderFrame();
            return;
        }

        HandleLiveInput();
        float dt = Mathf.Min(Time.unscaledDeltaTime, _liveDtClamp);
        StepStory(dt);
    }

    private void LateUpdate()
    {
        if (!_ready || _renderMode) return;
        RenderLive2DMasksNow();
    }

    private void OnDestroy()
    {
        StopRenderResources();
        CleanupLive2DActors();
        foreach (var ab in _loadedBundles)
        {
            if (ab != null)
            {
                try { ab.Unload(true); } catch { }
            }
        }
        _loadedBundles.Clear();
        _bundleByRelKey.Clear();
        if (_bgPrimaryMat != null) Destroy(_bgPrimaryMat);
        if (_bgFadeMat != null) Destroy(_bgFadeMat);
    }

    private void SetupCameraAndBackground()
    {
        // Disable any pre-existing scene cameras so our Story camera owns rendering cleanly
        foreach (var c in FindObjectsOfType<Camera>())
        {
            c.enabled = false;
        }

        var camGo = new GameObject("StoryCamera");
        camGo.transform.position = _camBasePos;
        _cam = camGo.AddComponent<Camera>();
        _cam.orthographic = true;
        _cam.orthographicSize = _camBaseOrtho;
        _cam.nearClipPlane = 0.1f;
        _cam.farClipPlane = 100f;
        _cam.clearFlags = CameraClearFlags.SolidColor;
        _cam.backgroundColor = Color.black;
        _cam.depth = 0;
        _cam.allowHDR = false;
        _cam.allowMSAA = false;
        camGo.AddComponent<AudioListener>();

        Shader unlitTexShader = Shader.Find("Sprites/Default");
        if (unlitTexShader == null) unlitTexShader = Shader.Find("Unlit/Texture");
        if (unlitTexShader == null) unlitTexShader = Shader.Find("UI/Default");

        _bgPrimaryMat = new Material(unlitTexShader) { color = Color.white };
        _bgFadeMat = new Material(unlitTexShader) { color = new Color(1f, 1f, 1f, 0f) };

        _bgPrimaryGo = CreateBackgroundQuad("StoryBgPrimary", 12f, _bgPrimaryMat, out _bgPrimaryMr);
        _bgFadeGo = CreateBackgroundQuad("StoryBgFade", 11.5f, _bgFadeMat, out _bgFadeMr);
        _bgFadeGo.SetActive(false);
    }

    private GameObject CreateBackgroundQuad(string goName, float worldZ, Material mat, out MeshRenderer mr)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Quad);
        go.name = goName;
        var col = go.GetComponent<Collider>();
        if (col != null) Destroy(col);
        go.transform.position = new Vector3(0f, 0f, worldZ);
        UpdateQuadToFrustum(go.transform, _camBaseOrtho);
        mr = go.GetComponent<MeshRenderer>();
        mr.sharedMaterial = mat;
        mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        mr.receiveShadows = false;
        mr.sortingOrder = -5000;
        return go;
    }

    private void UpdateQuadToFrustum(Transform tr, float orthoSize)
    {
        float h = orthoSize * 2f * 1.04f; // slight overscan for screen shake
        float aspect = _renderMode
            ? ((float)Mathf.Max(1, _cfg.width) / Mathf.Max(1, _cfg.height))
            : ((float)Mathf.Max(1, Screen.width) / Mathf.Max(1, Screen.height));
        aspect = Mathf.Max(aspect, 16f / 9f);
        tr.localScale = new Vector3(h * aspect, h, 1f);
    }

    private void SetupAudioSources()
    {
        var audioRoot = new GameObject("StoryAudio");
        audioRoot.transform.SetParent(transform, false);

        _bgmSource = audioRoot.AddComponent<AudioSource>();
        _bgmSource.loop = true;
        _bgmSource.playOnAwake = false;
        _bgmSource.volume = _bgmBaseVolume;

        _seSource = audioRoot.AddComponent<AudioSource>();
        _seSource.loop = false;
        _seSource.playOnAwake = false;
        _seSource.volume = 0.85f;

        _voiceSource = audioRoot.AddComponent<AudioSource>();
        _voiceSource.loop = false;
        _voiceSource.playOnAwake = false;
        _voiceSource.volume = 1.0f;
    }

    private void LoadStoryBundles()
    {
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var toLoad = new List<string>();
        if (!string.IsNullOrEmpty(_cfg.scenarioBundlePath) && File.Exists(_cfg.scenarioBundlePath))
        {
            string full = Path.GetFullPath(_cfg.scenarioBundlePath);
            if (seenPaths.Add(full)) toLoad.Add(full);
        }
        if (_cfg.bundleFiles != null)
        {
            foreach (var bf in _cfg.bundleFiles)
            {
                if (string.IsNullOrEmpty(bf) || !File.Exists(bf)) continue;
                string full = Path.GetFullPath(bf);
                if (seenPaths.Add(full)) toLoad.Add(full);
            }
        }

        foreach (var path in toLoad)
        {
            AssetBundle ab = AssetBundle.LoadFromFile(path);
            if (ab == null)
            {
                Debug.LogWarning($"[StoryViewer] Failed to load AssetBundle: {path}");
                continue;
            }
            _loadedBundles.Add(ab);
            string norm = path.Replace('\\', '/');
            IndexLoadedBundle(ab, norm);
        }

        Debug.Log($"[StoryViewer] Loaded {_loadedBundles.Count} bundles: models={_modelBundles.Count}, clips={_motionClips.Count}, backgrounds={_bgTextures.Count}");
    }

    private void IndexLoadedBundle(AssetBundle ab, string normPath)
    {
        string lower = normPath.ToLowerInvariant();
        string fileName = Path.GetFileNameWithoutExtension(normPath);

        if (lower.Contains("/live2d/model/"))
        {
            string key = normPath.Substring(lower.IndexOf("/live2d/model/") + "/live2d/model/".Length);
            _modelBundles[key] = ab;
            _modelBundles[fileName] = ab;
            RegisterMotionAssetsFromBundle(ab);
        }
        else if (lower.Contains("/live2d/motion/"))
        {
            RegisterMotionAssetsFromBundle(ab);
        }
        else if (lower.Contains("/scenario/background/") || lower.Contains("/episode_image") || lower.Contains("/screen_image"))
        {
            foreach (var tex in ab.LoadAllAssets<Texture2D>())
            {
                if (tex == null) continue;
                _bgTextures[tex.name] = tex;
            }
            if (!_bgTextures.ContainsKey(fileName))
            {
                var texs = ab.LoadAllAssets<Texture2D>();
                if (texs != null && texs.Length > 0 && texs[0] != null)
                    _bgTextures[fileName] = texs[0];
            }
        }
        else if (lower.Contains("/area/"))
        {
            int idx = lower.IndexOf("/area/");
            string relBundle = normPath.Substring(idx + 1); // e.g. "area/area25", "area/area28"
            foreach (var tex in ab.LoadAllAssets<Texture2D>())
            {
                if (tex == null || tex.width < 512) continue;
                _bgTextures[relBundle + ":" + tex.name] = tex;
                _bgTextures[fileName + ":" + tex.name] = tex;
            }
        }
        _bundleByRelKey[fileName] = ab;
    }

    private void FitBackgroundQuadToTexture(Transform tr, Texture tex)
    {
        if (tr == null) return;
        float frustumH = _camBaseOrtho * 2f * 1.04f; // slight overscan for screen shake
        float viewAspect = _renderMode
            ? ((float)Mathf.Max(1, _cfg.width) / Mathf.Max(1, _cfg.height))
            : ((float)Mathf.Max(1, Screen.width) / Mathf.Max(1, Screen.height));
        viewAspect = Mathf.Max(viewAspect, 16f / 9f);
        float frustumW = frustumH * viewAspect;

        if (tex != null && tex.width > 0 && tex.height > 0)
        {
            float texAspect = (float)tex.width / tex.height;
            if (texAspect >= viewAspect)
            {
                // Wider texture (e.g. area25 2048x858): match frustum height, crop sides cleanly with zero stretch
                tr.localScale = new Vector3(frustumH * texAspect, frustumH, 1f);
            }
            else
            {
                // Taller texture (e.g. scenario/background 2048x1262): match frustum width, crop top/bottom cleanly
                tr.localScale = new Vector3(frustumW, frustumW / texAspect, 1f);
            }
        }
        else
        {
            tr.localScale = new Vector3(frustumW, frustumH, 1f);
        }
    }

    private void SetBackgroundByName(string bgName, float fadeDuration = 0.35f)
    {
        if (string.IsNullOrEmpty(bgName)) return;
        Texture2D tex = ResolveBackgroundTexture(bgName);
        if (tex == null)
        {
            Debug.LogWarning($"[StoryViewer] Background texture not found: {bgName}");
            return;
        }

        if (_bgPrimaryMat.mainTexture == null || fadeDuration <= 0.01f)
        {
            _bgPrimaryMat.mainTexture = tex;
            _bgPrimaryMat.color = GetAmbientBackgroundTint();
            FitBackgroundQuadToTexture(_bgPrimaryGo.transform, tex);
            _bgFadeGo.SetActive(false);
            _bgFadeAlpha = 0f;
        }
        else
        {
            _bgFadeMat.mainTexture = _bgPrimaryMat.mainTexture;
            _bgFadeMat.color = _bgPrimaryMat.color;
            FitBackgroundQuadToTexture(_bgFadeGo.transform, _bgFadeMat.mainTexture);
            _bgFadeAlpha = 1f;
            _bgFadeSpeed = 1f / Mathf.Max(0.05f, fadeDuration);
            _bgFadeGo.SetActive(true);
            _bgPrimaryMat.mainTexture = tex;
            _bgPrimaryMat.color = GetAmbientBackgroundTint();
            FitBackgroundQuadToTexture(_bgPrimaryGo.transform, tex);
        }
        if (_cam != null)
        {
            // Area map cutouts with sky alpha (e.g. area28:house) sit cleanly over official sky blue
            _cam.backgroundColor = bgName.IndexOf("area28", StringComparison.OrdinalIgnoreCase) >= 0
                ? new Color(0.46f, 0.82f, 0.93f, 1f)
                : Color.black;
        }
    }

    private Texture2D ResolveBackgroundTexture(string bgName)
    {
        if (_bgTextures.TryGetValue(bgName, out var exact)) return exact;
        if (bgName.Contains(":"))
        {
            foreach (var kv in _bgTextures)
            {
                if (string.Equals(kv.Key, bgName, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
            string[] parts = bgName.Split(new[] { ':' }, 2);
            string shortBundle = Path.GetFileNameWithoutExtension(parts[0].Replace('\\', '/'));
            string shortComposite = shortBundle + ":" + parts[1];
            foreach (var kv in _bgTextures)
            {
                if (string.Equals(kv.Key, shortComposite, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
        }
        string shortName = Path.GetFileNameWithoutExtension(bgName.Replace('\\', '/'));
        if (_bgTextures.TryGetValue(shortName, out var byShort)) return byShort;
        // Legacy opening/tutorial bg names like "bg00025" map to "bg_a000025"
        if (shortName.Length == 7 && shortName.StartsWith("bg", StringComparison.OrdinalIgnoreCase))
        {
            string legacyAlt = "bg_a0" + shortName.Substring(2);
            if (_bgTextures.TryGetValue(legacyAlt, out var byLegacy)) return byLegacy;
            foreach (var kv in _bgTextures)
            {
                if (kv.Key.IndexOf(legacyAlt, StringComparison.OrdinalIgnoreCase) >= 0)
                    return kv.Value;
            }
        }
        foreach (var kv in _bgTextures)
        {
            if (kv.Key.IndexOf(shortName, StringComparison.OrdinalIgnoreCase) >= 0)
                return kv.Value;
        }
        return null;
    }

    private void QuitWithCode(int code)
    {
#if UNITY_EDITOR
        if (Application.isBatchMode || _renderMode)
            EditorApplication.Exit(code);
        else
            EditorApplication.isPlaying = false;
#else
        Application.Quit(code);
#endif
    }
}
