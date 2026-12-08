using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using CP.Timeline;
using Sekai;
using Sekai.Core;
using Sekai.Core.Graphics;
using Sekai.Live;
using Sekai.Rendering;
using Sekai.Scripts.Live.Common;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Rendering.Universal;
using UnityEngine.Timeline;
using UTJ;
using Debug = UnityEngine.Debug;

/// <summary>
/// Project SEKAI 3D gacha pull viewer and offline MP4 renderer with synced audio, mute, and pause.
/// Works in three modes:
///   1. Standalone SekaiRender Player via SEKAI_MV_CONFIG JSON (loads Win64 retargeted bundles dynamically).
///   2. Unity Editor interactive Play Mode (keyboard + on-screen HUD for Pause, Mute, Trigger, Rarity).
///   3. Unity Editor headless CLI via SEKAI_RENDER_* env vars (tools/render_gacha.py).
/// </summary>
[DefaultExecutionOrder(-500)]
public class GachaViewer : MonoBehaviour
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
    public bool enableDof = false;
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

    // Runtime bundle state (for standalone SekaiRenderPlayer.exe)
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
    private CharacterModel _chara;
    private SekaiCharacterHair _charaHair;
    private SpringManager[] _springManagers;
    private MethodInfo _charaUpdateMethod;

    // Audio playback (interactive Live mode + FFmpeg muxing in Render mode)
    private string _audioWavPath;
    private AudioClip _audioClip;
    private AudioSource _audioSrc;
    private bool _audioSyncedPostTap;

    private bool _paused;
    private bool _triggered;
    private bool _isQuitting;
    private string _status = "Ready";

    private bool _recording;
    private bool _frameEvaluated;
    private GameObject _renderHookGo;
    private RenderTexture _recordRT;
    private Texture2D _readTex;
    private Process _ffmpeg;
    private Stream _ffmpegIn;
    private BlockingCollection<byte[]> _ffmpegQueue;
    private Thread _ffmpegWriterThread;
    private volatile Exception _ffmpegWriteError;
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

    private void InitRuntimeBundles(string[] bundleFiles)
    {
        LoadDesktopShaders();
        _usingRuntimeBundles = true;

        // Pass 1: shader/* bundles first so material PPtr<Shader> references resolve their real names
        var shaderFiles = new List<string>();
        var otherFiles = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawPath in bundleFiles)
        {
            if (string.IsNullOrEmpty(rawPath) || !File.Exists(rawPath)) continue;
            string full = Path.GetFullPath(rawPath);
            if (!seenPaths.Add(full)) continue;
            if (full.Replace('\\', '/').ToLowerInvariant().Contains("/shader/")) shaderFiles.Add(full);
            else otherFiles.Add(full);
        }

        var nonShaderBundles = new List<AssetBundle>();
        foreach (string f in shaderFiles)
        {
            try
            {
                var ab = AssetBundle.LoadFromFile(f);
                if (ab == null) continue;
                _loadedBundles.Add(ab);
                foreach (string name in ab.GetAllAssetNames())
                    if (!string.IsNullOrEmpty(name)) _bundleAssetIndex[name.ToLowerInvariant()] = ab;
            }
            catch (Exception ex) { Debug.LogWarning($"[GachaViewer] Shader bundle load failed ({f}): {ex.Message}"); }
        }
        foreach (string f in otherFiles)
        {
            try
            {
                var ab = AssetBundle.LoadFromFile(f);
                if (ab == null) continue;
                _loadedBundles.Add(ab);
                nonShaderBundles.Add(ab);
                foreach (string name in ab.GetAllAssetNames())
                    if (!string.IsNullOrEmpty(name)) _bundleAssetIndex[name.ToLowerInvariant()] = ab;
            }
            catch (Exception ex) { Debug.LogWarning($"[GachaViewer] Bundle load failed ({f}): {ex.Message}"); }
        }

        // Rebind container materials across non-shader bundles
        int rebound = 0;
        var unmatchedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ab in nonShaderBundles)
        {
            Material[] mats = null;
            try { mats = ab.LoadAllAssets<Material>(); } catch { }
            if (mats == null) continue;
            foreach (var mat in mats)
                if (RebindMaterialShader(mat, unmatchedNames)) rebound++;
        }

        mainTimelinePrefab = LoadBundleAsset<GameObject>(GachaAssetRoot + "main/maintimeline.prefab") ?? mainTimelinePrefab;
        orbR2Prefab = LoadBundleAsset<GameObject>(GachaAssetRoot + "effect/prefabs/eff_9200_gatya_r02.prefab") ?? orbR2Prefab;
        orbR3Prefab = LoadBundleAsset<GameObject>(GachaAssetRoot + "effect/prefabs/eff_9200_gatya_r03.prefab") ?? orbR3Prefab;
        orbR4Prefab = LoadBundleAsset<GameObject>(GachaAssetRoot + "effect/prefabs/eff_9200_gatya_r04.prefab") ?? orbR4Prefab;

        hansyaR2Prefab = LoadBundleAsset<GameObject>(GachaAssetRoot + "effect/prefabs/eff_9200_hansya_gosen_r02.prefab") ?? hansyaR2Prefab;
        hansyaR3Prefab = LoadBundleAsset<GameObject>(GachaAssetRoot + "effect/prefabs/eff_9200_hansya_gosen_r03.prefab") ?? hansyaR3Prefab;
        hansyaR4Prefab = LoadBundleAsset<GameObject>(GachaAssetRoot + "effect/prefabs/eff_9200_hansya_gosen_r04.prefab") ?? hansyaR4Prefab;
        hansyaR3ToR4Prefab = LoadBundleAsset<GameObject>(GachaAssetRoot + "effect/prefabs/eff_9200_hansya_gosen_r03_r04.prefab") ?? hansyaR3ToR4Prefab;

        lightR2Clip = LoadBundleAsset<AnimationClip>(GachaAssetRoot + "timeline/light/gatya_light_9100.anim") ?? lightR2Clip;
        lightR3Clip = LoadBundleAsset<AnimationClip>(GachaAssetRoot + "timeline/light/gatya_light_9100_g.anim") ?? lightR3Clip;
        lightR4Clip = LoadBundleAsset<AnimationClip>(GachaAssetRoot + "timeline/light/gatya_light_9100_p.anim") ?? lightR4Clip;
        lightR3ToR4Clip = LoadBundleAsset<AnimationClip>(GachaAssetRoot + "timeline/light/gatya_light_9100_g_p.anim") ?? lightR3ToR4Clip;

        stageTex01 = LoadBundleAsset<Texture>(GachaAssetRoot + "model/stage/sourceimages/stage_tex_01.png") ?? stageTex01;
        stageTex02 = LoadBundleAsset<Texture>(GachaAssetRoot + "model/stage/sourceimages/stage_tex_02.png") ?? stageTex02;

        // Also rebind anonymous dependency materials embedded inside ALL prefabs in non-shader bundles
        int prefabRebound = 0;
        foreach (var ab in nonShaderBundles)
        {
            GameObject[] gos = null;
            try { gos = ab.LoadAllAssets<GameObject>(); } catch { }
            if (gos == null) continue;
            foreach (var pf in gos)
                prefabRebound += RebindMaterialsInHierarchy(pf, unmatchedNames);
        }

        Debug.Log($"[GachaViewer] BUNDLES loaded={_loadedBundles.Count}, indexed={_bundleAssetIndex.Count}, desktopShaders={_desktopShaders.Count}, matsRebound={rebound}+prefab={prefabRebound}, unmatched={unmatchedNames.Count}, mainTimeline={(mainTimelinePrefab != null ? "OK" : "MISSING")}");
        if (unmatchedNames.Count > 0)
            Debug.LogWarning("[GachaViewer] Unmatched shaders: " + string.Join(", ", unmatchedNames));
    }

    private void LoadDesktopShaders()
    {
        _desktopShaders.Clear();
        // Use reflection so this script compiles both with and without SekaiShaderRegistry.cs
        var regObj = Resources.Load("SekaiShaderRegistry");
        if (regObj != null)
        {
            var f = regObj.GetType().GetField("shaders", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (f != null && f.GetValue(regObj) is Shader[] arr)
            {
                foreach (var sh in arr)
                {
                    if (sh != null && !string.IsNullOrEmpty(sh.name) && !_desktopShaders.ContainsKey(sh.name))
                        _desktopShaders[sh.name] = sh;
                }
            }
        }
        if (_desktopShaders.Count == 0)
        {
            foreach (string sub in new[] { "tutorial/shader", "ondemand/shader", "shaders", "shader" })
            {
                foreach (var sh in Resources.LoadAll<Shader>(sub))
                {
                    if (sh != null && !string.IsNullOrEmpty(sh.name) && !_desktopShaders.ContainsKey(sh.name))
                        _desktopShaders[sh.name] = sh;
                }
            }
        }
    }

    private bool RebindMaterialShader(Material mat, HashSet<string> unmatchedNames = null)
    {
        if (mat == null || mat.shader == null) return false;
        string sn = mat.shader.name;
        if (string.IsNullOrEmpty(sn) || sn == "Hidden/InternalErrorShader")
        {
            unmatchedNames?.Add(sn ?? "NULL");
            return false;
        }
        if (!_desktopShaders.TryGetValue(sn, out var target) || target == null)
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

    private int RebindMaterialsInHierarchy(GameObject rootObj, HashSet<string> unmatchedNames = null)
    {
        if (rootObj == null) return 0;
        int count = 0;
        foreach (var r in rootObj.GetComponentsInChildren<Renderer>(true))
        {
            if (r == null) continue;
            var mats = r.sharedMaterials;
            if (mats != null)
            {
                for (int i = 0; i < mats.Length; i++)
                    if (RebindMaterialShader(mats[i], unmatchedNames)) count++;
            }
            if (r is ParticleSystemRenderer psr && psr.trailMaterial != null)
            {
                if (RebindMaterialShader(psr.trailMaterial, unmatchedNames)) count++;
            }
        }
        return count;
    }

    private T LoadBundleAsset<T>(string assetPath) where T : UnityEngine.Object
    {
        if (string.IsNullOrEmpty(assetPath)) return null;
        string key = assetPath.ToLowerInvariant();
        if (_bundleAssetIndex.TryGetValue(key, out var ab) && ab != null)
        {
            var asset = ab.LoadAsset<T>(key);
            if (asset != null) return asset;
        }
        // Fallback suffix match
        string suffix = Path.GetFileName(key);
        foreach (var kv in _bundleAssetIndex)
        {
            if (kv.Key.EndsWith("/" + suffix, StringComparison.OrdinalIgnoreCase))
            {
                var asset = kv.Value.LoadAsset<T>(kv.Key);
                if (asset != null) return asset;
            }
        }
        return null;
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
        foreach (var ab in _loadedBundles)
        {
            try { ab?.Unload(false); } catch { }
        }
        _loadedBundles.Clear();
    }

    private void Cleanup()
    {
        if (_audioSrc != null)
        {
            try { _audioSrc.Stop(); } catch { }
        }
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

    private void StopRecordingResources()
    {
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
            Debug.LogError("[GachaViewer] FFmpeg pipe write failed: " + _ffmpegWriteError.Message);
        }
        try { _ffmpegIn?.Flush(); _ffmpegIn?.Close(); } catch { }
        _ffmpegIn = null;
        if (_ffmpeg != null)
        {
            try
            {
                if (!_ffmpeg.WaitForExit(60000)) _ffmpeg.Kill();
                Debug.Log($"[GachaViewer] ffmpeg exit code = {_ffmpeg.ExitCode}");
            }
            catch { }
            _ffmpeg.Dispose();
            _ffmpeg = null;
        }
        if (_recordRT != null)
        {
            if (_mainCam != null && _mainCam.targetTexture == _recordRT) _mainCam.targetTexture = null;
            _recordRT.Release();
            Destroy(_recordRT);
            _recordRT = null;
        }
        if (_readTex != null)
        {
            Destroy(_readTex);
            _readTex = null;
        }
        if (_renderHookGo != null)
        {
            Destroy(_renderHookGo);
            _renderHookGo = null;
        }
        Time.captureFramerate = 0;
        _frameEvaluated = false;
        _recording = false;
    }

    private void BeginRecording(string outputMp4, int width, int height, int fps, int crf)
    {
        try
        {
            BeginRecordingInternal(outputMp4, width, height, fps, crf);
        }
        catch (Exception ex)
        {
            Debug.LogError("[GachaViewer] BeginRecording FAILED: " + ex);
            StopRecordingResources();
            ExitApp(3);
        }
    }

    private void BeginRecordingInternal(string outputMp4, int width, int height, int fps, int crf)
    {
        _recordOutMp4 = Path.GetFullPath(outputMp4);
        string outDir = Path.GetDirectoryName(_recordOutMp4);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        _recordedFrames = 0;
        _elapsedSimTime = 0.0;

        string ffmpegExe = FindFfmpeg();
        if (string.IsNullOrEmpty(ffmpegExe))
        {
            Debug.LogError("[GachaViewer] ffmpeg not found! Install ffmpeg and add it to PATH or set FFMPEG_PATH.");
            ExitApp(2);
            return;
        }

        Time.captureFramerate = fps;
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = -1;
        Application.runInBackground = true;
        _recordRT = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32);
        _recordRT.antiAliasing = 1;
        _recordRT.Create();
        _readTex = new Texture2D(width, height, TextureFormat.RGB24, false);

        SpawnAndPlay(currentMode, _recordRT);
        RenderSettings.skybox = null;
        if (_mainCam != null)
        {
            _mainCam.aspect = (float)width / height;
            _mainCam.clearFlags = CameraClearFlags.SolidColor;
            _mainCam.backgroundColor = Color.black;
        }
        if (_director != null)
        {
            var ta = _director.playableAsset as TimelineAsset;
            if (ta != null)
            {
                var lt = ta.GetOutputTracks().Where(t => t != null).FirstOrDefault(t => t.name == "Loop Track");
                if (lt != null) lt.muted = true;
            }
            _director.timeUpdateMode = DirectorUpdateMode.Manual;
            _director.RebuildGraph();
            _director.time = 0.0;
            _director.Evaluate();
            _triggered = true;
        }

        double rawDur = (_director != null && _director.duration > 1.0) ? _director.duration : 19.3667;
        double targetDuration = Math.Min(rawDur - 0.06, GachaEndHoldSec);
        _totalRecordFrames = Math.Max(1, (int)Math.Ceiling(targetDuration * fps));

        bool muxAudio = !muteAudio && !string.IsNullOrEmpty(_audioWavPath) && File.Exists(_audioWavPath);
        string ffArgs = muxAudio
            ? string.Format(
                CultureInfo.InvariantCulture,
                "-y -f rawvideo -pix_fmt rgb24 -s {0}x{1} -r {2} -i - -i \"{3}\" -vf vflip -map 0:v:0 -map 1:a:0 -c:v libx264 -preset fast -crf {4} -pix_fmt yuv420p -c:a aac -b:a 192k -movflags +faststart -shortest \"{5}\"",
                width, height, fps, _audioWavPath, crf, _recordOutMp4
            )
            : string.Format(
                CultureInfo.InvariantCulture,
                "-y -f rawvideo -pix_fmt rgb24 -s {0}x{1} -r {2} -i - -vf vflip -c:v libx264 -preset fast -crf {3} -pix_fmt yuv420p -movflags +faststart \"{4}\"",
                width, height, fps, crf, _recordOutMp4
            );

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegExe,
            Arguments = ffArgs,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        _ffmpeg = Process.Start(psi);
        _ffmpeg.ErrorDataReceived += (s, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data) && e.Data.IndexOf("Error", StringComparison.OrdinalIgnoreCase) >= 0)
                Debug.LogError("[ffmpeg] " + e.Data);
        };
        _ffmpeg.BeginErrorReadLine();
        _ffmpegIn = _ffmpeg.StandardInput.BaseStream;
        _ffmpegWriteError = null;
        _ffmpegQueue = new BlockingCollection<byte[]>(8);
        _ffmpegWriterThread = new Thread(FfmpegWriterLoop)
        {
            IsBackground = true,
            Name = "GachaFfmpegWriter",
        };
        _ffmpegWriterThread.Start();
        _frameEvaluated = false;
        _renderHookGo = new GameObject("GachaRenderEndHook");
        _renderHookGo.AddComponent<GachaRenderEndHook>().Owner = this;
        _recording = true;

        Debug.Log($"[MvViewer] SETUP Starting Gacha FFmpeg ({width}x{height} @ {fps}fps, {_totalRecordFrames} frames, audio={muxAudio}): {_recordOutMp4}");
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

            // Evaluate the PlayableDirector in Update() so LiveEffectBehaviour's separate PlayableGraphs,
            // background ParticleSystems, and PostEffectV2 all advance in-phase before LateUpdate capture.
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
            // Ignore clicks inside the top-left HUD box
            if (!Input.GetMouseButtonDown(0) || !showHud || !IsMouseOverHud())
                TriggerLoop();
        }

        if (_director != null && !_paused)
        {
            double rawDur = _director.duration > 1.0 ? _director.duration : 19.3667;
            double endHold = Math.Min(rawDur - 0.06, GachaEndHoldSec);
            if (_triggered && _director.time >= endHold)
            {
                _director.time = endHold;
                _director.Evaluate();
                _director.Pause();
                _paused = true;
                if (_audioSrc != null && _audioSrc.isPlaying) _audioSrc.Stop();
                _status = "Complete (Press R to Replay)";
                return;
            }

            float t = (float)_director.time;
            Shader.SetGlobalFloat("_PerformanceElapsedTime", t);
            try { Shader.SetGlobalFloat(ShaderPropertyID.PERFORMANCE_ELAPSED_TIME_ID, t); } catch { }

            if (!enableDof && _postEffect != null)
            {
                _postEffect.SetFocalLength(0f);
                Shader.SetGlobalVector(ShaderPropertyID.CoCParams, Vector4.zero);
            }

            SyncLiveAudio(t);
        }
    }

    private bool IsMouseOverHud()
    {
        Vector3 mp = Input.mousePosition;
        float yTop = Screen.height - mp.y;
        return mp.x >= 10f && mp.x <= 400f && yTop >= 10f && yTop <= 215f;
    }

    private void SyncLiveAudio(float timelineTime)
    {
        if (_audioSrc == null || _audioClip == null) return;
        _audioSrc.mute = muteAudio;

        if (!_triggered)
        {
            // Loop the first 2.95s waiting BGM cleanly until the user triggers the pull
            if (!_audioSrc.isPlaying)
            {
                _audioSrc.time = Mathf.Clamp(timelineTime, 0f, Math.Min(2.9f, _audioClip.length - 0.1f));
                _audioSrc.Play();
            }
            else if (_audioSrc.time >= 2.92f)
            {
                _audioSrc.time = 0f;
            }
            return;
        }

        if (!_audioSyncedPostTap && timelineTime >= 2.95f)
        {
            _audioSyncedPostTap = true;
            _audioSrc.time = Mathf.Clamp(timelineTime, 0f, _audioClip.length - 0.05f);
            if (!_audioSrc.isPlaying) _audioSrc.Play();
        }
        else if (_audioSyncedPostTap && _audioSrc.isPlaying && timelineTime < _audioClip.length - 0.1f)
        {
            if (Mathf.Abs(_audioSrc.time - timelineTime) > 0.25f)
                _audioSrc.time = Mathf.Clamp(timelineTime, 0f, _audioClip.length - 0.05f);
        }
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

    internal void OnLateRenderCapture()
    {
        if (!_recording || !_frameEvaluated) return;
        _frameEvaluated = false;

        try { _charaUpdateMethod?.Invoke(_chara, null); } catch { }
        try { _charaHair?.OnUpdate(); } catch { }

        if (!enableDof && _postEffect != null)
        {
            _postEffect.SetFocalLength(0f);
            Shader.SetGlobalVector(ShaderPropertyID.CoCParams, Vector4.zero);
        }

        if (_mainCam != null)
        {
            if (_fovParamTransform != null)
            {
                float rawFov = _fovParamTransform.localPosition.z * 100f;
                if (rawFov > 1f && rawFov < 179f)
                    _mainCam.fieldOfView = SekaiCameraAspect.CalculateVerticalFov(rawFov);
            }
            _mainCam.targetTexture = _recordRT;
            _mainCam.aspect = (float)_recordWidth / _recordHeight;
            _mainCam.Render();
        }

        RenderTexture prev = RenderTexture.active;
        RenderTexture.active = _recordRT;
        _readTex.ReadPixels(new Rect(0, 0, _recordWidth, _recordHeight), 0, 0, false);
        RenderTexture.active = prev;

        byte[] raw = _readTex.GetRawTextureData();
        if (_ffmpegWriteError != null)
        {
            StopRecordingResources();
            ExitApp(3);
            return;
        }
        if (_ffmpegQueue != null)
            _ffmpegQueue.Add(raw);
        else
            _ffmpegIn.Write(raw, 0, raw.Length);

        _recordedFrames++;
        _elapsedSimTime = _recordedFrames / (double)_recordFps;
        double rawDurRec = (_director != null && _director.duration > 1.0) ? _director.duration : 19.3667;
        double targetDuration = Math.Min(rawDurRec - 0.06, GachaEndHoldSec);
        if (_recordedFrames % Math.Max(1, _recordFps / 2) == 0 || _recordedFrames >= _totalRecordFrames)
            Debug.Log($"[MvViewer] PROGRESS {_recordedFrames}/{_totalRecordFrames} ({_elapsedSimTime:F2}s/{targetDuration:F2}s)");

        bool finished = (_elapsedSimTime >= targetDuration) || (_recordedFrames >= _recordFps * 25);
        if (finished)
        {
            StopRecordingResources();
            Debug.Log($"[GachaViewer] RENDER_COMPLETE frames={_recordedFrames} out={_recordOutMp4}");
            ExitApp(0);
        }
    }

    private void StepSpringManagers(int steps)
    {
        if (_springManagers == null) return;
        for (int s = 0; s < steps; s++)
        {
            foreach (var sm in _springManagers)
            {
                if (sm != null)
                {
                    try { sm.UpdateDynamics(); } catch { }
                }
            }
        }
    }

    private void TogglePause()
    {
        if (_director == null) return;
        double rawDur = _director.duration > 1.0 ? _director.duration : 19.3667;
        double endHold = Math.Min(rawDur - 0.06, GachaEndHoldSec);
        if (_triggered && _director.time >= endHold - 0.02)
        {
            SpawnAndPlay(currentMode);
            return;
        }
        _paused = !_paused;
        if (_paused)
        {
            _director.Pause();
            if (_audioSrc != null && _audioSrc.isPlaying) _audioSrc.Pause();
        }
        else
        {
            _director.Resume();
            if (_audioSrc != null) _audioSrc.UnPause();
        }
        _status = _paused ? "Paused" : "Playing";
    }

    private void ToggleMute()
    {
        muteAudio = !muteAudio;
        if (_audioSrc != null) _audioSrc.mute = muteAudio;
    }

    private void TriggerLoop()
    {
        if (_waitTimeline != null && !_triggered)
        {
            _waitTimeline.Trigger = true;
            _triggered = true;
            _audioSyncedPostTap = false;
            _status = "Triggered";
        }
    }

    private void PrepareAudioForLive(RarityMode mode)
    {
        // Pick matching gacha_{normal,rainbow}.wav sibling automatically when switching modes in Live
        string wavPath = _audioWavPath;
        if (!string.IsNullOrEmpty(wavPath))
        {
            string dir = Path.GetDirectoryName(wavPath);
            string wantName = (mode == RarityMode.Rainbow4Star || mode == RarityMode.Flip3To4Star) ? "gacha_rainbow.wav" : "gacha_normal.wav";
            string alt = !string.IsNullOrEmpty(dir) ? Path.Combine(dir, wantName) : wantName;
            if (File.Exists(alt)) wavPath = alt;
        }
        if (string.IsNullOrEmpty(wavPath) || !File.Exists(wavPath))
            return;

        if (_audioClip != null)
        {
            Destroy(_audioClip);
            _audioClip = null;
        }
        _audioClip = LoadPcm16Wav(wavPath);
        if (_audioClip == null) return;

        if (_audioSrc == null)
        {
            _audioSrc = gameObject.GetComponent<AudioSource>() ?? gameObject.AddComponent<AudioSource>();
            _audioSrc.playOnAwake = false;
            _audioSrc.spatialBlend = 0f;
            _audioSrc.loop = false;
        }
        _audioSrc.clip = _audioClip;
        _audioSrc.mute = muteAudio;
        _audioSrc.time = 0f;
        _audioSrc.Play();
    }

    private static AudioClip LoadPcm16Wav(string path)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length < 44 || bytes[0] != 'R' || bytes[1] != 'I' || bytes[2] != 'F' || bytes[3] != 'F')
                return null;
            int channels = 2;
            int sampleRate = 44100;
            int bitsPerSample = 16;
            int dataOffset = -1;
            int dataSize = 0;

            int pos = 12;
            while (pos + 8 <= bytes.Length)
            {
                string id = System.Text.Encoding.ASCII.GetString(bytes, pos, 4);
                int chunkSize = BitConverter.ToInt32(bytes, pos + 4);
                pos += 8;
                if (id == "fmt " && pos + 16 <= bytes.Length)
                {
                    channels = BitConverter.ToInt16(bytes, pos + 2);
                    sampleRate = BitConverter.ToInt32(bytes, pos + 4);
                    bitsPerSample = BitConverter.ToInt16(bytes, pos + 14);
                }
                else if (id == "data")
                {
                    dataOffset = pos;
                    dataSize = Math.Min(chunkSize, bytes.Length - pos);
                    break;
                }
                pos += chunkSize + (chunkSize & 1);
            }
            if (dataOffset < 0 || bitsPerSample != 16 || channels < 1) return null;

            int totalSamples = dataSize / 2;
            int frames = totalSamples / channels;
            float[] samples = new float[totalSamples];
            for (int i = 0; i < totalSamples; i++)
                samples[i] = BitConverter.ToInt16(bytes, dataOffset + i * 2) / 32768f;

            var clip = AudioClip.Create(Path.GetFileNameWithoutExtension(path), frames, channels, sampleRate, false);
            clip.SetData(samples, 0);
            return clip;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[GachaViewer] WAV load failed ({path}): {ex.Message}");
            return null;
        }
    }

    public void SpawnAndPlay(RarityMode mode, RenderTexture overrideTarget = null)
    {
        Cleanup();
        currentMode = mode;
        _paused = false;
        _triggered = false;
        _audioSyncedPostTap = false;

        if (mainTimelinePrefab == null)
        {
            _status = "Missing mainTimelinePrefab!";
            Debug.LogError("[GachaViewer] mainTimelinePrefab is null");
            return;
        }

        _instance = Instantiate(mainTimelinePrefab, Vector3.zero, Quaternion.identity);
        _instance.name = "MainTimeline_Instance";

        var timelineTransform = _instance.transform.Find("Timeline");
        if (timelineTransform == null)
        {
            _status = "Timeline child not found!";
            return;
        }

        _director = timelineTransform.GetComponent<PlayableDirector>();
        _director.playOnAwake = false;
        _director.Stop();
        _director.extrapolationMode = DirectorWrapMode.Hold;

        var effectMgr = _director.gameObject.GetComponent<LiveEffectTimelineManager>();
        if (effectMgr == null) effectMgr = _director.gameObject.AddComponent<LiveEffectTimelineManager>();
        try { effectMgr.Setup(false, -1); } catch (Exception e) { Debug.LogWarning($"[GachaViewer] LiveEffectTimelineManager.Setup: {e.Message}"); }

        _waitTimeline = _director.GetComponent<LoopWaitTimeline>();
        if (_waitTimeline != null) _waitTimeline.Trigger = false;

        _chara = _instance.GetComponentInChildren<CharacterModel>(true);
        var dirLight = _instance.GetComponentInChildren<SekaiDirectionalLight>(true);
        if (_chara != null)
        {
            try
            {
                _chara.Setup(21, new CharacterSetupSignals(false), 1.58f, dirLight != null ? new CharacterLightData(dirLight) : null, null);
                _chara.SetupHairShadow(true);
                _charaHair = _chara.GetComponentInChildren<SekaiCharacterHair>(true);
                _springManagers = _chara.GetComponentsInChildren<SpringManager>(true);
                if (_springManagers != null)
                {
                    foreach (var sm in _springManagers)
                    {
                        if (sm != null)
                        {
                            sm.automaticUpdates = false;
                            if (!enableSpringBones) sm.enabled = false;
                        }
                    }
                }
                if (_charaUpdateMethod == null)
                    _charaUpdateMethod = typeof(CharacterModel).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[GachaViewer] CharacterModel.Setup: {e}");
            }
        }

        foreach (var smr in _instance.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (smr != null)
                smr.forceMatrixRecalculationPerRender = true;
        }

        _mainCam = _instance.GetComponentInChildren<Camera>(true);
        var bindings = new Dictionary<string, UnityEngine.Object>();
        if (_mainCam != null)
        {
            if (overrideTarget == null && _mainCam.GetComponent<AudioListener>() == null)
                _mainCam.gameObject.AddComponent<AudioListener>();

            var camData = _mainCam.GetUniversalAdditionalCameraData();
            if (camData != null)
            {
                camData.SetRenderer(5);
                camData.renderPostProcessing = false;
            }
            _mainCam.targetTexture = overrideTarget;
            try { _mainCam.cullingMask = LayerID.GetGachaMainCameraLayerMask(); }
            catch { _mainCam.cullingMask = ~0; }

            _postEffect = _mainCam.GetComponentInChildren<PostEffectV2>(true);
            if (_postEffect != null)
            {
                var paramField = typeof(PostEffectV2).GetField("parameterTransform", BindingFlags.Instance | BindingFlags.NonPublic);
                if (paramField != null)
                    _fovParamTransform = paramField.GetValue(_postEffect) as Transform;
                try
                {
                    _postEffect.Setup(default, RenderingQuality.High);
                    _postEffect.enabled = true;
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[GachaViewer] PostEffectV2.Setup: {e.Message}");
                }
                foreach (var tn in PostEffectTrackNames)
                    bindings[tn] = _postEffect;
            }

            var flare = _mainCam.GetComponentInChildren<MeshFlareParaController>(true);
            if (flare != null)
            {
                flare.enabled = false;
                flare.gameObject.SetActive(false);
            }
        }

        var gatyaRoot = _instance.transform.Find("gatya/root");
        if (gatyaRoot != null)
        {
            int count = tenPull ? ItemSlotPaths.Length : 1;
            for (int i = 0; i < ItemSlotPaths.Length; i++)
            {
                var slot = gatyaRoot.Find(ItemSlotPaths[i]);
                if (slot == null) continue;
                for (int c = slot.childCount - 1; c >= 0; c--)
                    Destroy(slot.GetChild(c).gameObject);

                if (i >= count) continue;
                GameObject orbPrefab = PickOrbPrefab(mode, i, count);
                if (orbPrefab != null)
                {
                    var orb = Instantiate(orbPrefab, slot);
                    orb.name = orbPrefab.name;
                    orb.transform.localPosition = Vector3.zero;
                    orb.transform.localRotation = Quaternion.identity;
                    orb.transform.localScale = Vector3.one;
                }
            }
        }

        if (_usingRuntimeBundles)
            RebindMaterialsInHierarchy(_instance);

        var timelineAsset = _director.playableAsset as TimelineAsset;
        var outputTracks = timelineAsset != null ? timelineAsset.GetOutputTracks().Where(t => t != null).ToList() : new List<TrackAsset>();

        var loopTrack = outputTracks.FirstOrDefault(t => t.name == "Loop Track");
        if (loopTrack != null) loopTrack.muted = false;

        string omoiName;
        Texture skyTex;
        GameObject hansyaPrefab;
        AnimationClip lightClip;
        switch (mode)
        {
            case RarityMode.Blue2Star:
                omoiName = "eff_9200_omoi_r02";
                skyTex = stageTex01;
                hansyaPrefab = hansyaR2Prefab;
                lightClip = lightR2Clip;
                break;
            case RarityMode.Gold3Star:
                omoiName = "eff_9200_omoi_r03";
                skyTex = stageTex01;
                hansyaPrefab = hansyaR3Prefab;
                lightClip = lightR3Clip;
                break;
            case RarityMode.Flip3To4Star:
                omoiName = "eff_9200_omoi_r03";
                skyTex = stageTex01;
                hansyaPrefab = hansyaR3ToR4Prefab;
                lightClip = lightR3ToR4Clip;
                break;
            default:
                omoiName = "eff_9200_omoi_r04";
                skyTex = stageTex02;
                hansyaPrefab = hansyaR4Prefab;
                lightClip = lightR4Clip;
                break;
        }

        var effectRoot = _instance.transform.Find("Effect");
        if (effectRoot != null)
        {
            foreach (Transform child in effectRoot)
                child.gameObject.SetActive(false);
            var omoiObj = effectRoot.Find(omoiName);
            if (omoiObj != null)
            {
                bindings["OmoiEffect"] = omoiObj.gameObject;
                bindings["OmoiAnimation"] = omoiObj.gameObject;
            }
        }

        var skySphere = _instance.transform.Find("Stage/stage/stage_9200/Root/stage_9200/pSphere1");
        if (skySphere != null && skyTex != null)
        {
            var r = skySphere.GetComponent<Renderer>();
            if (r != null && r.sharedMaterial != null)
                r.sharedMaterial.SetTexture("_MainTex", skyTex);
        }

        var hansyaTrack = outputTracks.FirstOrDefault(t => t.name == "eff_9200_hansya_gosen_r02");
        if (hansyaTrack != null && hansyaPrefab != null)
        {
            var clip = hansyaTrack.GetClips().FirstOrDefault(c => c.displayName == "eff_9200_hansya_gosen_r02");
            if (clip?.asset is LiveEffectClip lec)
                lec.template.prefab = hansyaPrefab;
        }

        var lightTrack = outputTracks.FirstOrDefault(t => t.name == "Light");
        if (lightTrack != null && lightClip != null)
        {
            var clip = lightTrack.GetClips().FirstOrDefault(c => c.displayName == "gatya_light");
            if (clip?.asset is AnimationPlayableAsset apa)
                apa.clip = lightClip;
        }

        if (timelineAsset != null)
        {
            foreach (var output in timelineAsset.outputs)
            {
                if (bindings.TryGetValue(output.streamName, out var obj) && obj != null)
                    _director.SetGenericBinding(output.sourceObject, obj);
            }
        }

        _director.time = 0.0;
        if (overrideTarget == null)
        {
            _director.Play();
            PrepareAudioForLive(mode);
        }

        _status = $"Playing {mode} ({(tenPull ? "10-pull" : "1-pull")})";
    }

    private GameObject PickOrbPrefab(RarityMode mode, int slotIndex, int totalCount)
    {
        if (customSlotRarities != null && slotIndex < customSlotRarities.Length && customSlotRarities[slotIndex] >= 2)
            return GetOrbByRarity(customSlotRarities[slotIndex]);

        if (totalCount == 1)
        {
            if (mode == RarityMode.Blue2Star) return orbR2Prefab;
            if (mode == RarityMode.Gold3Star) return orbR3Prefab;
            return orbR4Prefab;
        }

        if (slotIndex == 0 && (mode == RarityMode.Rainbow4Star || mode == RarityMode.Flip3To4Star))
            return orbR4Prefab;
        if (slotIndex == 5 && mode != RarityMode.Blue2Star)
            return orbR3Prefab;
        return orbR2Prefab;
    }

    private GameObject GetOrbByRarity(int rarity)
    {
        if (rarity >= 4) return orbR4Prefab;
        if (rarity == 3) return orbR3Prefab;
        return orbR2Prefab;
    }

    private void OnGUI()
    {
        if (!showHud || _recording) return;
        GUILayout.BeginArea(new Rect(14, 14, 380, 200), GUI.skin.box);
        GUILayout.Label($"SekaiRender — Gacha | {_status}");
        if (_director != null)
            GUILayout.Label($"Time: {_director.time:F2}s / {_director.duration:F2}s   |   Audio: {(muteAudio ? "Muted" : "On")}");
        GUILayout.BeginHorizontal();
        if (GUILayout.Button(_paused ? "Resume (Space)" : "Pause (Space)", GUILayout.Height(24))) TogglePause();
        if (GUILayout.Button(muteAudio ? "Unmute (M)" : "Mute (M)", GUILayout.Height(24))) ToggleMute();
        if (GUILayout.Button("Trigger (Enter)", GUILayout.Height(24))) TriggerLoop();
        if (GUILayout.Button("Replay (R)", GUILayout.Height(24))) SpawnAndPlay(currentMode);
        GUILayout.EndHorizontal();
        GUILayout.Label("[1] 2* Blue  [2] 3* Gold  [3] 4* Rainbow  [4] 3*->4* Flip");
        GUILayout.Label("[T] 1/10-pull  [H] Hide HUD");
        GUILayout.EndArea();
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

    private string FindFfmpeg()
    {
        if (!string.IsNullOrEmpty(_ffmpegOverridePath) && File.Exists(_ffmpegOverridePath))
            return _ffmpegOverridePath;

        string env = Environment.GetEnvironmentVariable("FFMPEG_PATH");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        string exeName = Application.platform == RuntimePlatform.WindowsEditor || Application.platform == RuntimePlatform.WindowsPlayer
            ? "ffmpeg.exe"
            : "ffmpeg";

        foreach (string dir in pathEnv.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            string cand = Path.Combine(dir.Trim(), exeName);
            if (File.Exists(cand)) return cand;
        }
        return null;
    }
}
