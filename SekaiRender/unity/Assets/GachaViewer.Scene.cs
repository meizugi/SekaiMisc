using System;
using System.Collections.Generic;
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

public partial class GachaViewer
{
    private struct SavedClipTiming
    {
        public double start;
        public double duration;
        public double blendIn;
        public double blendOut;
    }

    private TimelineAsset _pristineTimelineAsset;
    private readonly Dictionary<TimelineClip, SavedClipTiming> _pristineClips = new Dictionary<TimelineClip, SavedClipTiming>();
    private readonly Dictionary<Marker, double> _pristineMarkers = new Dictionary<Marker, double>();

    private void SnapshotOrRestoreTimelineAsset(TimelineAsset ta)
    {
        if (ta == null) return;
        // LoopBehaviour.OnTrigger() mutates TimelineClip.start/duration/markers directly on the shared TimelineAsset
        // and LoopBehaviour.Reset() skips restoring when Application.isPlaying == true!
        // Snapshot the pristine timings on first load and restore them before every SpawnAndPlay.
        if (_pristineTimelineAsset != ta)
        {
            _pristineTimelineAsset = ta;
            _pristineClips.Clear();
            _pristineMarkers.Clear();
            foreach (var tr in ta.GetOutputTracks())
            {
                if (tr == null) continue;
                foreach (var c in tr.GetClips())
                {
                    if (c == null || _pristineClips.ContainsKey(c)) continue;
                    _pristineClips[c] = new SavedClipTiming
                    {
                        start = c.start,
                        duration = c.duration,
                        blendIn = c.blendInDuration,
                        blendOut = c.blendOutDuration,
                    };
                }
                foreach (var im in tr.GetMarkers())
                {
                    if (im is Marker mk && !_pristineMarkers.ContainsKey(mk))
                        _pristineMarkers[mk] = mk.time;
                }
            }
            return;
        }

        foreach (var kv in _pristineClips)
        {
            if (kv.Key == null) continue;
            kv.Key.start = kv.Value.start;
            kv.Key.duration = kv.Value.duration;
            kv.Key.blendInDuration = kv.Value.blendIn;
            kv.Key.blendOutDuration = kv.Value.blendOut;
        }
        foreach (var kv in _pristineMarkers)
        {
            if (kv.Key == null) continue;
            kv.Key.time = kv.Value;
        }
    }

    private void InitRuntimeBundles(string[] bundleFiles)
    {
        LoadDesktopShaders();
        _usingRuntimeBundles = true;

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
        if (_waitTimeline != null)
        {
            _waitTimeline.Trigger = false;
            _waitTimeline.TriggerInvokedOffesetTime = 0.0;
        }

        SnapshotOrRestoreTimelineAsset(_director.playableAsset as TimelineAsset);

        _chara = _instance.GetComponentInChildren<CharacterModel>(true);
        var dirLight = _instance.GetComponentInChildren<SekaiDirectionalLight>(true);
        if (_chara != null)
        {
            try
            {
                _chara.Setup(21, new CharacterSetupSignals(false), 1.58f, dirLight != null ? new CharacterLightData(dirLight) : null, null);
                _chara.SetupHairShadow(true);
                try { _chara.SetupShadowController(); } catch { }
                try { _chara.CalmDownSpringBone(); } catch { }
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
            {
                smr.forceMatrixRecalculationPerRender = true;
                smr.shadowCastingMode = global::UnityEngine.Rendering.ShadowCastingMode.Off;
                smr.receiveShadows = false;
            }
        }

        _mainCam = _instance.GetComponentInChildren<Camera>(true);
        _meshFlare = null;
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
                camData.requiresDepthTexture = true;
                camData.antialiasingQuality = global::UnityEngine.Rendering.Universal.AntialiasingQuality.High;
            }
            try
            {
                if (_mainCam.gameObject.GetComponent<Sekai.Rendering.Components.EnablePostEffectToCameraDecoration>() == null)
                    _mainCam.gameObject.AddComponent<Sekai.Rendering.Components.EnablePostEffectToCameraDecoration>();
            }
            catch { }

            _mainCam.targetTexture = overrideTarget;
            try { _mainCam.cullingMask = LayerID.GetGachaMainCameraLayerMask(); }
            catch { _mainCam.cullingMask = ~0; }

            _postEffect = _mainCam.GetComponentInChildren<PostEffectV2>(true);
            if (_postEffect != null)
            {
                var paramField = typeof(PostEffectV2).GetField("parameterTransform", BindingFlags.Instance | BindingFlags.NonPublic);
                if (paramField != null)
                    _fovParamTransform = paramField.GetValue(_postEffect) as Transform;
                if (_postEffectLateUpdateMethod == null)
                    _postEffectLateUpdateMethod = typeof(PostEffectV2).GetMethod("LateUpdate", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (_applySekaiDofMethod == null)
                    _applySekaiDofMethod = typeof(PostEffectV2).GetMethod("ApplySekaiDoF", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                try
                {
                    _postEffect.Setup(default, RenderingQuality.High);
                    _postEffect.Reset();
                    _postEffect.SetAntiAliasing(global::UnityEngine.Rendering.Universal.AntialiasingMode.SubpixelMorphologicalAntiAliasing);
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
                MeshFlareParaTexData texData = null;
                foreach (var kv in _bundleAssetIndex)
                {
                    if (kv.Key.Contains("mesh_flare_para/textures/9200") && kv.Value != null)
                    {
                        texData = kv.Value.LoadAsset<MeshFlareParaTexData>(kv.Key);
                        if (texData != null) break;
                    }
                }
                if (texData != null && texData.Texture2Ds != null && texData.Texture2Ds.Length > 0)
                {
                    try
                    {
                        flare.gameObject.SetActive(true);
                        flare.enabled = true;
                        flare.Setup(_mainCam, texData.Texture2Ds);
                        flare.gameObject.layer = LayerID.MainCamera;
                        foreach (Transform child in flare.GetComponentsInChildren<Transform>(true))
                            child.gameObject.layer = LayerID.MainCamera;
                        _meshFlare = flare;
                        if (_meshFlareUpdateMethod == null)
                            _meshFlareUpdateMethod = typeof(MeshFlareParaController).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                        bindings["MeshFlareParaTrack"] = flare;
                        Debug.Log($"[GachaViewer] MeshFlarePara ready (9200): textures={texData.Texture2Ds.Length}");
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning($"[GachaViewer] MeshFlarePara.Setup warning: {ex.Message}");
                        flare.enabled = false;
                        flare.gameObject.SetActive(false);
                    }
                }
                else
                {
                    flare.enabled = false;
                    flare.gameObject.SetActive(false);
                }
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
}
