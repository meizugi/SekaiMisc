using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Sekai;
using Sekai.Core;
using Sekai.Core.Graphics;
using Sekai.Core.Live;
using Sekai.Core.Rendering;
using Sekai.Core.Setup3DUtility;
using Sekai.Live;
using Sekai.Live.Model;
using Sekai.Rendering;
using Sekai.Scripts.Live.Common;
using Sekai.Timeline.Common;
using TMPro;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Timeline;
using UTJ;
using Debug = UnityEngine.Debug;

#if UNITY_EDITOR
using UnityEditor;
#endif


public partial class MvViewer
{
    // =========================================================================
    // Runtime AssetBundle Loader & Desktop Shader Rebinding
    // =========================================================================
    private void InitRuntimeBundles()
    {
        CleanupRuntimeBundles();
        if (_cfg.bundleFiles == null || _cfg.bundleFiles.Length == 0)
        {
            _useRuntimeBundles = false;
            return;
        }

        _useRuntimeBundles = true;
        LoadDesktopShaders();

        // Pass 1: shader/* bundles first so material PPtr<Shader> references resolve their real names
        var shaderFiles = new List<string>();
        var otherFiles = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _cfg.bundleFiles.Length; i++)
        {
            string p = _cfg.bundleFiles[i];
            if (string.IsNullOrEmpty(p) || !File.Exists(p)) continue;
            string full = Path.GetFullPath(p);
            if (!seenPaths.Add(full)) continue;
            string norm = full.Replace('\\', '/').ToLowerInvariant();
            if (norm.Contains("/shader/")) shaderFiles.Add(full);
            else otherFiles.Add(full);
        }

        var nonShaderBundles = new List<AssetBundle>();
        foreach (string f in shaderFiles)
        {
            var ab = AssetBundle.LoadFromFile(f);
            if (ab != null)
            {
                _loadedBundles.Add(ab);
                IndexBundleAssets(ab);
            }
            else
            {
                Debug.LogWarning($"[MvViewer] Failed to load shader bundle: {f}");
            }
        }
        foreach (string f in otherFiles)
        {
            var ab = AssetBundle.LoadFromFile(f);
            if (ab != null)
            {
                _loadedBundles.Add(ab);
                nonShaderBundles.Add(ab);
                IndexBundleAssets(ab);
            }
            else
            {
                Debug.LogWarning($"[MvViewer] Failed to load bundle: {f}");
            }
        }

