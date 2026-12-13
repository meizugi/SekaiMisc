using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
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
        if (target.Count == 0)
        {
            foreach (string sub in new[] { "tutorial/shader", "ondemand/shader", "shaders", "shader" })
            {
                foreach (var sh in Resources.LoadAll<Shader>(sub))
                {
                    if (sh != null && sh.isSupported && !string.IsNullOrEmpty(sh.name) && !target.ContainsKey(sh.name))
                        target[sh.name] = sh;
                }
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
        if (root == null || layer < 0) return;
        root.layer = layer;
        Transform tr = root.transform;
        for (int i = 0; i < tr.childCount; i++)
            SetLayerRecursive(tr.GetChild(i).gameObject, layer);
    }

    public static Color ParseHexColor(string hex, Color fallback)
    {
        if (!string.IsNullOrEmpty(hex) && UnityEngine.ColorUtility.TryParseHtmlString(hex, out Color c))
            return c;
        return fallback;
    }

    public static Shader FindDesktopShader(Dictionary<string, Shader> desktopShaders, string primary, string fallback)
    {
        if (desktopShaders != null && !string.IsNullOrEmpty(primary)
            && desktopShaders.TryGetValue(primary, out var s) && s != null && s.isSupported)
            return s;
        return Shader.Find(primary) ?? Shader.Find(fallback) ?? Shader.Find("Sprites/Default");
    }

    public static string EscapeJson(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", " ");
    }

    public static bool ValidateIpcToken(HttpListenerRequest req, string expectedToken)
    {
        if (string.IsNullOrEmpty(expectedToken)) return true;
        if (req == null) return false;
        string provided = req.Headers?["X-Sekai-Token"];
        if (string.IsNullOrEmpty(provided) || provided.Length != expectedToken.Length)
            return false;
        int diff = 0;
        for (int i = 0; i < expectedToken.Length; i++)
            diff |= provided[i] ^ expectedToken[i];
        return diff == 0;
    }

    public static bool TryReadBoundedBody(HttpListenerRequest req, int maxBytes, out string body)
    {
        body = "";
        if (req == null || !req.HasEntityBody) return true;
        if (req.ContentLength64 > maxBytes) return false;
        using (var ms = new MemoryStream())
        {
            byte[] buf = new byte[8192];
            int total = 0;
            int read;
            while ((read = req.InputStream.Read(buf, 0, buf.Length)) > 0)
            {
                total += read;
                if (total > maxBytes) return false;
                ms.Write(buf, 0, read);
            }
            body = Encoding.UTF8.GetString(ms.ToArray());
        }
        return true;
    }

    public static bool IsSafeSnapshotPath(string outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath)) return false;
        try
        {
            string full = Path.GetFullPath(outputPath);
            return full.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static void WriteJsonResponse(HttpListenerResponse resp, int status, string json)
    {
        if (resp == null) return;
        try
        {
            byte[] buf = Encoding.UTF8.GetBytes(json ?? "{\"ok\":true}");
            resp.StatusCode = status;
            resp.ContentType = "application/json; charset=utf-8";
            resp.ContentLength64 = buf.Length;
            resp.OutputStream.Write(buf, 0, buf.Length);
            resp.OutputStream.Close();
        }
        catch { }
    }
}
