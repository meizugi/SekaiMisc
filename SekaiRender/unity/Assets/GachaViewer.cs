using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using CP.Timeline;
using Sekai;
using Sekai.Core;
using Sekai.Core.Graphics;
using Sekai.Rendering;
using UnityEngine;
using UnityEngine.Playables;
using UTJ;
using Debug = UnityEngine.Debug;

/// <summary>
/// Project SEKAI 3D gacha pull viewer and offline MP4 renderer with synced audio, mute, and pause.
/// Works in three modes:
///   1. Standalone SekaiRender Player via SEKAI_MV_CONFIG JSON (loads Win64 retargeted bundles dynamically).
///   2. Unity Editor interactive Play Mode (keyboard + on-screen HUD for Pause, Mute, Trigger, Rarity).
///   3. Unity Editor headless CLI via SEKAI_RENDER_* env vars.
/// </summary>
[DefaultExecutionOrder(-500)]
public partial class GachaViewer : MonoBehaviour
{
    [DefaultExecutionOrder(20000)]
    public class GachaRenderEndHook : MonoBehaviour
    {
        public GachaViewer Owner;
        private void LateUpdate()
        {
            Owner?.OnLateRenderCapture();
        }
    }

    public enum RarityMode
    {
        Blue2Star,
        Gold3Star,
        Rainbow4Star,
        Flip3To4Star
    }

    [Serializable]
    private class GachaRunConfig
    {
        public string appMode = "gacha";
        public string mode = "live"; // "live" or "render"
        public string gachaMode = "4star";
        public int[] gachaPull;
        public string audioWavPath;
        public bool muteAudio;
        public bool enableSpringBones;
        public bool enableDof;
        public int width = 1920;
        public int height = 1080;
        public int fps = 60;
        public int crf = 18;
        public string ffmpegPath;
        public string outputMp4Path;
        public string pauseFlagPath;
        public string[] bundleFiles;
    }

    private const string GachaAssetRoot = "assets/sekai/assetbundle/resources/ondemand/live_pv/sp/gacha/";
    // FadeOut clip runs 18.3333..19.3667s; holding slightly before 19.3667 keeps the full white fade active
    // and prevents post-clip teardown from exposing Miku in an unlit black void.
    private const double GachaEndHoldSec = 19.28;

    [Header("Core Prefab")]
    public GameObject mainTimelinePrefab;

    [Header("Crystal Orb Prefabs")]
    public GameObject orbR2Prefab;
    public GameObject orbR3Prefab;
    public GameObject orbR4Prefab;

    [Header("Beam Effect Prefabs")]
    public GameObject hansyaR2Prefab;
    public GameObject hansyaR3Prefab;
    public GameObject hansyaR4Prefab;
    public GameObject hansyaR3ToR4Prefab;

    [Header("Light Animation Clips")]
    public AnimationClip lightR2Clip;
    public AnimationClip lightR3Clip;
    public AnimationClip lightR4Clip;
    public AnimationClip lightR3ToR4Clip;

    [Header("Stage Sky Textures")]
    public Texture stageTex01;
    public Texture stageTex02;

    [Header("Runtime Options")]
    public RarityMode currentMode = RarityMode.Rainbow4Star;
    public bool tenPull = true;
    public int[] customSlotRarities = { 4, 2, 2, 2, 2, 3, 2, 2, 2, 2 };
    public bool enableSpringBones = false;
    public bool enableDof = true;
    public bool muteAudio = false;
    public bool showHud = true;

    private static readonly string[] ItemSlotPaths =
    {
        "rot_10/10",
        "rot_g/rot_move/pos_rot_09/sub_rot/09",
        "rot_g/rot_move/pos_rot_08/sub_rot/08",
        "rot_g/rot_move/pos_rot_07/sub_rot/07",
        "rot_g/rot_move/pos_rot_06/sub_rot/06",
        "rot_g/rot_move/pos_rot_05/sub_rot/05",
        "rot_g/rot_move/pos_rot_04/sub_rot/04",
        "rot_g/rot_move/pos_rot_03/sub_rot/03",
        "rot_g/rot_move/pos_rot_02/sub_rot/02",
        "rot_g/rot_move/pos_rot_01/sub_rot/01",
    };

