using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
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
/// Standalone Project SEKAI 3D gacha pull viewer and offline MP4 renderer.
/// Supports both interactive Unity Play Mode and headless batchmode rendering via SEKAI_RENDER_* env vars.
/// </summary>
public class GachaViewer : MonoBehaviour
{
    public enum RarityMode
    {
        Blue2Star,
        Gold3Star,
        Rainbow4Star,
        Flip3To4Star
    }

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

    private bool _paused;
    private bool _triggered;
    private string _status = "Ready";

    private bool _recording;
    private RenderTexture _recordRT;
    private Texture2D _readTex;
    private Process _ffmpeg;
    private Stream _ffmpegIn;
    private int _recordedFrames;
    private double _elapsedSimTime;
    private string _recordOutMp4;
    private int _recordWidth = 1920;
    private int _recordHeight = 1080;
    private int _recordFps = 60;
    private int _recordCrf = 18;

    private void Start()
    {
        string autoRenderPath = Environment.GetEnvironmentVariable("SEKAI_RENDER_OUT");
        if (!string.IsNullOrEmpty(autoRenderPath))
        {
            showHud = false;
            ApplyEnvOverrides();
            BeginRecording(autoRenderPath, _recordWidth, _recordHeight, _recordFps, _recordCrf);
            return;
        }

        Application.targetFrameRate = 60;
        SpawnAndPlay(currentMode);
    }

    private void ApplyEnvOverrides()
    {
        string modeEnv = (Environment.GetEnvironmentVariable("SEKAI_RENDER_MODE") ?? "").Trim().ToLowerInvariant();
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
    }

    private static int ParseEnvInt(string name, int fallback, int min, int max)
    {
        string raw = Environment.GetEnvironmentVariable(name);
        if (!string.IsNullOrEmpty(raw) && int.TryParse(raw.Trim(), out int value))
            return Mathf.Clamp(value, min, max);
        return fallback;
    }

    private void OnDestroy()
    {
        StopRecordingResources();
        Cleanup();
    }

    private void Cleanup()
    {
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
        Time.captureFramerate = 0;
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
            ExitBatch(3);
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
            ExitBatch(2);
            return;
        }

        Time.captureFramerate = fps;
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

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegExe,
            Arguments = $"-y -f rawvideo -pix_fmt rgb24 -s {width}x{height} -r {fps} -i - -vf vflip -c:v libx264 -preset medium -crf {crf} -pix_fmt yuv420p -movflags +faststart \"{_recordOutMp4}\"",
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
        _recording = true;

