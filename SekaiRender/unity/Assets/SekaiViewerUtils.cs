using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Shared utility helpers across SekaiRender Unity viewers (shader registry loading,
/// soft studio floor shadow disc texture generation, layer assignment, and JSON escaping).
/// </summary>
public static class SekaiViewerUtils
{
    private static readonly string[] DefaultFallbackShaders =
    {
        "Universal Render Pipeline/Unlit",
        "Universal Render Pipeline/Simple Lit",
        "Universal Render Pipeline/Lit",
        "Unlit/Texture",
        "Unlit/Transparent",
        "Sprites/Default",
    };

    public static void LoadDesktopShaders(Dictionary<string, Shader> target, string logTag)
    {
        if (target == null) return;
        target.Clear();

        var reg = Resources.Load<SekaiShaderRegistry>("SekaiShaderRegistry");
        if (reg != null && reg.shaders != null)
        {
            foreach (var sh in reg.shaders)
            {
                if (sh != null && sh.isSupported && !string.IsNullOrEmpty(sh.name))
                    target[sh.name] = sh;
            }
        }
        foreach (string name in DefaultFallbackShaders)
        {
            if (target.ContainsKey(name)) continue;
            var sh = Shader.Find(name);
            if (sh != null && sh.isSupported && sh.name != "Hidden/InternalErrorShader")
                target[name] = sh;
        }
        Debug.Log($"[{logTag}] Ready with {target.Count} desktop shaders.");
    }

    public static Texture2D BuildSoftDiscTexture(int size = 128)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            wrapMode = TextureWrapMode.Clamp,
        };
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

    public static void SetLayerRecursive(GameObject root, int layer)
    {
        if (root == null) return;
        root.layer = layer;
        foreach (Transform child in root.transform)
            SetLayerRecursive(child.gameObject, layer);
    }

    public static string EscapeJson(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", " ");
    }
}
