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
using UnityEditor;

public partial class CostumeViewer
{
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

}