        int rebound = 0;
        int unmatched = 0;
        var unmatchedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ab in nonShaderBundles)
        {
            try
            {
                var mats = ab.LoadAllAssets<Material>();
                for (int i = 0; i < mats.Length; i++)
                {
                    if (RebindMaterialShader(mats[i], unmatchedNames)) rebound++;
                    else if (mats[i] != null && mats[i].shader != null && !mats[i].shader.isSupported) unmatched++;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MvViewer] Material rebind warning: {ex.Message}");
            }
        }

        var dofSh = Shader.Find("Hidden/Sekai/V2/SekaiDepthOfField");
        Debug.Log($"[MvViewer] BUNDLES loaded={_loadedBundles.Count}, indexedAssets={_bundleAssetIndex.Count}, desktopShaders={_desktopShaders.Count}, matsRebound={rebound}, matsUnmatched={unmatched}, dofShaderSupported={(dofSh != null && dofSh.isSupported)}, enableDof={_cfg.enableDof}");
        if (unmatchedNames.Count > 0)
            Debug.LogWarning("[MvViewer] Unmatched shaders: " + string.Join(", ", unmatchedNames));
    }

    private static void LoadDesktopShaders()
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
        if (_desktopShaders.Count == 0)
        {
            foreach (string sub in new[] { "tutorial/shader", "ondemand/shader", "shaders", "shader" })
            {
                var arr = Resources.LoadAll<Shader>(sub);
                for (int i = 0; i < arr.Length; i++)
                {
                    var s = arr[i];
                    if (s != null && !string.IsNullOrEmpty(s.name) && !_desktopShaders.ContainsKey(s.name))
                        _desktopShaders[s.name] = s;
                }
            }
        }
    }

    private static void IndexBundleAssets(AssetBundle ab)
    {
        string[] names = ab.GetAllAssetNames();
        for (int i = 0; i < names.Length; i++)
        {
            string exact = names[i];
            string key = exact.Replace('\\', '/').ToLowerInvariant();
            if (!_bundleAssetIndex.ContainsKey(key))
                _bundleAssetIndex[key] = new BundleAssetEntry { bundle = ab, exactName = exact };
        }
    }

    private static bool RebindMaterialShader(Material mat, HashSet<string> unmatchedNames = null)
    {
        if (mat == null || mat.shader == null) return false;
        string sn = mat.shader.name;
        if (string.IsNullOrEmpty(sn) || sn == "Hidden/InternalErrorShader")
        {
            unmatchedNames?.Add(sn ?? "NULL");
            return false;
        }
        Shader target = null;
        if (!_desktopShaders.TryGetValue(sn, out target) || target == null)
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

    private static void RebindMaterialsInHierarchy(GameObject rootObj)
    {
        if (rootObj == null) return;
        foreach (var r in rootObj.GetComponentsInChildren<Renderer>(true))
        {
            var mats = r.sharedMaterials;
            if (mats == null) continue;
            for (int i = 0; i < mats.Length; i++)
                RebindMaterialShader(mats[i]);
        }
    }

    private static void CleanupRuntimeBundles()
    {
        _bundleAssetIndex.Clear();
        _loadedBundles.Clear();
        if (_useRuntimeBundles)
        {
            try { AssetBundle.UnloadAllAssetBundles(true); } catch { }
            _useRuntimeBundles = false;
        }
    }

    private static string NormalizeBundleKey(string path)
    {
        return (path ?? string.Empty).Replace('\\', '/').ToLowerInvariant();
    }

    private static string NormalizeBundleFolderPrefix(string folderPath)
    {
        return NormalizeBundleKey(folderPath).TrimEnd('/') + "/";
    }

    // =========================================================================
    // Asset & WAV Helpers
    // =========================================================================
    private static T LoadAsset<T>(string assetPath) where T : UnityEngine.Object
    {
        if (_useRuntimeBundles)
        {
            string key = NormalizeBundleKey(assetPath);
            if (_bundleAssetIndex.TryGetValue(key, out var entry))
            {
                var obj = entry.bundle.LoadAsset<T>(entry.exactName);
                if (obj != null) return obj;
            }
            if (key.EndsWith(".asset", StringComparison.Ordinal))
            {
                string playableKey = key.Substring(0, key.Length - 6) + ".playable";
                if (_bundleAssetIndex.TryGetValue(playableKey, out var pEntry))
                {
                    var obj = pEntry.bundle.LoadAsset<T>(pEntry.exactName);
                    if (obj != null) return obj;
                }
            }
            string dir = Path.GetDirectoryName(key)?.Replace('\\', '/').TrimEnd('/') + "/";
            string stem = Path.GetFileNameWithoutExtension(key);
            if (!string.IsNullOrEmpty(dir) && !string.IsNullOrEmpty(stem))
            {
                foreach (var kv in _bundleAssetIndex)
                {
                    if (!kv.Key.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(Path.GetFileNameWithoutExtension(kv.Key), stem, StringComparison.OrdinalIgnoreCase))
                    {
                        var obj = kv.Value.bundle.LoadAsset<T>(kv.Value.exactName);
                        if (obj != null) return obj;
                    }
                }
            }
            return null;
        }
#if UNITY_EDITOR
        return AssetDatabase.LoadAssetAtPath<T>(assetPath);
#else
        return null;
#endif
    }

    private static T FindFirstAssetInFolder<T>(string folderPath) where T : UnityEngine.Object
    {
        if (_useRuntimeBundles)
        {
            string prefix = NormalizeBundleFolderPrefix(folderPath);
            bool wantPrefab = typeof(T) == typeof(GameObject);
            foreach (var kv in _bundleAssetIndex)
            {
                if (!kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (wantPrefab && !kv.Key.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) continue;
                var obj = kv.Value.bundle.LoadAsset<T>(kv.Value.exactName);
                if (obj != null) return obj;
            }
            if (wantPrefab)
            {
                foreach (var kv in _bundleAssetIndex)
                {
                    if (!kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var obj = kv.Value.bundle.LoadAsset<T>(kv.Value.exactName);
                    if (obj != null) return obj;
                }
            }
            return null;
        }
#if UNITY_EDITOR
        if (!AssetDatabase.IsValidFolder(folderPath)) return null;
        string[] guids = AssetDatabase.FindAssets($"t:{typeof(T).Name}", new[] { folderPath });
        foreach (string g in guids)
        {
            var obj = AssetDatabase.LoadAssetAtPath<T>(AssetDatabase.GUIDToAssetPath(g));
            if (obj != null) return obj;
        }
#endif
        return null;
    }

    private static Texture2D LoadTextureByStem(string folderPath, string stem)
    {
        if (_useRuntimeBundles)
        {
            string prefix = NormalizeBundleFolderPrefix(folderPath);
            string stemLower = (stem ?? string.Empty).ToLowerInvariant();
            string[] bundleExts = { ".png", ".tga", ".jpg", ".psd", ".asset" };
            foreach (string ext in bundleExts)
            {
                if (_bundleAssetIndex.TryGetValue(prefix + stemLower + ext, out var entry))
                {
                    var tex = entry.bundle.LoadAsset<Texture2D>(entry.exactName);
                    if (tex != null) return tex;
                }
            }
            foreach (var kv in _bundleAssetIndex)
            {
                if (!kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(Path.GetFileNameWithoutExtension(kv.Key), stemLower, StringComparison.OrdinalIgnoreCase))
                {
                    var tex = kv.Value.bundle.LoadAsset<Texture2D>(kv.Value.exactName);
                    if (tex != null) return tex;
                }
            }
            return null;
        }
#if UNITY_EDITOR
        string[] exts = { ".png", ".tga", ".jpg", ".asset" };
        foreach (string ext in exts)
        {
            var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(folderPath + stem + ext);
            if (tex != null) return tex;
            tex = AssetDatabase.LoadAssetAtPath<Texture2D>(folderPath + stem.ToLowerInvariant() + ext);
            if (tex != null) return tex;
        }
        string trimmed = folderPath.TrimEnd('/');
        if (AssetDatabase.IsValidFolder(trimmed))
        {
            foreach (string g in AssetDatabase.FindAssets("t:Texture2D", new[] { trimmed }))
            {
                string p = AssetDatabase.GUIDToAssetPath(g);
                if (string.Equals(Path.GetFileNameWithoutExtension(p), stem, StringComparison.OrdinalIgnoreCase))
                    return AssetDatabase.LoadAssetAtPath<Texture2D>(p);
            }
        }
#endif
        return null;
    }

    private static void SetLayerRecursive(GameObject go, int layer)
    {
        if (go == null || layer < 0) return;
        foreach (var t in go.GetComponentsInChildren<Transform>(true))
            t.gameObject.layer = layer;
    }

    private static Color ParseHexColor(string hex, Color fallback)
    {
        if (!string.IsNullOrEmpty(hex) && UnityEngine.ColorUtility.TryParseHtmlString(hex, out Color c))
            return c;
        return fallback;
    }

    private static AudioClip LoadWavClip(string path)
    {
        try
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length < 44) return null;

            int channels = 2;
            int sampleRate = 44100;
            int bitsPerSample = 16;
            int dataOffset = -1;
            int dataSize = 0;

            int pos = 12;
            while (pos + 8 <= data.Length)
            {
                string chunkId = System.Text.Encoding.ASCII.GetString(data, pos, 4);
                int chunkSize = BitConverter.ToInt32(data, pos + 4);
                pos += 8;
                if (chunkId == "fmt " && pos + 16 <= data.Length)
                {
                    channels = BitConverter.ToInt16(data, pos + 2);
                    sampleRate = BitConverter.ToInt32(data, pos + 4);
                    bitsPerSample = BitConverter.ToInt16(data, pos + 14);
                }
                else if (chunkId == "data")
                {
                    dataOffset = pos;
                    dataSize = Math.Min(chunkSize, data.Length - pos);
                    break;
                }
                pos += chunkSize + (chunkSize & 1);
            }

            if (dataOffset < 0 || dataSize <= 0 || bitsPerSample != 16) return null;

            int sampleCount = dataSize / 2;
            float[] samples = new float[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                short s = BitConverter.ToInt16(data, dataOffset + i * 2);
                samples[i] = s / 32768f;
            }

            var clip = AudioClip.Create(Path.GetFileNameWithoutExtension(path), sampleCount / channels, channels, sampleRate, false);
            clip.SetData(samples, 0);
            return clip;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[MvViewer] Failed to load WAV {path}: {ex.Message}");
            return null;
        }
    }
}