    private static readonly string[] PostEffectTrackNames =
    {
        "Sekai Dof Track", "Legacy Bloom Track", "Light Overlay Track", "Incident Light Track",
        "Saturation Track", "Saturation Blur Track", "Directional Blur Track", "Lut Track",
        "Fade Out Track", "Flare Para Track", "Solarization Track", "Vignette Track",
        "Screen Distortion Track", "Chromatic Aberration Track", "Lateral Chromatic Aberration Track",
        "Main Camera Uv Scroll Track"
    };

    // Runtime bundle state (for standalone SekaiMvPlayer.exe)
    private readonly List<AssetBundle> _loadedBundles = new List<AssetBundle>();
    private readonly Dictionary<string, AssetBundle> _bundleAssetIndex = new Dictionary<string, AssetBundle>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Shader> _desktopShaders = new Dictionary<string, Shader>(StringComparer.Ordinal);
    private bool _usingRuntimeBundles;

    private GameObject _instance;
    private PlayableDirector _director;
    private LoopWaitTimeline _waitTimeline;
    private Camera _mainCam;
    private PostEffectV2 _postEffect;
    private Transform _fovParamTransform;
    private MeshFlareParaController _meshFlare;
    private CharacterModel _chara;
    private SekaiCharacterHair _charaHair;
    private SpringManager[] _springManagers;
    private MethodInfo _charaUpdateMethod;
    private MethodInfo _postEffectLateUpdateMethod;
    private MethodInfo _applySekaiDofMethod;
    private MethodInfo _meshFlareUpdateMethod;

    // Audio playback (interactive Live mode + FFmpeg muxing in Render mode)
    private const float WaitBgmLoopStartSec = 369028f / 44100f; // 8.368s (exact gacha_3rd cue #1 loop start)
    private const float WaitBgmLoopEndSec = 1681974f / 44100f;  // 38.140s (exact gacha_3rd cue #1 loop end)
    private string _audioWavPath;
    private AudioClip _audioClip;
    private AudioSource _audioSrc;
    private AudioClip _waitAudioClip;
    private AudioSource _waitAudioSrc;
    private bool _audioSyncedPostTap;

    private bool _paused;
    private bool _triggered;
    private bool _completed;
    private bool _isQuitting;
    private string _status = "Ready";

    private bool _recording;
    private bool _frameEvaluated;
    private GameObject _renderHookGo;
    private FfmpegPipeRecorder _recorder;
    private int _recordedFrames;
    private int _totalRecordFrames;
    private double _elapsedSimTime;
    private string _recordOutMp4;
    private string _ffmpegOverridePath;
    private string _pauseFlagPath;
    private int _recordWidth = 1920;
    private int _recordHeight = 1080;
    private int _recordFps = 60;
    private int _recordCrf = 18;

    private void Start()
    {
        // Mode 1: Config-driven launch from SekaiRender (supports both Live and Render via runtime bundles)
        string cfgPath = Environment.GetEnvironmentVariable("SEKAI_MV_CONFIG");
        if (!string.IsNullOrEmpty(cfgPath) && File.Exists(cfgPath))
        {
            try
            {
                var cfg = JsonUtility.FromJson<GachaRunConfig>(File.ReadAllText(cfgPath));
                if (cfg != null && string.Equals(cfg.appMode, "gacha", StringComparison.OrdinalIgnoreCase))
                {
                    StartFromConfig(cfg);
                    return;
                }
            }
            catch (Exception ex)
            {
                Debug.LogError("[GachaViewer] Failed reading SEKAI_MV_CONFIG: " + ex);
                ExitApp(3);
                return;
            }
        }

        // Mode 2: CLI batch render via SEKAI_RENDER_* env vars
        string autoRenderPath = Environment.GetEnvironmentVariable("SEKAI_RENDER_OUT");
        if (!string.IsNullOrEmpty(autoRenderPath))
        {
            showHud = false;
            ApplyEnvOverrides();
            BeginRecording(autoRenderPath, _recordWidth, _recordHeight, _recordFps, _recordCrf);
            return;
        }

        // Mode 3: Interactive Unity Editor Play Mode
        ApplyEnvOverrides();
        Application.targetFrameRate = 60;
        SpawnAndPlay(currentMode);
    }

