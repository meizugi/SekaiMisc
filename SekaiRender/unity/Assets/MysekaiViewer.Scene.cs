using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

public partial class MysekaiViewer
{
    // =========================================================================
    // Studio Scene, Backdrops, Desktop Shader Rebinding & Facial UV Atlas
    // =========================================================================
    private void LoadDesktopShaders()
    {
        _desktopShaders.Clear();
        var reg = Resources.Load<SekaiShaderRegistry>("SekaiShaderRegistry");
        if (reg != null && reg.shaders != null)
        {
            foreach (var sh in reg.shaders)
            {
                if (sh != null && sh.isSupported && !string.IsNullOrEmpty(sh.name))
                    _desktopShaders[sh.name] = sh;
            }
        }
        string[] fallbacks =
        {
            "Universal Render Pipeline/Unlit",
            "Universal Render Pipeline/Simple Lit",
            "Universal Render Pipeline/Lit",
            "Unlit/Texture",
            "Unlit/Transparent",
            "Sprites/Default",
        };
        foreach (string name in fallbacks)
        {
            if (_desktopShaders.ContainsKey(name)) continue;
            var sh = Shader.Find(name);
            if (sh != null && sh.isSupported)
                _desktopShaders[name] = sh;
        }
        Debug.Log($"[MysekaiViewer] Ready with {_desktopShaders.Count} desktop shaders.");
    }

    private Shader FindDesktopShader(params string[] candidates)
    {
        foreach (string c in candidates)
        {
            if (_desktopShaders.TryGetValue(c, out var sh) && sh != null && sh.isSupported)
                return sh;
            var found = Shader.Find(c);
            if (found != null && found.isSupported && found.name != "Hidden/InternalErrorShader")
                return found;
        }
        return Shader.Find("Sprites/Default");
    }

    private void SetupStudioScene()
    {
        foreach (var c in FindObjectsOfType<Camera>())
            c.enabled = false;
        foreach (var l in FindObjectsOfType<Light>())
            l.enabled = false;

        _stageRoot = new GameObject("MysekaiStageRoot").transform;
        _lightRoot = new GameObject("MysekaiLightRoot").transform;

        var camGo = new GameObject("MysekaiStudioCamera");
        _cam = camGo.AddComponent<Camera>();
        _cam.fieldOfView = 30f;
        _cam.nearClipPlane = 0.04f;
        _cam.farClipPlane = 60f;
        _cam.clearFlags = CameraClearFlags.SolidColor;
        _cam.backgroundColor = new Color(0.93f, 0.95f, 0.97f, 1f);
        _cam.allowHDR = false;
        _cam.allowMSAA = true;

        var urpCam = camGo.GetComponent<UniversalAdditionalCameraData>() ?? camGo.AddComponent<UniversalAdditionalCameraData>();
        urpCam.renderPostProcessing = false;
        urpCam.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
        urpCam.antialiasingQuality = AntialiasingQuality.High;

        // Soft studio key + fill lights for 3D furniture shading
        var keyGo = new GameObject("KeyLight");
        keyGo.transform.SetParent(_lightRoot, false);
        keyGo.transform.localRotation = Quaternion.Euler(38f, 145f, 0f);
        var keyLight = keyGo.AddComponent<Light>();
        keyLight.type = LightType.Directional;
        keyLight.color = new Color(1f, 0.985f, 0.96f, 1f);
        keyLight.intensity = 0.95f;
        keyLight.shadows = LightShadows.None;

        var fillGo = new GameObject("FillLight");
        fillGo.transform.SetParent(_lightRoot, false);
        fillGo.transform.localRotation = Quaternion.Euler(22f, -45f, 0f);
        var fillLight = fillGo.AddComponent<Light>();
        fillLight.type = LightType.Directional;
        fillLight.color = new Color(0.86f, 0.92f, 1f, 1f);
        fillLight.intensity = 0.35f;
        fillLight.shadows = LightShadows.None;

        RenderSettings.ambientMode = AmbientMode.Flat;
        RenderSettings.ambientLight = new Color(0.76f, 0.77f, 0.80f, 1f);

        // Subtle soft turntable shadow disc under chibi / furniture
        _floorDisc = GameObject.CreatePrimitive(PrimitiveType.Quad);
        _floorDisc.name = "MysekaiFloorShadow";
        var col = _floorDisc.GetComponent<Collider>();
        if (col != null) Destroy(col);
        _floorDisc.transform.position = new Vector3(0f, 0.002f, 0f);
        _floorDisc.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
        _floorDisc.transform.localScale = new Vector3(0.95f, 0.95f, 1f);

        var discTex = BuildSoftDiscTexture(128);
        Shader discShader = FindDesktopShader("Sprites/Default", "Unlit/Transparent");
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

    private void UpdateFloorScale(float diameter)
    {
        if (_floorDisc != null)
            _floorDisc.transform.localScale = new Vector3(diameter, diameter, 1f);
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
                _cam.backgroundColor = new Color(0.95f, 0.92f, 0.97f, 1f);
                if (_floorDisc != null) _floorDisc.SetActive(true);
                if (_floorMat != null) _floorMat.color = new Color(0.24f, 0.16f, 0.34f, 0.15f);
                break;
            case "mint":
                _cam.backgroundColor = new Color(0.89f, 0.96f, 0.95f, 1f);
                if (_floorDisc != null) _floorDisc.SetActive(true);
                if (_floorMat != null) _floorMat.color = new Color(0.06f, 0.24f, 0.24f, 0.16f);
                break;
            case "chroma":
                _cam.backgroundColor = new Color(0.0f, 0.72f, 0.28f, 1f);
                if (_floorDisc != null) _floorDisc.SetActive(false);
                break;
            case "light":
            default:
                _cam.backgroundColor = new Color(0.945f, 0.96f, 0.98f, 1f);
                if (_floorDisc != null) _floorDisc.SetActive(true);
                if (_floorMat != null) _floorMat.color = new Color(0.08f, 0.14f, 0.24f, 0.17f);
                break;
        }
    }

