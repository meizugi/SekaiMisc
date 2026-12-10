using System;
using System.Collections.Generic;
using System.IO;
using Sekai;
using Sekai.Constants;
using Sekai.Core;
using Sekai.Core.Graphics;
using Sekai.Core.Live;
using Sekai.Core.Rendering;
using Sekai.Core.Setup3DUtility;
using Sekai.Live;
using Sekai.Live.Model;
using Sekai.Rendering;
using Sekai.Scripts.Live.Common;
using UnityEngine;
using UnityEngine.Rendering;
using UTJ;

public partial class VirtualLiveViewer
{
    private readonly List<SpringManager> _springManagers = new List<SpringManager>();
    private readonly List<SekaiCharacterHair> _hairs = new List<SekaiCharacterHair>();
    private readonly List<GameObject> _spawnedStageObjects = new List<GameObject>();
    private readonly List<Material> _clonedMaterials = new List<Material>();
    private GameObject _mainStageObj;
    private GameObject _musicExtensionObj;
    private readonly List<GameObject> _stageDecoObjs = new List<GameObject>();
    private readonly List<MusicItemModel> _musicItems = new List<MusicItemModel>();
    private readonly List<CopyTransform> _copyTransforms = new List<CopyTransform>();

    private CharacterLightData _charLightData;
    private SekaiGlobalSettings _sekaiGlobalSettings;
    private SekaiAmbientLight _ambientLight;
    private SekaiDirectionalLight _dirLight;
    private SekaiGlobalSpotLight _spotLight;
    private SekaiGlobalCharacterShadowLight _shadowLight;
    private SekaiFlareLight _flareLight;
    private readonly List<SekaiCharacterRimLight> _rimLights = new List<SekaiCharacterRimLight>();
    private readonly List<SekaiCharacterAmbientLight> _charAmbientLights = new List<SekaiCharacterAmbientLight>();
    private readonly List<RenderStagePointLight> _stagePointLights = new List<RenderStagePointLight>();
    private RenderStageAmbientLight _renderStageAmbientLight;
    private RenderGlobalSettings _renderGlobalSettings;
    private readonly List<RenderCharacterAmbientLight> _renderCharAmbientLights = new List<RenderCharacterAmbientLight>();

    private void LoadDesktopShaders()
    {
        _desktopShaders.Clear();
        var reg = Resources.Load<SekaiShaderRegistry>("SekaiShaderRegistry");
        if (reg != null && reg.shaders != null)
        {
            for (int i = 0; i < reg.shaders.Length; i++)
            {
                var sh = reg.shaders[i];
                if (sh != null && sh.isSupported && !string.IsNullOrEmpty(sh.name))
                    _desktopShaders[sh.name] = sh;
            }
        }
        Debug.Log($"[VirtualLiveViewer] Desktop shader registry: {_desktopShaders.Count} shaders.");
    }

    private void LoadAllBundles(string[] coreFiles, string[] allFiles)
    {
        var ordered = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddRange(string[] arr)
        {
            if (arr == null) return;
            for (int i = 0; i < arr.Length; i++)
            {
                string f = arr[i];
                if (string.IsNullOrEmpty(f)) continue;
                string norm = Path.GetFullPath(f);
                if (File.Exists(norm) && seen.Add(norm))
                    ordered.Add(norm);
            }
        }

        AddRange(coreFiles);
        AddRange(allFiles);

        int loaded = 0;
        foreach (string path in ordered)
        {
            if (_loadedBundles.ContainsKey(path)) continue;
            AssetBundle ab = null;
            try
            {
                ab = AssetBundle.LoadFromFile(path);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[VirtualLiveViewer] Failed loading bundle '{path}': {ex.Message}");
                continue;
            }
            if (ab == null) continue;
            _loadedBundles[path] = ab;
            loaded++;

            string[] names = ab.GetAllAssetNames();
            for (int i = 0; i < names.Length; i++)
            {
                string exact = names[i];
                string key = exact.Replace('\\', '/').ToLowerInvariant();
                if (!_assetIndex.ContainsKey(key))
                    _assetIndex[key] = new BundleAssetEntry { bundle = ab, exactName = exact };
            }
        }

        foreach (var kv in _loadedBundles)
        {
            if (kv.Key.Replace('\\', '/').ToLowerInvariant().Contains("/shader/")) continue;
            RebindBundleMaterials(kv.Value);
        }

        if (!_waterEyeLoaded)
        {
            try
            {
                var table = LoadAsset<WaterEyePresetTable>($"{OnDemandRoot}live_pv/model/character_settings/water_eye_preset/watereyepresettable.asset");
                if (table != null)
                {
                    WaterEyePresetSettings.Setup(table);
                    _waterEyeLoaded = true;
                }
            }
            catch { }
        }

        Debug.Log($"[VirtualLiveViewer] Loaded {loaded} AssetBundles ({_assetIndex.Count} indexed assets).");
    }