        Debug.Log($"[GachaViewer] Recording started -> {_recordOutMp4} ({width}x{height}@{fps} crf={crf}, mode={currentMode}, duration={(_director != null ? _director.duration : 0):F2}s)");
    }

    private void Update()
    {
        if (_recording) return;

        if (Input.GetKeyDown(KeyCode.Alpha1)) SpawnAndPlay(RarityMode.Blue2Star);
        else if (Input.GetKeyDown(KeyCode.Alpha2)) SpawnAndPlay(RarityMode.Gold3Star);
        else if (Input.GetKeyDown(KeyCode.Alpha3)) SpawnAndPlay(RarityMode.Rainbow4Star);
        else if (Input.GetKeyDown(KeyCode.Alpha4)) SpawnAndPlay(RarityMode.Flip3To4Star);
        else if (Input.GetKeyDown(KeyCode.T)) { tenPull = !tenPull; SpawnAndPlay(currentMode); }
        else if (Input.GetKeyDown(KeyCode.R)) SpawnAndPlay(currentMode);
        else if (Input.GetKeyDown(KeyCode.H)) showHud = !showHud;
        else if (Input.GetKeyDown(KeyCode.Space)) TogglePause();
        else if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter) || Input.GetMouseButtonDown(0))
            TriggerLoop();

        if (_director != null && !_paused)
        {
            float t = (float)_director.time;
            Shader.SetGlobalFloat("_PerformanceElapsedTime", t);
            try { Shader.SetGlobalFloat(ShaderPropertyID.PERFORMANCE_ELAPSED_TIME_ID, t); } catch { }
        }
    }

    private void LateUpdate()
    {
        if (!_recording) return;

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

        try { _charaUpdateMethod?.Invoke(_chara, null); } catch { }
        try { _charaHair?.OnUpdate(); } catch { }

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
        _readTex.Apply(false, false);
        RenderTexture.active = prev;

        byte[] raw = _readTex.GetRawTextureData();
        _ffmpegIn.Write(raw, 0, raw.Length);

        _recordedFrames++;
        _elapsedSimTime = _recordedFrames / (double)_recordFps;
        if (_recordedFrames % (_recordFps * 2) == 0)
            Debug.Log($"[GachaViewer] Progress frame={_recordedFrames} sim={_elapsedSimTime:F2}s");

        double targetDuration = (_director != null && _director.duration > 1.0) ? _director.duration : 19.37;
        bool finished = (_elapsedSimTime >= targetDuration) || (_recordedFrames >= _recordFps * 25);
        if (finished)
        {
            StopRecordingResources();
            Debug.Log($"[GachaViewer] RENDER_COMPLETE frames={_recordedFrames} out={_recordOutMp4}");
            ExitBatch(0);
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
        _paused = !_paused;
        if (_paused) _director.Pause();
        else _director.Resume();
        _status = _paused ? "Paused" : "Playing";
    }

    private void TriggerLoop()
    {
        if (_waitTimeline != null && !_triggered)
        {
            _waitTimeline.Trigger = true;
            _triggered = true;
            _status = "Triggered";
        }
    }

    public void SpawnAndPlay(RarityMode mode, RenderTexture overrideTarget = null)
    {
        Cleanup();
        currentMode = mode;
        _paused = false;
        _triggered = false;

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

        // Character setup (Hatsune Miku, id=21, height=1.58m; pass null skinColors to keep baked material colors)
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

        // Prevent SkinnedMeshRenderer (especially Hair vs Face) from rendering with 1-frame-stale
        // bone matrices when PlayableDirector.Evaluate() runs manually inside LateUpdate().
        foreach (var smr in _instance.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (smr != null)
                smr.forceMatrixRecalculationPerRender = true;
        }

        // Camera & URP Renderer 5 (SekaiRendererLive) + PostEffectV2
        _mainCam = _instance.GetComponentInChildren<Camera>(true);
        var bindings = new Dictionary<string, UnityEngine.Object>();
        if (_mainCam != null)
        {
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

            // Deactivate MeshFlarePara GameObject cleanly to prevent uninitialized screen-quad artifacts
            var flare = _mainCam.GetComponentInChildren<MeshFlareParaController>(true);
            if (flare != null)
            {
                flare.enabled = false;
                flare.gameObject.SetActive(false);
            }
        }

        // Populate crystal orb slots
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

        // Configure rarity outcome effects, sky texture, beam prefab, and lighting animation clip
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
            _director.Play();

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
        GUILayout.BeginArea(new Rect(14, 14, 340, 175), GUI.skin.box);
        GUILayout.Label($"Project SEKAI Gacha Viewer | {_status}");
        if (_director != null)
            GUILayout.Label($"Time: {_director.time:F2}s / {_director.duration:F2}s");
        GUILayout.Label("[1] 2* Blue  [2] 3* Gold  [3] 4* Rainbow  [4] 3*->4* Flip");
        GUILayout.Label("[Enter/Click] Trigger  [Space] Pause  [T] 1/10-pull");
        GUILayout.Label("[R] Replay  [H] Hide HUD");
        GUILayout.EndArea();
    }

    private static void ExitBatch(int code)
    {
        Environment.SetEnvironmentVariable("SEKAI_RENDER_OUT", null);
#if UNITY_EDITOR
        if (Application.isBatchMode)
            UnityEditor.EditorApplication.Exit(code);
        else
            UnityEditor.EditorApplication.isPlaying = false;
#endif
    }

    private static string FindFfmpeg()
    {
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