    private void StartFromConfig(GachaRunConfig cfg)
    {
        ApplyModeString(cfg.gachaMode);
        if (cfg.gachaPull != null && cfg.gachaPull.Length > 0)
        {
            if (cfg.gachaPull.Length == 1)
            {
                tenPull = false;
                customSlotRarities = new[] { Mathf.Clamp(cfg.gachaPull[0], 2, 4) };
            }
            else
            {
                tenPull = true;
                customSlotRarities = new int[ItemSlotPaths.Length];
                for (int i = 0; i < customSlotRarities.Length; i++)
                    customSlotRarities[i] = i < cfg.gachaPull.Length ? Mathf.Clamp(cfg.gachaPull[i], 2, 4) : 2;
            }
        }

        _audioWavPath = cfg.audioWavPath;
        muteAudio = cfg.muteAudio;
        enableSpringBones = cfg.enableSpringBones;
        enableDof = cfg.enableDof;
        _recordWidth = Mathf.Clamp(cfg.width > 0 ? cfg.width : 1920, 320, 3840);
        _recordHeight = Mathf.Clamp(cfg.height > 0 ? cfg.height : 1080, 180, 2160);
        _recordFps = Mathf.Clamp(cfg.fps > 0 ? cfg.fps : 60, 15, 60);
        _recordCrf = Mathf.Clamp(cfg.crf > 0 ? cfg.crf : 18, 12, 35);
        _ffmpegOverridePath = cfg.ffmpegPath;
        _pauseFlagPath = cfg.pauseFlagPath;

        if (cfg.bundleFiles != null && cfg.bundleFiles.Length > 0)
            InitRuntimeBundles(cfg.bundleFiles);

        bool isRender = string.Equals(cfg.mode, "render", StringComparison.OrdinalIgnoreCase);
        if (isRender)
        {
            showHud = false;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            BeginRecording(cfg.outputMp4Path, _recordWidth, _recordHeight, _recordFps, _recordCrf);
        }
        else
        {
            showHud = true;
            Application.targetFrameRate = 60;
            Time.captureFramerate = 0;
            SpawnAndPlay(currentMode);
        }
    }

    private void ApplyModeString(string raw)
    {
        string modeEnv = (raw ?? "").Trim().ToLowerInvariant();
        switch (modeEnv)
        {
            case "2":
            case "2star":
            case "r02":
            case "blue":
                currentMode = RarityMode.Blue2Star;
                break;
            case "3":
            case "3star":
            case "r03":
            case "gold":
                currentMode = RarityMode.Gold3Star;
                break;
            case "flip":
            case "3to4":
            case "r03_r04":
                currentMode = RarityMode.Flip3To4Star;
                break;
            case "4":
            case "4star":
            case "r04":
            case "rainbow":
                currentMode = RarityMode.Rainbow4Star;
                break;
        }
    }

    private void ApplyEnvOverrides()
    {
        ApplyModeString(Environment.GetEnvironmentVariable("SEKAI_RENDER_MODE"));

        string pullEnv = Environment.GetEnvironmentVariable("SEKAI_RENDER_PULL");
        if (!string.IsNullOrWhiteSpace(pullEnv))
        {
            var parsed = pullEnv
                .Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.TryParse(s.Trim(), out int v) ? Mathf.Clamp(v, 2, 4) : 2)
                .ToArray();
            if (parsed.Length == 1)
            {
                tenPull = false;
                customSlotRarities = new[] { parsed[0] };
            }
            else if (parsed.Length >= 2)
            {
                tenPull = true;
                customSlotRarities = new int[ItemSlotPaths.Length];
                for (int i = 0; i < customSlotRarities.Length; i++)
                    customSlotRarities[i] = i < parsed.Length ? parsed[i] : 2;
            }
        }

