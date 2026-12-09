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
        public string kind; // spawn, unspawn, move, rotate, motion, talk, bgm, se, fade
        public float time;
        public float duration;
        public int char3dId;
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

        if (!_captureDone && _cfg != null && _cfg.captureAtSec >= 0f && !string.IsNullOrEmpty(_cfg.capturePath))
        {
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
        urpData.antialiasing = AntialiasingMode.None;
        if (_freePostEffect != null)
        {
            try
            {
                urpData.SetRenderer(5); // SekaiRendererLive (requires initialized PostEffectV2)
                _freePostEffect.Setup(default, RenderingQuality.High);
                _freePostEffect.Reset();
                _freePostEffect.SetAntiAliasing(AntialiasingMode.None);
                _freePostEffect.enabled = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[VirtualLiveViewer] FreeCam PostEffectV2.Setup warning: {ex.Message}");
                try { urpData.SetRenderer(0); } catch { }
            }
        }

        _musicSource = CreateAudioSource("Audio_Music", false);
        _audienceSource = CreateAudioSource("Audio_Audience", false);
        _bgmSource = CreateAudioSource("Audio_Bgm", true);
        _voiceSource = CreateAudioSource("Audio_Voice", false);
        _seSource = CreateAudioSource("Audio_SE", false);
        ApplyAudioVolumes();

        ApplyCameraPreset(0);
    }

    private AudioSource CreateAudioSource(string name, bool loop)
    {
        var go = new GameObject(name);
        go.transform.SetParent(_worldRoot.transform, false);
        var src = go.AddComponent<AudioSource>();
        src.playOnAwake = false;
        src.loop = loop;
        src.spatialBlend = 0f;
        return src;
    }

    private void ApplyAudioVolumes()
    {
        float v = _muted ? 0f : _volume;
        if (_musicSource != null) _musicSource.volume = v;
        if (_audienceSource != null) _audienceSource.volume = v * 0.45f;
        if (_bgmSource != null) _bgmSource.volume = v * 0.55f;
        if (_voiceSource != null) _voiceSource.volume = v;
        if (_seSource != null) _seSource.volume = v * 0.75f;
    }

    private static void ResumeAudioSource(AudioSource src, float desiredTime, bool allowLoop)
    {
        if (src == null || src.clip == null) return;
        float len = src.clip.length;
        if (len <= 0.05f) return;
        if (!allowLoop && desiredTime >= len - 0.02f)
        {
            if (src.isPlaying) src.Stop();
            return;
        }
        float clamped = allowLoop ? (desiredTime % len) : Mathf.Clamp(desiredTime, 0f, len - 0.02f);
        src.time = clamped;
        if (!src.isPlaying) src.Play();
        else src.UnPause();
    }

    private void SyncAudioPauseState()
    {
        if (_paused)
        {
            if (_musicSource != null && _musicSource.isPlaying) _musicSource.Pause();
            if (_audienceSource != null && _audienceSource.isPlaying) _audienceSource.Pause();
            if (_bgmSource != null && _bgmSource.isPlaying) _bgmSource.Pause();
            if (_voiceSource != null && _voiceSource.isPlaying) _voiceSource.Pause();
        }
        else
        {
            if (_chapter != null && _chapter.kind == "mc")
            {
                if (_bgmSource != null && _bgmSource.clip != null && !_bgmSource.isPlaying)
                    _bgmSource.Play();
                // Re-sync active talk clip cleanly if we paused + scrubbed
                if (_activeTalkIdx >= 0 && _chapter.events != null && _activeTalkIdx < _chapter.events.Length)
                {
                    var tev = _chapter.events[_activeTalkIdx];
                    ResumeAudioSource(_voiceSource, _time - tev.time, allowLoop: false);
                }
            }
            else
            {
                ResumeAudioSource(_musicSource, _time, allowLoop: false);
                ResumeAudioSource(_audienceSource, _time, allowLoop: false);
            }
        }
    }

    private void StopAllAudio()
    {
        if (_musicSource != null) { _musicSource.Stop(); _musicSource.clip = null; }
        if (_audienceSource != null) { _audienceSource.Stop(); _audienceSource.clip = null; }
        if (_bgmSource != null) { _bgmSource.Stop(); _bgmSource.clip = null; }
        if (_voiceSource != null) { _voiceSource.Stop(); _voiceSource.clip = null; }
        if (_seSource != null) { _seSource.Stop(); _seSource.clip = null; }
    }

    private void DisposeChapterAudioClips()
    {
        StopAllAudio();
        foreach (var clip in _chapterWavCache.Values)
        {
            if (clip != null) Destroy(clip);
        }
        _chapterWavCache.Clear();
    }

    private AudioClip LoadWavCached(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        if (_chapterWavCache.TryGetValue(path, out var clip) && clip != null) return clip;
        try
        {
            clip = WavLoader.LoadClip(path);
            if (clip != null) _chapterWavCache[path] = clip;
            return clip;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[VirtualLiveViewer] Failed loading WAV '{path}': {ex.Message}");
            return null;
        }
    }

    private void UpdateVoiceRms()
    {
        if (_voiceSource != null && _voiceSource.isPlaying)
        {
            _voiceSource.GetOutputData(_audioSampleBuf, 0);
            float sum = 0f;
            for (int i = 0; i < _audioSampleBuf.Length; i++)
                sum += _audioSampleBuf[i] * _audioSampleBuf[i];
            float rms = Mathf.Sqrt(sum / _audioSampleBuf.Length);
            _voiceRms = Mathf.Lerp(_voiceRms, Mathf.Clamp01(rms * 6.5f), 0.45f);
        }
        else
        {
            _voiceRms = Mathf.Lerp(_voiceRms, 0f, 0.35f);
        }
    }

    private void ApplyActiveCamera()
    {
        bool useDir = _useDirectorCam && _directorCam != null;
        if (_freeCam != null) _freeCam.enabled = !useDir;
        if (_freePostEffect != null) _freePostEffect.enabled = !useDir;
        if (_directorCam != null) _directorCam.enabled = useDir;
        if (_directorPostEffect != null) _directorPostEffect.enabled = useDir;
        // Point rim lights at active camera
        var activeCam = useDir ? _directorCam : _freeCam;
        for (int i = 0; i < _rimLights.Count; i++)
        {
            if (_rimLights[i] != null && activeCam != null)
            {
                try { _rimLights[i].Setup(i, activeCam, Sekai.Constants.CharacterLightConstants.CHARACTER_RIM_LIGHT_RANGE); } catch { }
            }
        }
    }

    private void EnsureGuiStyles()
    {
        if (_jpFontRegular == null)
            _jpFontRegular = Resources.Load<Font>("font/fot-rodinntlgpro-db");
        if (_jpFontBold == null)
            _jpFontBold = Resources.Load<Font>("font/fot-rodinntlgpro-eb") ?? _jpFontRegular;

        if (_solidTex == null)
        {
            _solidTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            _solidTex.SetPixel(0, 0, Color.white);
            _solidTex.Apply();
        }
        if (_hudBgTex == null)
            _hudBgTex = MakeBgTex(new Color(0.05f, 0.08f, 0.14f, 0.80f));
        if (_subBgTex == null)
            _subBgTex = MakeBgTex(new Color(0.04f, 0.07f, 0.13f, 0.84f));

        if (_boxStyle == null)
        {
            _boxStyle = new GUIStyle(GUI.skin.box);
            _boxStyle.normal.background = _hudBgTex;
            _boxStyle.padding = new RectOffset(10, 10, 8, 8);
        }
        if (_subBoxStyle == null)
        {
            _subBoxStyle = new GUIStyle(GUI.skin.box);
            _subBoxStyle.normal.background = _subBgTex;
            _subBoxStyle.padding = new RectOffset(14, 14, 10, 10);
        }
        if (_titleStyle == null)
        {
            _titleStyle = new GUIStyle(GUI.skin.label) { fontSize = 14, fontStyle = FontStyle.Bold, font = _jpFontBold };
            _titleStyle.normal.textColor = new Color(0.95f, 0.98f, 1f);
        }
        if (_labelStyle == null)
        {
            _labelStyle = new GUIStyle(GUI.skin.label) { fontSize = 12, font = _jpFontRegular };
            _labelStyle.normal.textColor = new Color(0.84f, 0.90f, 0.96f);
        }
        if (_btnStyle == null)
        {
            _btnStyle = new GUIStyle(GUI.skin.button) { fontSize = 12, font = _jpFontRegular };
        }
        if (_btnActiveStyle == null)
        {
            _btnActiveStyle = new GUIStyle(GUI.skin.button) { fontSize = 12, fontStyle = FontStyle.Bold, font = _jpFontBold };
            _btnActiveStyle.normal.textColor = new Color(0.28f, 0.95f, 0.86f);
        }
        if (_subNameStyle == null)
        {
            _subNameStyle = new GUIStyle(GUI.skin.label) { fontSize = 17, fontStyle = FontStyle.Bold, font = _jpFontBold };
            _subNameStyle.normal.textColor = new Color(0.32f, 0.95f, 0.86f);
        }
        if (_subTextStyle == null)
        {
            _subTextStyle = new GUIStyle(GUI.skin.label) { fontSize = 19, wordWrap = true, font = _jpFontRegular };
            _subTextStyle.normal.textColor = Color.white;
        }
        if (_subTextShadowStyle == null)
        {
            _subTextShadowStyle = new GUIStyle(_subTextStyle);
            _subTextShadowStyle.normal.textColor = new Color(0f, 0f, 0f, 0.85f);
        }
    }

    private static Texture2D MakeBgTex(Color col)
    {
        var t = new Texture2D(1, 1, TextureFormat.RGBA32, false);
        t.SetPixel(0, 0, col);
        t.Apply();
        return t;
    }

    private static string FormatTime(float sec)
    {
        int s = Mathf.Max(0, Mathf.FloorToInt(sec));
        return $"{s / 60:00}:{s % 60:00}";
    }

    private void OnGUI()
    {
        EnsureGuiStyles();
        _hudRects.Clear();

        // Screen fade overlay (MC ScreenFadeEvent / FadeClip with real RGBA color)
        if (_fadeColor.a > 0.01f)
        {
            Color prev = GUI.color;
            GUI.color = new Color(_fadeColor.r, _fadeColor.g, _fadeColor.b, Mathf.Clamp01(_fadeColor.a));
            GUI.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), _solidTex);
            GUI.color = prev;
        }

        // Sleek Sekai-styled talk subtitle box with dynamic height so 2-4 line dialogue is 100% visible
        if (!string.IsNullOrEmpty(_activeSerif))
        {
            bool hasSpeaker = !string.IsNullOrEmpty(_activeSpeaker);
            float sw = Mathf.Min(880f, Screen.width - 72f);
            float textW = sw - 36f;
            float calcH = _subTextStyle.CalcHeight(new GUIContent(_activeSerif), textW);
            float textH = Mathf.Max(56f, calcH + 10f);
            float headerH = hasSpeaker ? 42f : 14f;
            float sh = headerH + textH + 14f;
            float sx = (Screen.width - sw) * 0.5f;
            float bottomMargin = _showHud ? 68f : 22f;
            float sy = Mathf.Max(112f, Screen.height - bottomMargin - sh);
            Rect subRect = new Rect(sx, sy, sw, sh);
            GUI.Box(subRect, GUIContent.none, _subBoxStyle);

            // Sekai teal left accent bar + hairline under speaker name
            Color prevC = GUI.color;
            GUI.color = new Color(0.0f, 0.78f, 0.72f, 0.95f);
            GUI.DrawTexture(new Rect(sx, sy, 4f, sh), _solidTex);
            if (hasSpeaker)
            {
                GUI.color = new Color(1f, 1f, 1f, 0.25f);
                GUI.DrawTexture(new Rect(sx + 18f, sy + 35f, textW, 1.5f), _solidTex);
            }
            GUI.color = prevC;

            if (hasSpeaker)
                GUI.Label(new Rect(sx + 18f, sy + 8f, textW, 26f), _activeSpeaker, _subNameStyle);

            Rect txtRect = new Rect(sx + 18f, sy + headerH, textW, textH);
            GUI.Label(new Rect(txtRect.x + 1.5f, txtRect.y + 1.5f, txtRect.width, txtRect.height), _activeSerif, _subTextShadowStyle);
            GUI.Label(txtRect, _activeSerif, _subTextStyle);
        }

        if (!_showHud || _chapter == null) return;

        // Top-left control bar
        float topW = Mathf.Min(850f, Screen.width - 24f);
        Rect topRect = new Rect(12f, 12f, topW, 94f);
        _hudRects.Add(topRect);
        GUI.Box(topRect, GUIContent.none, _boxStyle);

        string chTag = $"[{_chapterIndex + 1}/{_cfg.chapters.Length}] {_chapter.title}";
        GUI.Label(new Rect(22, 18, topW - 24, 24), $"{_cfg.liveName}  —  {chTag}", _titleStyle);

        float x = 22f;
        float y = 46f;
        if (GUI.Button(new Rect(x, y, 76, 24), _paused ? "Play" : "Pause", _btnStyle))
        {
            _paused = !_paused;
            SyncAudioPauseState();
        }
        x += 80;
        if (GUI.Button(new Rect(x, y, 56, 24), "Prev", _btnStyle) && _chapterIndex > 0)
            _pendingChapterLoad = _chapterIndex - 1;
        x += 60;
        if (GUI.Button(new Rect(x, y, 56, 24), "Next", _btnStyle) && _chapterIndex + 1 < _cfg.chapters.Length)
            _pendingChapterLoad = _chapterIndex + 1;
        x += 60;
        if (GUI.Button(new Rect(x, y, 98, 24), _showChapterDrawer ? "Chapters ▲" : "Chapters ▼", _showChapterDrawer ? _btnActiveStyle : _btnStyle))
            _showChapterDrawer = !_showChapterDrawer;
        x += 102;
        if (GUI.Button(new Rect(x, y, 82, 24), _muted ? "Muted" : "Audio On", _muted ? _btnStyle : _btnActiveStyle))
        {
            _muted = !_muted;
            ApplyAudioVolumes();
        }
        x += 86;
        if (_directorCam != null)
        {
            if (GUI.Button(new Rect(x, y, 120, 24), _useDirectorCam ? "Cam: Stage [C]" : "Cam: Free [C]", _useDirectorCam ? _btnActiveStyle : _btnStyle))
            {
                _useDirectorCam = !_useDirectorCam;
                ApplyActiveCamera();
            }
            x += 124;
        }
        if (GUI.Button(new Rect(x, y, 108, 24), "Hide HUD [H]", _btnStyle))
            _showHud = false;

        float px = 22f;
        float py = 74f;
        string[] presetLabels = { "[1] Pit", "[2] Front", "[3] Balcony", "[4] Stage", "[5] Wing" };
        float[] presetWidths = { 66f, 76f, 88f, 76f, 72f };
        for (int i = 0; i < presetLabels.Length; i++)
        {
            float bw = presetWidths[i];
            if (GUI.Button(new Rect(px, py, bw, 22), presetLabels[i], (!_useDirectorCam && _activePreset == i) ? _btnActiveStyle : _btnStyle))
                ApplyCameraPreset(i);
            px += bw + 4f;
        }
        GUI.Label(new Rect(px + 8, py + 2, topW - (px - 12) - 16, 20), "Drag: Look  |  WASD/QE: Fly  |  Shift: Fast  |  Scroll: Zoom", _labelStyle);

        // Scrollable chapter quick-jump drawer (supports all chapters, no 12-item cap)
        if (_showChapterDrawer)
        {
            int count = _cfg.chapters.Length;
            float contentH = count * 28f + 8f;
            float dh = Mathf.Min(360f, contentH + 16f);
            Rect drawerRect = new Rect(12f, 112f, 360f, dh);
            _hudRects.Add(drawerRect);
            GUI.Box(drawerRect, GUIContent.none, _boxStyle);

            _drawerScroll = GUI.BeginScrollView(
                new Rect(18f, 118f, 348f, dh - 12f),
                _drawerScroll,
                new Rect(0f, 0f, 326f, contentH)
            );
            for (int i = 0; i < count; i++)
            {
                var ch = _cfg.chapters[i];
                string kindIcon = ch.kind == "mc" ? "MC" : (ch.kind == "connect_music" ? "CL" : "MV");
                string label = $"{i + 1}. [{kindIcon}] {ch.title}";
                if (GUI.Button(new Rect(0f, i * 28f, 324f, 25f), label, i == _chapterIndex ? _btnActiveStyle : _btnStyle))
                {
                    _showChapterDrawer = false;
                    _pendingChapterLoad = i;
                }
            }
            GUI.EndScrollView();
        }

        // Bottom timeline scrubber bar (fires SeekTo only on GUI.changed)
        float barW = Screen.width - 24f;
        Rect barRect = new Rect(12f, Screen.height - 54f, barW, 42f);
        _hudRects.Add(barRect);
        GUI.Box(barRect, GUIContent.none, _boxStyle);

        GUI.Label(new Rect(22, Screen.height - 44f, 116, 22), $"{FormatTime(_time)} / {FormatTime(_duration)}", _titleStyle);
        float sliderX = 140f;
        float sliderW = Mathf.Max(120f, barW - 152f);
        GUI.changed = false;
        float newT = GUI.HorizontalSlider(new Rect(sliderX, Screen.height - 39f, sliderW, 20f), _time, 0f, Mathf.Max(0.1f, _duration));
        if (GUI.changed && Mathf.Abs(newT - _time) > 0.08f)
            SeekTo(newT);
    }

    private bool IsMouseOverHud()
    {
        Vector2 guiPos = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
        for (int i = 0; i < _hudRects.Count; i++)
        {
            if (_hudRects[i].Contains(guiPos))
                return true;
        }
        return false;
    }
}