    private AssetBundle GetLoadedBundle(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        string norm = Path.GetFullPath(path);
        return _loadedBundles.TryGetValue(norm, out var ab) ? ab : null;
    }

    private void RebindBundleMaterials(AssetBundle ab)
    {
        if (ab == null) return;
        try
        {
            var mats = ab.LoadAllAssets<Material>();
            for (int i = 0; i < mats.Length; i++)
                RebindMaterial(mats[i]);
        }
        catch { }
    }

    private void RebindMaterial(Material mat)
    {
        if (mat == null || mat.shader == null) return;
        string shName = mat.shader.name;
        if (string.IsNullOrEmpty(shName)) return;

        Shader target = null;
        // Connect Live (streaming_live) stages use Sekai/SekaiRP/* shaders whose custom SRP Pass
        // LightMode tags are skipped by URP SekaiRendererLive (rendering pure black). Remap them to
        // matching URP Sekai/Live/* shaders that share _MainTex and _Color!
        if (shName.StartsWith("Sekai/SekaiRP/", StringComparison.OrdinalIgnoreCase))
        {
            string rpTargetName;
            if (shName.IndexOf("Particle", StringComparison.OrdinalIgnoreCase) >= 0)
                rpTargetName = "Universal Render Pipeline/Particles/Unlit";
            else if (shName.IndexOf("Spotlight", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     shName.IndexOf("Flare", StringComparison.OrdinalIgnoreCase) >= 0)
                rpTargetName = "Sekai/Live/Default/Add";
            else if (shName.IndexOf("Transparent", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     shName.IndexOf("Keepout", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     shName.IndexOf("Billboard", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     shName.IndexOf("Monitor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     shName.IndexOf("Movie/", StringComparison.OrdinalIgnoreCase) >= 0)
                rpTargetName = "Sekai/Live/Default/Transparent";
            else if (shName.IndexOf("Neon", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     shName.IndexOf("Emissive", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     shName.IndexOf("Unlit", StringComparison.OrdinalIgnoreCase) >= 0)
                rpTargetName = "Sekai/Live/Default/Texture";
            else
                rpTargetName = "Sekai/Live/Stage/Texture";

            if (!_desktopShaders.TryGetValue(rpTargetName, out target) || target == null || !target.isSupported)
                _desktopShaders.TryGetValue("Sekai/Live/Default/Texture", out target);
        }
        else if (_desktopShaders.TryGetValue(shName, out var desktopSh) && desktopSh != null && desktopSh.isSupported)
            target = desktopSh;
        else
        {
            var found = Shader.Find(shName);
            if (found != null && found.isSupported && found != mat.shader)
                target = found;
        }

        if (target == null && !mat.shader.isSupported)
        {
            if (shName.IndexOf("Particle", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (!_desktopShaders.TryGetValue("Universal Render Pipeline/Particles/Unlit", out target))
                    _desktopShaders.TryGetValue("Particles/Standard Unlit", out target);
            }
        }

        if (target == null || target == mat.shader) return;

        // Preserve shader keywords and custom renderQueue (matching MvViewer.Bundles.cs)
        string[] keywords = mat.shaderKeywords;
        int oldDefaultQ = mat.shader.renderQueue;
        int oldQ = mat.renderQueue;
        bool hasCustomQ = (oldQ != oldDefaultQ);

        mat.shader = target;
        if (keywords != null && keywords.Length > 0)
            mat.shaderKeywords = keywords;
        if (hasCustomQ)
            mat.renderQueue = oldQ;
    }

    private void RebindAllLoadedMaterials()
    {
        int rebound = 0;
        var allMats = Resources.FindObjectsOfTypeAll<Material>();
        for (int i = 0; i < allMats.Length; i++)
        {
            var m = allMats[i];
            if (m == null || m.shader == null) continue;
            if (!m.shader.isSupported || _desktopShaders.TryGetValue(m.shader.name, out var dsh) && dsh != null && dsh != m.shader && dsh.isSupported)
            {
                var before = m.shader;
                RebindMaterial(m);
                if (m.shader != before) rebound++;
            }
        }
        if (rebound > 0)
            Debug.Log($"[VirtualLiveViewer] Rebound {rebound} runtime/embedded materials to desktop shaders.");
    }

    private void CloneCharacterMaterials(GameObject rootObj, HashSet<Material> alreadyCloned)
    {
        if (rootObj == null) return;
        var rends = rootObj.GetComponentsInChildren<Renderer>(true);
        for (int r = 0; r < rends.Length; r++)
        {
            var mats = rends[r].sharedMaterials;
            if (mats == null || mats.Length == 0) continue;
            bool changed = false;
            var cloned = new Material[mats.Length];
            for (int i = 0; i < mats.Length; i++)
            {
                var m = mats[i];
                if (m != null && !alreadyCloned.Contains(m))
                {
                    var inst = Instantiate(m);
                    cloned[i] = inst;
                    alreadyCloned.Add(inst);
                    _clonedMaterials.Add(inst);
                    changed = true;
                }
                else
                {
                    cloned[i] = m;
                }
            }
            if (changed) rends[r].sharedMaterials = cloned;
        }
    }

    private void RebindObjectMaterials(GameObject root)
    {
        if (root == null) return;
        var rends = root.GetComponentsInChildren<Renderer>(true);
        for (int i = 0; i < rends.Length; i++)
        {
            var mats = rends[i].sharedMaterials;
            for (int m = 0; m < mats.Length; m++)
                RebindMaterial(mats[m]);
        }
    }

    private static void SetLayerRecursive(GameObject root, int layer)
    {
        if (root == null) return;
        root.layer = layer;
        var tr = root.transform;
        for (int i = 0; i < tr.childCount; i++)
            SetLayerRecursive(tr.GetChild(i).gameObject, layer);
    }

    private T LoadAsset<T>(string assetPath) where T : UnityEngine.Object
    {
        string key = assetPath.Replace('\\', '/').ToLowerInvariant();
        if (_assetIndex.TryGetValue(key, out var entry) && entry.bundle != null)
            return entry.bundle.LoadAsset<T>(entry.exactName);
        return null;
    }

    private T FindFirstAssetInFolder<T>(string folderPath) where T : UnityEngine.Object
    {
        string prefix = folderPath.Replace('\\', '/').TrimEnd('/').ToLowerInvariant() + "/";
        foreach (var kv in _assetIndex)
        {
            if (!kv.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var obj = kv.Value.bundle.LoadAsset<T>(kv.Value.exactName);
            if (obj != null) return obj;
        }
        return null;
    }

    private Dictionary<string, Texture2D> LoadStageOverrideTextures(string bundlePath, string folderRel)
    {
        var dict = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
        var ab = GetLoadedBundle(bundlePath);
        if (ab != null)
        {
            var texs = ab.LoadAllAssets<Texture2D>();
            for (int i = 0; i < texs.Length; i++)
            {
                if (texs[i] != null && !dict.ContainsKey(texs[i].name))
                    dict[texs[i].name] = texs[i];
            }
            if (dict.Count > 0) return dict;
        }
        if (!string.IsNullOrEmpty(folderRel))
        {
            string prefix = (OnDemandRoot + folderRel).Replace('\\', '/').TrimEnd('/').ToLowerInvariant() + "/";
            foreach (var kv in _assetIndex)
            {
                if (!kv.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var tex = kv.Value.bundle.LoadAsset<Texture2D>(kv.Value.exactName);
                if (tex != null && !dict.ContainsKey(tex.name))
                    dict[tex.name] = tex;
            }
        }
        return dict;
    }

    private void ApplyStageOverrideTextures(GameObject rootObj, Dictionary<string, Texture2D> overrideDict)
    {
        if (rootObj == null || overrideDict == null || overrideDict.Count == 0) return;
        string[] propNames = { "_MainTex", "_ColorTex", "_LightMapTex", "_SubTex" };
        foreach (var r in rootObj.GetComponentsInChildren<Renderer>(true))
        {
            var sharedMats = r.sharedMaterials;
            if (sharedMats == null || sharedMats.Length == 0) continue;
            bool changed = false;
            Material[] cloned = null;
            for (int m = 0; m < sharedMats.Length; m++)
            {
                var srcMat = sharedMats[m];
                if (srcMat == null) continue;
                bool matMatch = false;
                for (int p = 0; p < propNames.Length; p++)
                {
                    if (!srcMat.HasProperty(propNames[p])) continue;
                    var curTex = srcMat.GetTexture(propNames[p]) as Texture2D;
                    if (curTex != null && overrideDict.ContainsKey(curTex.name))
                    {
                        matMatch = true;
                        break;
                    }
                }
                if (!matMatch) continue;
                if (cloned == null)
                {
                    cloned = new Material[sharedMats.Length];
                    Array.Copy(sharedMats, cloned, sharedMats.Length);
                }
                var matInst = Instantiate(srcMat);
                _clonedMaterials.Add(matInst);
                for (int p = 0; p < propNames.Length; p++)
                {
                    if (!matInst.HasProperty(propNames[p])) continue;
                    var curTex = matInst.GetTexture(propNames[p]) as Texture2D;
                    if (curTex != null && overrideDict.TryGetValue(curTex.name, out var repl))
                        matInst.SetTexture(propNames[p], repl);
                }
                cloned[m] = matInst;
                changed = true;
            }
            if (changed && cloned != null)
                r.sharedMaterials = cloned;
        }
    }

    private void RegisterCopyTransforms(Transform searchRoot, Transform lookupScope)
    {
        if (searchRoot == null) return;
        foreach (var ct in searchRoot.GetComponentsInChildren<CopyTransform>(true))
        {
            if (ct == null || _copyTransforms.Contains(ct)) continue;
            try
            {
                Transform existingTarget = _copyTransformTargetField != null ? _copyTransformTargetField.GetValue(ct) as Transform : null;
                if (existingTarget == null && _copyTransformParentNameField != null)
                {
                    string nodeName = _copyTransformParentNameField.GetValue(ct) as string;
                    if (!string.IsNullOrEmpty(nodeName))
                    {
                        Transform found = FindTransformByName(lookupScope ?? searchRoot, nodeName);
                        if (found != null)
                        {
                            _copyTransformTargetField?.SetValue(ct, found);
                            _copyTransformInitField?.SetValue(ct, true);
                        }
                    }
                }
                ct.Setup();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[VirtualLiveViewer] CopyTransform setup warning ({ct.name}): {ex.Message}");
            }
            _copyTransforms.Add(ct);
        }
    }

    private static Transform FindTransformByName(Transform root, string targetName)
    {
        if (root == null || string.IsNullOrEmpty(targetName)) return null;
        foreach (var tf in root.GetComponentsInChildren<Transform>(true))
        {
            if (tf != null && string.Equals(tf.name, targetName, StringComparison.Ordinal))
                return tf;
        }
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

    private GameObject InstantiateFirstPrefabFromBundle(string bundlePath, Transform parent)
    {
        var ab = GetLoadedBundle(bundlePath);
        if (ab == null) return null;

        // Pass 0: prefer exact top-level prefab matching bundle stem (e.g. base_010_sp_live.prefab),
        // stage.prefab, or decoration.prefab BEFORE LoadAllAssets<GameObject>() returns random FBX sub-meshes!
        GameObject chosen = null;
        string stem = Path.GetFileNameWithoutExtension(bundlePath ?? "").ToLowerInvariant();
        string[] allNames = ab.GetAllAssetNames();
        if (allNames != null && allNames.Length > 0)
        {
            // Prefer /stage.prefab and /decoration.prefab BEFORE /<stem>.prefab because stages like
            // 0024, 0027, 0029 bundle virtual_live/live/stage_performance/<id>/<id>.prefab (an empty
            // gimmick/control prefab) alongside live_pv/model/stage/<id>/stage.prefab!
            string[] exactMatches = { "/stage.prefab", "/decoration.prefab", "/" + stem + ".prefab" };
            for (int e = 0; e < exactMatches.Length && chosen == null; e++)
            {
                for (int i = 0; i < allNames.Length; i++)
                {
                    string low = allNames[i].Replace('\\', '/').ToLowerInvariant();
                    if (low.Contains("/stage_performance/")) continue;
                    if (low.EndsWith(exactMatches[e], StringComparison.Ordinal))
                    {
                        chosen = ab.LoadAsset<GameObject>(allNames[i]);
                        if (chosen != null) break;
                    }
                }
            }
            if (chosen == null)
            {
                // Prefer any non-FBX top-level .prefab
                for (int i = 0; i < allNames.Length; i++)
                {
                    string low = allNames[i].Replace('\\', '/').ToLowerInvariant();
                    if (low.EndsWith(".prefab", StringComparison.Ordinal) && !low.Contains("/fbx/") && !low.Contains("/stage_performance/") && !low.Contains("penlight") && !low.Contains("collider"))
                    {
                        chosen = ab.LoadAsset<GameObject>(allNames[i]);
                        if (chosen != null) break;
                    }
                }
            }
        }

        if (chosen == null)
        {
            var prefabs = ab.LoadAllAssets<GameObject>();
            if (prefabs == null || prefabs.Length == 0) return null;

            bool IsAuxiliary(string n) =>
                n.StartsWith("ef_", StringComparison.Ordinal) ||
                n.Contains("penlight") ||
                n.Contains("collider") ||
                n.Contains("collision") ||
                n.Contains("effect");

            // Pass 1: exact "stage" prefab
            for (int i = 0; i < prefabs.Length; i++)
            {
                string n = prefabs[i].name.ToLowerInvariant();
                if (n == "stage") { chosen = prefabs[i]; break; }
            }
            // Pass 2: prefab containing "stage" (excluding penlight/effects)
            if (chosen == null)
            {
                for (int i = 0; i < prefabs.Length; i++)
                {
                    string n = prefabs[i].name.ToLowerInvariant();
                    if (!IsAuxiliary(n) && n.Contains("stage")) { chosen = prefabs[i]; break; }
                }
            }
            // Pass 3: base/venue/hall/room/model (excluding penlight/effects)
            if (chosen == null)
            {
                for (int i = 0; i < prefabs.Length; i++)
                {
                    string n = prefabs[i].name.ToLowerInvariant();
                    if (!IsAuxiliary(n) && (n.Contains("base") || n.Contains("venue") || n.Contains("hall") || n.Contains("room") || n.Contains("model")))
                    {
                        chosen = prefabs[i];
                        break;
                    }
                }
            }
            // Pass 4: any non-auxiliary prefab, else first prefab
            if (chosen == null)
            {
                for (int i = 0; i < prefabs.Length; i++)
                {
                    if (!IsAuxiliary(prefabs[i].name.ToLowerInvariant())) { chosen = prefabs[i]; break; }
                }
            }
            if (chosen == null) chosen = prefabs[0];
        }

        var inst = Instantiate(chosen, parent, false);
        inst.SetActive(true);
        // Some stage prefabs (e.g. stage 0029) have their sole stage_029 wrapper child saved inactive by default,
        // leaving 0 active renderers in MC mode when no music timeline activates it. Activate any top-level wrapper
        // child that owns renderers if the whole instantiated stage otherwise has 0 active renderers.
        if (inst.GetComponentsInChildren<Renderer>(false).Length == 0)
        {
            for (int c = 0; c < inst.transform.childCount; c++)
            {
                var child = inst.transform.GetChild(c);
                if (child != null && !child.gameObject.activeSelf && child.GetComponentsInChildren<Renderer>(true).Length > 0)
                    child.gameObject.SetActive(true);
            }
        }
        RebindObjectMaterials(inst);
        SetLayerRecursive(inst, LayerID.LiveMV);
        return inst;
    }

    private void SetupLightingRig(Transform parent, int charCount)
    {
        _lightRoot = new GameObject("VLLights");
        _lightRoot.transform.SetParent(parent, false);
        _charAmbientLights.Clear();
        _rimLights.Clear();
        _stagePointLights.Clear();

        _sekaiGlobalSettings = null;
        try
        {
            _sekaiGlobalSettings = GraphicsUtility.CreateGlobalSettings(_lightRoot.transform);
            if (_sekaiGlobalSettings != null)
            {
                _sekaiGlobalSettings.name = "SekaiGlobalSettings";
                _sekaiGlobalSettings.Quality = SekaiGlobalSettings.GraphicsQuality.High;
                try { _sekaiGlobalSettings.ResetFog(); } catch { }
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[VirtualLiveViewer] GlobalSettings warning: {ex.Message}"); }

        _dirLight = null;
        try
        {
            _dirLight = GraphicsUtility.CreateDirectionalLight(_lightRoot.transform);
            if (_dirLight != null)
            {
                _dirLight.name = "DirectionalLight";
                _dirLight.transform.localEulerAngles = CharacterLightConstants.DIRECTIONAL_LIGHT_ROTATION;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[VirtualLiveViewer] DirectionalLight warning: {ex.Message}"); }
        _charLightData = _dirLight != null ? new CharacterLightData(_dirLight) : null;

        _ambientLight = null;
        try
        {
            _ambientLight = GraphicsUtility.CreateAmbientLight(_lightRoot.transform);
            if (_ambientLight != null)
            {
                _ambientLight.name = "AmbientLight";
                // CRITICAL: neutral 1x exposure is (0.5, 0.5, 0.5, 1) — default (1,1,1) is 2x overexposed!
                _ambientLight.AmbientColor = new Color(0.5f, 0.5f, 0.5f, 1f);
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[VirtualLiveViewer] AmbientLight warning: {ex.Message}"); }

        _spotLight = null;
        try
        {
            _spotLight = GraphicsUtility.CreateGlobalSpotLight(_lightRoot.transform);
            if (_spotLight != null)
            {
                _spotLight.name = "GlobalSpotLight";
                // CRITICAL: Reset to white / huge radius and disable spotlight darkening by default
                _spotLight.Reset();
                _spotLight.SetEnabled(false);
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[VirtualLiveViewer] GlobalSpotLight warning: {ex.Message}"); }

        _shadowLight = null;
        try
        {
            _shadowLight = GraphicsUtility.CreateGlobalCharacterShadowLight(_lightRoot.transform);
            if (_shadowLight != null)
                _shadowLight.name = "SekaiGlobalCharacterShadowLight";
        }
        catch { }

        _flareLight = null;
        try
        {
            _flareLight = GraphicsUtility.CreateFlareLight(_lightRoot.transform);
            if (_flareLight != null)
                _flareLight.name = "FlareLight";
        }
        catch { }

        int slots = Mathf.Max(6, charCount);
        for (int i = 0; i < slots; i++)
        {
            try
            {
                var cal = GraphicsUtility.CreateCharacterAmbientLight(i, _lightRoot.transform);
                if (cal != null)
                {
                    cal.name = TimelineTrackNames.GetCharacterAmbientLightName(i, false);
                    cal.FormationId = i;
                    cal.Color = CharacterLightConstants.CHARACTER_AMBIENT_LIGHT_COLOR;
                    cal.Intensity = 1f;
                    _charAmbientLights.Add(cal);
                }
            }
            catch { }

            try
            {
                var rim = GraphicsUtility.CreateCharacterRimLight(_lightRoot.transform);
                if (rim != null)
                {
                    rim.name = TimelineTrackNames.GetCharacterRimLightName(i, false);
                    rim.Setup(i, _freeCam, CharacterLightConstants.CHARACTER_RIM_LIGHT_RANGE);
                    rim.Color = CharacterLightConstants.CHARACTER_RIM_LIGHT_COLOR;
                    rim.transform.localEulerAngles = CharacterLightConstants.CHARACTER_RIM_LIGHT_ROTATION;
                    _rimLights.Add(rim);
                }
            }
            catch { }
        }

        for (int i = 0; i < 4; i++)
        {
            var splGo = new GameObject($"StagePointLight{i}");
            splGo.transform.SetParent(_lightRoot.transform, false);
            _stagePointLights.Add(splGo.AddComponent<RenderStagePointLight>());
        }

        // Connect Live (SekaiRenderPipeline) lighting receivers bridged to URP in UpdateTimelinePlayback
        var clAmbGo = new GameObject("ConnectStageAmbientLight");
        clAmbGo.transform.SetParent(_lightRoot.transform, false);
        _renderStageAmbientLight = clAmbGo.AddComponent<RenderStageAmbientLight>();
        _renderStageAmbientLight.AmbientColor = new Color(0.55f, 0.55f, 0.60f, 1f);
        _renderStageAmbientLight.Intensity = 1f;

        var clGlobGo = new GameObject("ConnectGlobalSettings");
        clGlobGo.transform.SetParent(_lightRoot.transform, false);
        _renderGlobalSettings = clGlobGo.AddComponent<RenderGlobalSettings>();
        _renderGlobalSettings.GlobalIntensity = 1f;
        _renderGlobalSettings.FogStart = 100f;
        _renderGlobalSettings.FogEnd = 400f;

        _renderCharAmbientLights.Clear();
        for (int i = 0; i < 10; i++)
        {
            var rcalGo = new GameObject($"ConnectCharAmbientLight{i}");
            rcalGo.transform.SetParent(_lightRoot.transform, false);
            var rcal = rcalGo.AddComponent<RenderCharacterAmbientLight>();
            rcal.FormationId = i;
            rcal.Color = Color.white;
            rcal.Intensity = 1f;
            _renderCharAmbientLights.Add(rcal);
        }

        RenderSettings.ambientMode = AmbientMode.Flat;
        RenderSettings.ambientLight = new Color(0.55f, 0.58f, 0.65f, 1f);
    }

    private void SpawnStageForChapter(VlChapterConfig ch, bool rotate180)
    {
        _stageRoot = new GameObject("StageRoot");
        _stageRoot.transform.SetParent(_chapterRoot.transform, false);
        if (rotate180)
            _stageRoot.transform.localEulerAngles = new Vector3(0f, 180f, 0f);

        var overrideTexDict = LoadStageOverrideTextures(ch.stageOverrideTextureBundle, ch.stageOverrideTextureFolder);
        if (overrideTexDict.Count > 0)
            Debug.Log($"[VirtualLiveViewer] Loaded {overrideTexDict.Count} stage override texture(s).");

        _mainStageObj = InstantiateFirstPrefabFromBundle(ch.stageBundle, _stageRoot.transform);
        if (_mainStageObj != null)
        {
            if (overrideTexDict.Count > 0)
                ApplyStageOverrideTextures(_mainStageObj, overrideTexDict);
            _spawnedStageObjects.Add(_mainStageObj);
            Debug.Log($"[VirtualLiveViewer] Spawned stage '{_mainStageObj.name}' from {Path.GetFileName(ch.stageBundle)} (rot180={rotate180})");
        }
        else
        {
            var floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
            floor.name = "FallbackStageFloor";
            floor.transform.SetParent(_stageRoot.transform, false);
            floor.transform.localScale = new Vector3(3f, 1f, 3f);
            SetLayerRecursive(floor, LayerID.LiveMV);
            _spawnedStageObjects.Add(floor);
        }

        _stageDecoObjs.Clear();
        if (ch.decorationBundles != null)
        {
            for (int i = 0; i < ch.decorationBundles.Length; i++)
            {
                var deco = InstantiateFirstPrefabFromBundle(ch.decorationBundles[i], _stageRoot.transform);
                if (deco != null)
                {
                    if (overrideTexDict.Count > 0)
                        ApplyStageOverrideTextures(deco, overrideTexDict);
                    _stageDecoObjs.Add(deco);
                    _spawnedStageObjects.Add(deco);
                    Debug.Log($"[VirtualLiveViewer] Spawned StageDecoration{i} '{deco.name}' from {Path.GetFileName(ch.decorationBundles[i])}");
                }
            }
        }

        _musicExtensionObj = null;
        if (!string.IsNullOrEmpty(ch.musicExtensionBundle))
        {
            _musicExtensionObj = InstantiateFirstPrefabFromBundle(ch.musicExtensionBundle, _stageRoot.transform);
            if (_musicExtensionObj != null)
            {
                _spawnedStageObjects.Add(_musicExtensionObj);
                Debug.Log($"[VirtualLiveViewer] Spawned MusicExtension '{_musicExtensionObj.name}' from {Path.GetFileName(ch.musicExtensionBundle)}");
            }
        }

        RegisterCopyTransforms(_stageRoot.transform, _stageRoot.transform);
    }

    private CharacterModel BuildCharacterV2(VlCharConfig c, Transform parent, int formationIdx)
    {
        string bodyFolder = $"{OnDemandRoot}live_pv/model/characterv2/body/{c.bodyName}/{c.bodyType}/";
        string facePath = $"{OnDemandRoot}live_pv/model/characterv2/face/{c.faceName}/face.prefab";

        string bodyPrefabName = c.prefabType == 1 ? "sit_body.prefab" : (c.prefabType == 2 ? "guitar_body.prefab" : "body.prefab");
        GameObject bodyPrefab = LoadAsset<GameObject>(bodyFolder + bodyPrefabName) ?? LoadAsset<GameObject>(bodyFolder + "body.prefab");
        if (bodyPrefab == null)
        {
            string prefix = bodyFolder.Replace('\\', '/').ToLowerInvariant();
            foreach (var kv in _assetIndex)
            {
                if (kv.Key.StartsWith(prefix, StringComparison.Ordinal) && kv.Key.EndsWith(".prefab", StringComparison.Ordinal))
                {
                    bodyPrefab = kv.Value.bundle.LoadAsset<GameObject>(kv.Value.exactName);
                    if (bodyPrefab != null) break;
                }
            }
        }
        GameObject facePrefab = LoadAsset<GameObject>(facePath);
        if (bodyPrefab == null || facePrefab == null)
        {
            Debug.LogWarning($"[VirtualLiveViewer] Missing prefab for char={c.characterId} body={c.bodyName} ({bodyPrefab != null}) face={c.faceName} ({facePrefab != null})");
            return null;
        }

        var partsGroup = new CharacterModelPartsGroup
        {
            AssetBundleNames = new List<string>
            {
                $"live_pv/model/characterv2/face/{c.faceName}",
                $"live_pv/model/characterv2/body/{c.bodyName}/{c.bodyType}",
            },
            Face = new CharacterModelParts { Prefab = facePrefab },
            Body = new CharacterModelParts { Prefab = bodyPrefab },
        };

        if (!string.IsNullOrEmpty(c.bodyColorBundle))
        {
            string colDir = OnDemandRoot + c.bodyColorBundle + "/";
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
        if (!string.IsNullOrEmpty(c.headName))
        {
            string headPath = $"{OnDemandRoot}live_pv/model/characterv2/head_optional/{c.headName}/optional.prefab";
            var headPrefab = LoadAsset<GameObject>(headPath);
            if (headPrefab != null)
            {
                partsGroup.Accessory = new CharacterModelParts { Prefab = headPrefab };
                string[] segs = c.headName.Split('/');
                accessoryPart = segs.Length > 0 ? segs[segs.Length - 1] : "";
                if (!string.IsNullOrEmpty(c.headColorBundle))
                {
                    string hColDir = OnDemandRoot + c.headColorBundle + "/";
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

        float heightMeters = Mathf.Max(1.0f, c.heightCm) * 0.01f;
        var faceGo = Instantiate(facePrefab, parent);
        var bodyGo = Instantiate(bodyPrefab, parent);

        var clonedSet = new HashSet<Material>();
        CloneCharacterMaterials(faceGo, clonedSet);
        CloneCharacterMaterials(bodyGo, clonedSet);

        var cm = bodyGo.AddComponent<CharacterModel>();
        ModelUtility.CreateCharacterGameObject(cm, bodyGo, faceGo, partsGroup, accessoryPart, heightMeters, combineMesh: false);
        CloneCharacterMaterials(bodyGo, clonedSet);

        var anim = bodyGo.GetComponent<Animator>();
        if (anim != null)
        {
            anim.applyRootMotion = false;
            anim.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            anim.Rebind();
            anim.Update(0f);
        }

        if (!UnityEngine.ColorUtility.TryParseHtmlString(c.skinColor, out var skin0)) skin0 = new Color(1f, 0.96f, 0.91f, 1f);
        if (!UnityEngine.ColorUtility.TryParseHtmlString(c.skinShadow1, out var skin1)) skin1 = new Color(0.95f, 0.71f, 0.80f, 1f);
        if (!UnityEngine.ColorUtility.TryParseHtmlString(c.skinShadow2, out var skin2)) skin2 = new Color(0.91f, 0.51f, 0.65f, 1f);

        cm.Setup(
            c.characterId,
            new CharacterSetupSignals(true),
            heightMeters,
            _charLightData,
            new[] { skin0, skin1, skin2 }
        );
        cm.SetupFormation(formationIdx);
        cm.SetupHairShadow(true);
        try { cm.SetupShadowController(); } catch { }
        try { cm.SetupHeelOffset(); } catch { }
        try { cm.CalmDownSpringBone(); } catch { }
        try { cm.SetupRenderQueueAndStencil(); } catch { }
        try { cm.UpdateMeshView(true); } catch { }
        if (cm.ShadowController != null && _shadowLight != null)
        {
            try { cm.ShadowController.SetTargetLight(_shadowLight.transform); } catch { }
        }

        // OpenGLCore SkinnedMeshRenderer safety flags (matching MvViewer.cs)
        foreach (var smr in cm.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (smr == null) continue;
            smr.forceMatrixRecalculationPerRender = true;
            smr.shadowCastingMode = ShadowCastingMode.Off;
            smr.receiveShadows = false;
            smr.skinnedMotionVectors = false;
        }

        RebindObjectMaterials(cm.gameObject);
        SetLayerRecursive(cm.gameObject, LayerID.LiveMV);

        foreach (var h in cm.GetComponentsInChildren<SekaiCharacterHair>(true))
            if (h != null) _hairs.Add(h);
        foreach (var sm in cm.GetComponentsInChildren<SpringManager>(true))
        {
            if (sm != null)
            {
                sm.enabled = false;
                _springManagers.Add(sm);
            }
        }

        return cm;
    }
}