    // =========================================================================
    // Desktop URP Material Rebinding for Chibis & Furniture
    // =========================================================================
    private void RebindChibiMaterials(GameObject root)
    {
        // Chibi textures have baked cel shading, so URP/Unlit keeps colors 100% crisp and vibrant
        Shader unlitSh = FindDesktopShader("Universal Render Pipeline/Unlit", "Unlit/Texture");
        var seen = new Dictionary<Material, Material>();

        foreach (var rend in root.GetComponentsInChildren<Renderer>(true))
        {
            if (rend == null) continue;
            string goName = rend.gameObject.name.ToLowerInvariant();
            if (goName.Contains("shadow"))
            {
                rend.enabled = false;
                continue;
            }

            var mats = rend.sharedMaterials;
            bool changed = false;
            for (int i = 0; i < mats.Length; i++)
            {
                var orig = mats[i];
                if (orig == null) continue;
                if (!seen.TryGetValue(orig, out var fresh))
                {
                    Texture mainTex = ExtractMainTexture(orig);
                    fresh = new Material(unlitSh);
                    fresh.name = orig.name + "_Desktop";
                    if (mainTex != null)
                    {
                        if (fresh.HasProperty("_BaseMap")) fresh.SetTexture("_BaseMap", mainTex);
                        if (fresh.HasProperty("_MainTex")) fresh.SetTexture("_MainTex", mainTex);
                    }
                    if (fresh.HasProperty("_BaseColor")) fresh.SetColor("_BaseColor", Color.white);
                    if (fresh.HasProperty("_Color")) fresh.SetColor("_Color", Color.white);
                    if (fresh.HasProperty("_Surface")) fresh.SetFloat("_Surface", 0f);
                    if (fresh.HasProperty("_Cull")) fresh.SetFloat("_Cull", 2f); // Back-face culling
                    fresh.renderQueue = (int)RenderQueue.Geometry;
                    seen[orig] = fresh;

                    string mn = (orig.name ?? "").ToLowerInvariant();
                    if (mn.Contains("_eye"))
                        _eyeMats.Add(fresh);
                    else if (mn.Contains("_mouth"))
                        _mouthMats.Add(fresh);
                }
                mats[i] = fresh;
                changed = true;
            }
            if (changed)
            {
                rend.sharedMaterials = mats;
                rend.shadowCastingMode = ShadowCastingMode.Off;
                rend.receiveShadows = false;
            }
        }
    }