        _recordWidth = ParseEnvInt("SEKAI_RENDER_WIDTH", 1920, 320, 3840);
        _recordHeight = ParseEnvInt("SEKAI_RENDER_HEIGHT", 1080, 180, 2160);
        _recordFps = ParseEnvInt("SEKAI_RENDER_FPS", 60, 15, 60);
        _recordCrf = ParseEnvInt("SEKAI_RENDER_CRF", 18, 12, 35);

        string springEnv = Environment.GetEnvironmentVariable("SEKAI_SPRING_BONES");
        if (!string.IsNullOrEmpty(springEnv))
            enableSpringBones = springEnv == "1" || springEnv.Equals("true", StringComparison.OrdinalIgnoreCase);

        string wavEnv = Environment.GetEnvironmentVariable("SEKAI_AUDIO_WAV");
        if (!string.IsNullOrEmpty(wavEnv))
            _audioWavPath = wavEnv;

        string muteEnv = Environment.GetEnvironmentVariable("SEKAI_MUTE_AUDIO");
        if (!string.IsNullOrEmpty(muteEnv))
            muteAudio = muteEnv == "1" || muteEnv.Equals("true", StringComparison.OrdinalIgnoreCase);

        string pauseEnv = Environment.GetEnvironmentVariable("SEKAI_PAUSE_FILE");
        if (!string.IsNullOrEmpty(pauseEnv))
            _pauseFlagPath = pauseEnv;
    }

    private static int ParseEnvInt(string name, int fallback, int min, int max)
    {
        string raw = Environment.GetEnvironmentVariable(name);
        if (!string.IsNullOrEmpty(raw) && int.TryParse(raw.Trim(), out int value))
            return Mathf.Clamp(value, min, max);
        return fallback;
    }

    private void Update()
    {
        if (_recording)
        {
            _frameEvaluated = false;
            if (!string.IsNullOrEmpty(_pauseFlagPath) && File.Exists(_pauseFlagPath))
                return;

            double t = _elapsedSimTime;
            Shader.SetGlobalFloat("_PerformanceElapsedTime", (float)t);
            try { Shader.SetGlobalFloat(ShaderPropertyID.PERFORMANCE_ELAPSED_TIME_ID, (float)t); } catch { }

            if (_director != null)
            {
                if (enableSpringBones && _recordedFrames > 0 && _recordFps < 60)
                {
                    _director.time = t - (0.5 / _recordFps);
                    _director.Evaluate();
                    StepSpringManagers(1);
                }
                _director.time = t;
                _director.Evaluate();
                if (enableSpringBones)
                    StepSpringManagers(1);
            }
            _frameEvaluated = true;
            return;
        }

        if (Input.GetKeyDown(KeyCode.Alpha1)) SpawnAndPlay(RarityMode.Blue2Star);
        else if (Input.GetKeyDown(KeyCode.Alpha2)) SpawnAndPlay(RarityMode.Gold3Star);
        else if (Input.GetKeyDown(KeyCode.Alpha3)) SpawnAndPlay(RarityMode.Rainbow4Star);
        else if (Input.GetKeyDown(KeyCode.Alpha4)) SpawnAndPlay(RarityMode.Flip3To4Star);
        else if (Input.GetKeyDown(KeyCode.T)) { tenPull = !tenPull; SpawnAndPlay(currentMode); }
        else if (Input.GetKeyDown(KeyCode.R)) SpawnAndPlay(currentMode);
        else if (Input.GetKeyDown(KeyCode.H)) showHud = !showHud;
        else if (Input.GetKeyDown(KeyCode.M)) ToggleMute();
        else if (Input.GetKeyDown(KeyCode.Space)) TogglePause();
        else if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter) || Input.GetMouseButtonDown(0))
        {
            if (!Input.GetMouseButtonDown(0) || !showHud || !IsMouseOverHud())
                TriggerLoop();
        }

        if (_director != null && !_paused)
        {
            double rawDur = _director.duration > 1.0 ? _director.duration : 19.3667;
            double endHold = Math.Min(rawDur - 0.06, GachaEndHoldSec);
            double effectiveTime = GetEffectiveTimelineTime();
            if (_triggered && effectiveTime >= endHold)
            {
                double offset = _waitTimeline != null ? _waitTimeline.TriggerInvokedOffesetTime : 0.0;
                _director.time = Math.Max(0.0, endHold - offset);
                _director.Evaluate();
                _director.Pause();
                _paused = true;
                _completed = true;
                // _director.Pause() invokes FadeOutMixerBehaviour.DisablePostEffect -> SetFadeOut(0.5f),
                // so restore full whiteout (1.0f) to match the official in-game transition cleanly.
                if (_postEffect != null)
                    _postEffect.SetFadeOut(1.0f);
                if (_audioSrc != null && _audioSrc.isPlaying) _audioSrc.Stop();
                if (_waitAudioSrc != null && _waitAudioSrc.isPlaying) _waitAudioSrc.Stop();
                _status = "Complete (Press R or Space to Replay)";
                return;
            }

            float t = (float)effectiveTime;
            Shader.SetGlobalFloat("_PerformanceElapsedTime", t);
            try { Shader.SetGlobalFloat(ShaderPropertyID.PERFORMANCE_ELAPSED_TIME_ID, t); } catch { }

            if (!enableDof && _postEffect != null)
            {
                _postEffect.SetFocalLength(0f);
                Shader.SetGlobalVector(ShaderPropertyID.CoCParams, Vector4.zero);
            }

            SyncLiveAudio(t);
        }
        else if (_completed && _postEffect != null)
        {
            _postEffect.SetFadeOut(1.0f);
        }
    }

    private void LateUpdate()
    {
        if (_director == null || _isQuitting || _recording) return;
        if (_charaHair != null && _charaHair.gameObject.activeInHierarchy)
        {
            try { _charaHair.OnUpdate(); } catch { }
        }
        if (enableSpringBones && !_paused && !_completed)
        {
            StepSpringManagers(1);
        }
    }

    private double GetEffectiveTimelineTime()
    {
        if (_director == null) return 0.0;
        double offset = (_triggered && _waitTimeline != null) ? _waitTimeline.TriggerInvokedOffesetTime : 0.0;
        return _director.time + offset;
    }

    private void OnApplicationQuit()
    {
        _isQuitting = true;
    }

    private void OnDestroy()
    {
        StopRecordingResources();
        if (_isQuitting) return;
        Cleanup();
        if (_audioClip != null)
        {
            Destroy(_audioClip);
            _audioClip = null;
        }
        if (_waitAudioClip != null)
        {
            Destroy(_waitAudioClip);
            _waitAudioClip = null;
        }
        foreach (var ab in _loadedBundles)
        {
            try { ab?.Unload(false); } catch { }
        }
        _loadedBundles.Clear();
    }

    private void Cleanup()
    {
        if (_director != null)
        {
            try { _director.Stop(); } catch { }
        }
        if (_audioSrc != null)
        {
            try { _audioSrc.Stop(); } catch { }
        }
        if (_waitAudioSrc != null)
        {
            try { _waitAudioSrc.Stop(); } catch { }
        }
        _completed = false;
        if (_instance != null)
        {
            Destroy(_instance);
            _instance = null;
        }
        _director = null;
        _waitTimeline = null;
        _mainCam = null;
        _postEffect = null;
        _fovParamTransform = null;
        _chara = null;
        _charaHair = null;
        _springManagers = null;
    }

    private void ExitApp(int code)
    {
        _isQuitting = true;
        Environment.SetEnvironmentVariable("SEKAI_RENDER_OUT", null);
#if UNITY_EDITOR
        if (Application.isBatchMode)
            UnityEditor.EditorApplication.Exit(code);
        else
            UnityEditor.EditorApplication.isPlaying = false;
#else
        Application.Quit(code);
#endif
    }
}