    private void RebindFixtureMaterials(GameObject root)
    {
        Shader litSh = FindDesktopShader("Universal Render Pipeline/Simple Lit", "Universal Render Pipeline/Unlit", "Unlit/Texture");
        Shader unlitSh = FindDesktopShader("Universal Render Pipeline/Unlit", "Unlit/Transparent", "Sprites/Default");
        var seen = new Dictionary<Material, Material>();

        foreach (var rend in root.GetComponentsInChildren<Renderer>(true))
        {
            if (rend == null) continue;
            string goName = rend.gameObject.name.ToLowerInvariant();
            // Hide baked planar drop-shadow quads / collision markers that rely on custom mobile shadow shader
            if (goName.Contains("shadow") || goName.Contains("collider") || goName.Contains("grid"))
            {
                rend.enabled = false;
                continue;
            }

            var mats = rend.sharedMaterials;
            bool changed = false;
            for (int i = 0; i < mats.Length; i++)
            {
                var orig = mats[i];
                if (orig == null) continue;
                string mn = (orig.name ?? "").ToLowerInvariant();
                if (mn.Contains("_shadow"))
                {
                    rend.enabled = false;
                    break;
                }

                if (!seen.TryGetValue(orig, out var fresh))
                {
                    Texture mainTex = ExtractMainTexture(orig);
                    Color baseCol = ExtractBaseColor(orig);
                    bool isTransparent = IsTransparentMaterial(orig, mn);

                    fresh = new Material(isTransparent ? unlitSh : litSh);
                    fresh.name = orig.name + "_Desktop";
                    if (mainTex != null)
                    {
                        if (fresh.HasProperty("_BaseMap")) fresh.SetTexture("_BaseMap", mainTex);
                        if (fresh.HasProperty("_MainTex")) fresh.SetTexture("_MainTex", mainTex);
                    }
                    if (fresh.HasProperty("_BaseColor")) fresh.SetColor("_BaseColor", baseCol);
                    if (fresh.HasProperty("_Color")) fresh.SetColor("_Color", baseCol);
                    if (fresh.HasProperty("_Smoothness")) fresh.SetFloat("_Smoothness", 0.12f);
                    if (fresh.HasProperty("_SpecColor")) fresh.SetColor("_SpecColor", new Color(0.12f, 0.12f, 0.12f, 1f));

                    if (isTransparent)
                    {
                        if (fresh.HasProperty("_Surface")) fresh.SetFloat("_Surface", 1f);
                        if (fresh.HasProperty("_Blend")) fresh.SetFloat("_Blend", 0f);
                        if (fresh.HasProperty("_SrcBlend")) fresh.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                        if (fresh.HasProperty("_DstBlend")) fresh.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                        if (fresh.HasProperty("_ZWrite")) fresh.SetFloat("_ZWrite", 0f);
                        fresh.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                        fresh.renderQueue = (int)RenderQueue.Transparent;
                    }
                    else
                    {
                        if (fresh.HasProperty("_Surface")) fresh.SetFloat("_Surface", 0f);
                        if (fresh.HasProperty("_ZWrite")) fresh.SetFloat("_ZWrite", 1f);
                        fresh.renderQueue = (int)RenderQueue.Geometry;
                    }
                    seen[orig] = fresh;
                }
                mats[i] = fresh;
                changed = true;
            }
            if (changed)
            {
                rend.sharedMaterials = mats;
                rend.shadowCastingMode = ShadowCastingMode.Off;
                rend.receiveShadows = false;
            }
        }
    }

    private static Texture ExtractMainTexture(Material m)
    {
        if (m == null) return null;
        string[] props = { "_MainTex", "_BaseMap", "_AlbedoMap", "_DiffuseMap" };
        foreach (string p in props)
        {
            if (m.HasProperty(p))
            {
                var t = m.GetTexture(p);
                if (t != null) return t;
            }
        }
        try { return m.mainTexture; } catch { return null; }
    }

    private static Color ExtractBaseColor(Material m)
    {
        if (m == null) return Color.white;
        if (m.HasProperty("_BaseColor"))
        {
            Color c = m.GetColor("_BaseColor");
            if (c.r + c.g + c.b > 0.01f) return c;
        }
        if (m.HasProperty("_Color"))
        {
            Color c = m.GetColor("_Color");
            if (c.r + c.g + c.b > 0.01f) return c;
        }
        return Color.white;
    }

    private static bool IsTransparentMaterial(Material m, string lowerName)
    {
        if (lowerName.Contains("glass") || lowerName.Contains("alpha") || lowerName.Contains("trans") || lowerName.Contains("water") || lowerName.Contains("eff"))
            return true;
        if (m.HasProperty("_Surface") && m.GetFloat("_Surface") >= 0.5f) return true;
        if (m.HasProperty("_Mode") && m.GetFloat("_Mode") >= 2.0f) return true;
        if (m.renderQueue >= 2900) return true;
        return false;
    }

    // =========================================================================
    // Chibi Eye (4x8) & Mouth (4x4) UV Atlas + Natural Auto-Blinking
    // =========================================================================
    private void ApplyFacialPreset(string eyeName, string mouthName)
    {
        if (!string.IsNullOrEmpty(eyeName) && _eyePresets.TryGetValue(eyeName, out var ep))
            _activeEye = ep;
        else if (_eyePresets.TryGetValue("normal", out var defE))
            _activeEye = defE;
        else
            _activeEye = new EyePreset { openIdx = 1, closeIdx = 5, blinkEnabled = true };

        if (!string.IsNullOrEmpty(mouthName) && _mouthPresets.TryGetValue(mouthName, out var mp))
            _activeMouth = mp;
        else if (_mouthPresets.TryGetValue("smile01", out var defM))
            _activeMouth = defM;
        else
            _activeMouth = new MouthPreset { closeIdx = 1, openIdx = 3 };

        _isBlinking = false;
        _blinkTimer = UnityEngine.Random.Range(2.4f, 4.6f);
        ApplyEyeIndex(_activeEye.openIdx);
        ApplyMouthIndex(_activeMouth.closeIdx);
    }

    private void UpdateBlinkAndFacial(float dt)
    {
        if (_eyeMats.Count == 0 || !_activeEye.blinkEnabled || _activeEye.closeIdx <= 0 || _activeEye.closeIdx == _activeEye.openIdx)
            return;

        if (_isBlinking)
        {
            _blinkHold -= dt;
            if (_blinkHold <= 0f)
            {
                _isBlinking = false;
                ApplyEyeIndex(_activeEye.openIdx);
                _blinkTimer = UnityEngine.Random.Range(2.8f, 5.4f);
            }
        }
        else
        {
            _blinkTimer -= dt;
            if (_blinkTimer <= 0f)
            {
                _isBlinking = true;
                _blinkHold = 0.13f;
                ApplyEyeIndex(_activeEye.closeIdx);
            }
        }
    }

    private void ApplyEyeIndex(int oneBasedIdx)
    {
        int e = Mathf.Max(0, oneBasedIdx - 1);
        Vector2 off = new Vector2((e % 4) * 0.25f, -(e / 4) * 0.125f);
        for (int i = 0; i < _eyeMats.Count; i++)
        {
            var m = _eyeMats[i];
            if (m == null) continue;
            if (m.HasProperty("_BaseMap")) m.SetTextureOffset("_BaseMap", off);
            if (m.HasProperty("_MainTex")) m.SetTextureOffset("_MainTex", off);
        }
    }

    private void ApplyMouthIndex(int oneBasedIdx)
    {
        int idx = Mathf.Max(0, oneBasedIdx - 1);
        Vector2 off = new Vector2((idx % 4) * 0.25f, -(idx / 4) * 0.25f);
        for (int i = 0; i < _mouthMats.Count; i++)
        {
            var m = _mouthMats[i];
            if (m == null) continue;
            if (m.HasProperty("_BaseMap")) m.SetTextureOffset("_BaseMap", off);
            if (m.HasProperty("_MainTex")) m.SetTextureOffset("_MainTex", off);
        }
    }
}
