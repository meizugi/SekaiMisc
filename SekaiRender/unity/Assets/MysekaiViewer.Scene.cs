using System;
using System.Collections.Generic;
using System.IO;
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
        SekaiViewerUtils.LoadDesktopShaders(_desktopShaders, "MysekaiViewer");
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

        // Audio listener + SE source for official MySEKAI fixture SETrack playback
        camGo.AddComponent<AudioListener>();
        _seAudioSource = camGo.AddComponent<AudioSource>();
        _seAudioSource.playOnAwake = false;
        _seAudioSource.loop = false;
        _seAudioSource.spatialBlend = 0f;
        _seAudioSource.volume = 0.85f;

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

        var discTex = SekaiViewerUtils.BuildSoftDiscTexture(128);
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

        // Optional MySEKAI pastel room floor plane (shown on "room" backdrop)
        _roomFloor = GameObject.CreatePrimitive(PrimitiveType.Quad);
        _roomFloor.name = "MysekaiRoomFloor";
        var rCol = _roomFloor.GetComponent<Collider>();
        if (rCol != null) Destroy(rCol);
        _roomFloor.transform.position = new Vector3(0f, -0.002f, 0f);
        _roomFloor.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
        _roomFloor.transform.localScale = new Vector3(8.5f, 8.5f, 1f);
        Shader roomSh = FindDesktopShader("Sekai/Desktop/MysekaiToon", "Universal Render Pipeline/Unlit", "Unlit/Color");
        _roomFloorMat = new Material(roomSh);
        var woodTex = BuildPastelWoodFloorTexture(256);
        if (_roomFloorMat.HasProperty("_BaseMap")) { _roomFloorMat.SetTexture("_BaseMap", woodTex); _roomFloorMat.SetTextureScale("_BaseMap", new Vector2(6f, 6f)); }
        if (_roomFloorMat.HasProperty("_MainTex")) { _roomFloorMat.SetTexture("_MainTex", woodTex); _roomFloorMat.SetTextureScale("_MainTex", new Vector2(6f, 6f)); }
        if (_roomFloorMat.HasProperty("_BaseColor")) _roomFloorMat.SetColor("_BaseColor", Color.white);
        if (_roomFloorMat.HasProperty("_Color")) _roomFloorMat.SetColor("_Color", Color.white);
        var roomMr = _roomFloor.GetComponent<MeshRenderer>();
        roomMr.sharedMaterial = _roomFloorMat;
        roomMr.shadowCastingMode = ShadowCastingMode.Off;
        roomMr.receiveShadows = false;
        _roomFloor.SetActive(false);

        // Optional MySEKAI outdoor pastel grass ground plane (shown on "grass" backdrop)
        _grassFloor = GameObject.CreatePrimitive(PrimitiveType.Quad);
        _grassFloor.name = "MysekaiGrassFloor";
        var gCol = _grassFloor.GetComponent<Collider>();
        if (gCol != null) Destroy(gCol);
        _grassFloor.transform.position = new Vector3(0f, -0.002f, 0f);
        _grassFloor.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
        _grassFloor.transform.localScale = new Vector3(14.0f, 14.0f, 1f);
        _grassFloorMat = new Material(roomSh);
        var grassTex = BuildPastelGrassTexture(256);
        if (_grassFloorMat.HasProperty("_BaseMap")) { _grassFloorMat.SetTexture("_BaseMap", grassTex); _grassFloorMat.SetTextureScale("_BaseMap", new Vector2(4.5f, 4.5f)); }
        if (_grassFloorMat.HasProperty("_MainTex")) { _grassFloorMat.SetTexture("_MainTex", grassTex); _grassFloorMat.SetTextureScale("_MainTex", new Vector2(4.5f, 4.5f)); }
        if (_grassFloorMat.HasProperty("_BaseColor")) _grassFloorMat.SetColor("_BaseColor", Color.white);
        if (_grassFloorMat.HasProperty("_Color")) _grassFloorMat.SetColor("_Color", Color.white);
        var grassMr = _grassFloor.GetComponent<MeshRenderer>();
        grassMr.sharedMaterial = _grassFloorMat;
        grassMr.shadowCastingMode = ShadowCastingMode.Off;
        grassMr.receiveShadows = false;
        _grassFloor.SetActive(false);

        if (_roomFloor != null)
            _roomFloor.transform.localScale = new Vector3(10.0f, 10.0f, 1f);
    }

    private static Texture2D BuildPastelGrassTexture(int size)
    {
        // Offline fallback matching MySEKAI's warm lime-green faceted triangle mosaic
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear, anisoLevel = 8 };
        Color[] palette =
        {
            new Color(0.61f, 0.82f, 0.28f, 1f),
            new Color(0.66f, 0.86f, 0.31f, 1f),
            new Color(0.71f, 0.89f, 0.36f, 1f),
            new Color(0.56f, 0.78f, 0.25f, 1f),
            new Color(0.75f, 0.90f, 0.42f, 1f),
        };
        var pixels = new Color[size * size];
        Color bg = palette[1];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = bg;

        var rng = new System.Random(920042);
        for (int t = 0; t < 160; t++)
        {
            float cx = (float)(rng.NextDouble() * size);
            float cy = (float)(rng.NextDouble() * size);
            float r = (float)(12.0 + rng.NextDouble() * 34.0);
            float a0 = (float)(rng.NextDouble() * Math.PI * 2.0);
            float a1 = a0 + (float)(1.4 + rng.NextDouble() * 1.4);
            float a2 = a1 + (float)(1.4 + rng.NextDouble() * 1.4);
            Vector2 p0 = new Vector2(cx + Mathf.Cos(a0) * r, cy + Mathf.Sin(a0) * r);
            Vector2 p1 = new Vector2(cx + Mathf.Cos(a1) * r, cy + Mathf.Sin(a1) * r);
            Vector2 p2 = new Vector2(cx + Mathf.Cos(a2) * r, cy + Mathf.Sin(a2) * r);
            Color col = palette[rng.Next(palette.Length)];
            float alpha = 0.45f + (float)rng.NextDouble() * 0.35f;
            int minX = Mathf.FloorToInt(Mathf.Min(p0.x, Mathf.Min(p1.x, p2.x)));
            int maxX = Mathf.CeilToInt(Mathf.Max(p0.x, Mathf.Max(p1.x, p2.x)));
            int minY = Mathf.FloorToInt(Mathf.Min(p0.y, Mathf.Min(p1.y, p2.y)));
            int maxY = Mathf.CeilToInt(Mathf.Max(p0.y, Mathf.Max(p1.y, p2.y)));
            float area = (p1.x - p0.x) * (p2.y - p0.y) - (p2.x - p0.x) * (p1.y - p0.y);
            if (Mathf.Abs(area) < 1e-3f) continue;
            float invA = 1f / area;
            for (int y = minY; y <= maxY; y++)
            {
                int wy = ((y % size) + size) % size;
                for (int x = minX; x <= maxX; x++)
                {
                    float u = ((p1.x - p0.x) * (y - p0.y) - (x - p0.x) * (p1.y - p0.y)) * invA;
                    float v = ((p2.x - p1.x) * (y - p1.y) - (x - p1.x) * (p2.y - p1.y)) * invA;
                    float w = 1f - u - v;
                    if (u >= 0f && v >= 0f && w >= 0f)
                    {
                        int wx = ((x % size) + size) % size;
                        pixels[wy * size + wx] = Color.Lerp(pixels[wy * size + wx], col, alpha);
                    }
                }
            }
        }
        tex.SetPixels(pixels);
        tex.Apply(true);
        return tex;
    }

    private static void TryApplyGroundTexture(Material mat, string pngPath, ref Texture2D ownedTex, ref string loadedPath, Vector2 tiling)
    {
        if (mat == null || string.IsNullOrEmpty(pngPath) || !File.Exists(pngPath)) return;
        if (string.Equals(loadedPath, pngPath, StringComparison.OrdinalIgnoreCase) && ownedTex != null) return;
        try
        {
            byte[] bytes = File.ReadAllBytes(pngPath);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true);
            if (!tex.LoadImage(bytes, false))
            {
                Destroy(tex);
                return;
            }
            tex.wrapMode = TextureWrapMode.Repeat;
            tex.filterMode = FilterMode.Trilinear;
            tex.anisoLevel = 8;
            tex.Apply(true, true);
            if (ownedTex != null) Destroy(ownedTex);
            ownedTex = tex;
            loadedPath = pngPath;
            if (mat.HasProperty("_BaseMap")) { mat.SetTexture("_BaseMap", tex); mat.SetTextureScale("_BaseMap", tiling); }
            if (mat.HasProperty("_MainTex")) { mat.SetTexture("_MainTex", tex); mat.SetTextureScale("_MainTex", tiling); }
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[MysekaiViewer] Ground texture load failed ({pngPath}): {ex.Message}");
        }
    }

    private static Texture2D BuildPastelWoodFloorTexture(int size)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Bilinear };
        Color baseWood = new Color(0.945f, 0.895f, 0.825f, 1f);
        Color altWood = new Color(0.925f, 0.870f, 0.795f, 1f);
        Color seamCol = new Color(0.845f, 0.785f, 0.705f, 1f);
        int plankH = Math.Max(8, size / 8);
        for (int y = 0; y < size; y++)
        {
            int row = y / plankH;
            bool hSeam = (y % plankH) == 0;
            int offset = (row % 2 == 0) ? 0 : (size / 2);
            for (int x = 0; x < size; x++)
            {
                bool vSeam = ((x + offset) % size) < 2;
                Color c = (hSeam || vSeam) ? seamCol : ((row % 2 == 0) ? baseWood : altWood);
                tex.SetPixel(x, y, c);
            }
        }
        tex.Apply();
        return tex;
    }

    private void UpdateFloorScale(float diameter)
    {
        if (_floorDisc != null)
            _floorDisc.transform.localScale = new Vector3(diameter, diameter, 1f);
    }

    private void ApplyBackdrop(string name, string texturePath = null)
    {
        string key = string.IsNullOrEmpty(name) ? "light" : name.Trim().ToLowerInvariant();
        _currentBackdrop = key;
        if (_cam == null) return;
        if (_roomFloor != null) _roomFloor.SetActive(false);
        if (_grassFloor != null) _grassFloor.SetActive(false);

        switch (key)
        {
            case "grass":
                TryApplyGroundTexture(_grassFloorMat, !string.IsNullOrEmpty(texturePath) ? texturePath : _cfg?.grassTexPath, ref _loadedGrassTex, ref _loadedGrassTexPath, new Vector2(4.5f, 4.5f));
                _cam.backgroundColor = new Color(0.76f, 0.90f, 0.985f, 1f);
                if (_floorDisc != null) _floorDisc.SetActive(true);
                if (_floorMat != null) _floorMat.color = new Color(0.18f, 0.30f, 0.08f, 0.22f);
                if (_grassFloor != null) _grassFloor.SetActive(true);
                break;
            case "room":
                TryApplyGroundTexture(_roomFloorMat, !string.IsNullOrEmpty(texturePath) ? texturePath : _cfg?.roomTexPath, ref _loadedRoomTex, ref _loadedRoomTexPath, new Vector2(4.0f, 4.0f));
                _cam.backgroundColor = new Color(0.955f, 0.925f, 0.885f, 1f);
                if (_floorDisc != null) _floorDisc.SetActive(true);
                if (_floorMat != null) _floorMat.color = new Color(0.28f, 0.22f, 0.16f, 0.22f);
                if (_roomFloor != null) _roomFloor.SetActive(true);
                break;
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
        RebindChibiMaterials(root, _eyeMats, _mouthMats, _chibiClonedMaterials);
    }

    private void RebindChibiMaterials(GameObject root, List<Material> eyeMats, List<Material> mouthMats, List<Material> materialTracker = null)
    {
        // All chibi materials (body/face, eye, mouth) share the exact same shader in-game so facial seams never show
        Shader toonSh = Resources.Load<Shader>("SekaiMysekaiToon") ?? FindDesktopShader("Sekai/Desktop/MysekaiToon", "Universal Render Pipeline/Unlit", "Unlit/Texture");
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
                    Texture bodyMaskTex = ExtractNamedTexture(orig, "_BodyMaskTex", toonSh);
                    string mn = (orig.name ?? "").ToLowerInvariant();
                    bool isFacialAtlas = mn.Contains("_eye") || mn.Contains("_mouth");
                    fresh = new Material(toonSh);
                    fresh.name = orig.name + "_Desktop";
                    if (mainTex != null)
                    {
                        if (fresh.HasProperty("_BaseMap")) fresh.SetTexture("_BaseMap", mainTex);
                        if (fresh.HasProperty("_MainTex")) fresh.SetTexture("_MainTex", mainTex);
                    }
                    if (bodyMaskTex != null && fresh.HasProperty("_BodyMaskTex"))
                        fresh.SetTexture("_BodyMaskTex", bodyMaskTex);
                    if (fresh.HasProperty("_FlatFace"))
                        fresh.SetFloat("_FlatFace", isFacialAtlas ? 1f : 0f);
                    if (fresh.HasProperty("_BaseColor")) fresh.SetColor("_BaseColor", Color.white);
                    if (fresh.HasProperty("_Color")) fresh.SetColor("_Color", Color.white);
                    if (fresh.HasProperty("_ShadowTint")) fresh.SetColor("_ShadowTint", new Color(0.90f, 0.88f, 0.94f, 1f));
                    if (fresh.HasProperty("_Surface")) fresh.SetFloat("_Surface", 0f);
                    if (fresh.HasProperty("_Cull")) fresh.SetFloat("_Cull", 2f); // Back-face culling
                    fresh.renderQueue = (int)RenderQueue.Geometry;
                    seen[orig] = fresh;
                    materialTracker?.Add(fresh);

                    if (mn.Contains("_eye"))
                        eyeMats?.Add(fresh);
                    else if (mn.Contains("_mouth"))
                        mouthMats?.Add(fresh);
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
        Shader litSh = Resources.Load<Shader>("SekaiMysekaiToon") ?? FindDesktopShader("Sekai/Desktop/MysekaiToon", "Universal Render Pipeline/Simple Lit", "Universal Render Pipeline/Unlit");
        Shader cutoutSh = FindDesktopShader("Sekai/Desktop/FixtureCutout", "Unlit/Transparent Cutout", "Universal Render Pipeline/Simple Lit");
        Shader unlitSh = FindDesktopShader("Universal Render Pipeline/Unlit", "Unlit/Transparent", "Sprites/Default");
        Shader particleSh = FindDesktopShader("Universal Render Pipeline/Particles/Unlit", "Particles/Standard Unlit", "Universal Render Pipeline/Unlit");
        var seen = new Dictionary<Material, Material>();
        _fixtureCharEyeMats.Clear();
        _fixtureCharMouthMats.Clear();

        foreach (var rend in root.GetComponentsInChildren<Renderer>(true))
        {
            if (rend == null) continue;
            string goName = rend.gameObject.name.ToLowerInvariant();
            // Hide baked planar drop-shadow quads, floor-cutout stencil masks, and collision/grid markers
            if (goName.Contains("shadow") || goName.Contains("collider") || goName.Contains("grid") || goName.Contains("stencil"))
            {
                rend.enabled = false;
                continue;
            }

            bool isParticle = rend is ParticleSystemRenderer;
            var mats = rend.sharedMaterials;
            bool changed = false;
            bool disableRenderer = false;
            for (int i = 0; i < mats.Length; i++)
            {
                var orig = mats[i];
                if (orig == null)
                {
                    if (isParticle) disableRenderer = true;
                    continue;
                }
                string mn = (orig.name ?? "").ToLowerInvariant();
                if (mn.Contains("_shadow") || mn.Contains("_stencil"))
                {
                    disableRenderer = true;
                    break;
                }

                // Untextured custom mobile particle shaders (e.g. bath steam / water ripple billboards) render as solid white squares on desktop URP
                Texture mainTex = ExtractMainTexture(orig);
                if (isParticle && mainTex == null)
                {
                    disableRenderer = true;
                    break;
                }

                if (!seen.TryGetValue(orig, out var fresh))
                {
                    Color baseCol = ExtractBaseColor(orig);
                    bool isTransparent = isParticle || IsTransparentMaterial(orig, mn, unlitSh);
                    bool isCutout = !isTransparent && IsCutoutMaterial(orig, mn);

                    // Use dedicated unstripped Sekai/Desktop/FixtureCutout (ZWrite On + clip()) for _USE_ALPHA_CLIP
                    // materials so shared solid+cutout _base atlases (Pompompurin ground bushes, birthday cake flowers,
                    // flowerbeds, tree canopies, reeds) render with exact depth sorting and zero black cutout quads.
                    Shader chosenSh = isParticle ? particleSh : (isTransparent ? unlitSh : (isCutout ? cutoutSh : litSh));
                    fresh = new Material(chosenSh);
                    fresh.name = orig.name + "_Desktop";
                    Vector2 texScale = Vector2.one;
                    Vector2 texOffset = Vector2.zero;
                    try
                    {
                        if (orig.HasProperty("_MainTex"))
                        {
                            texScale = orig.GetTextureScale("_MainTex");
                            texOffset = orig.GetTextureOffset("_MainTex");
                        }
                        else if (orig.HasProperty("_BaseMap"))
                        {
                            texScale = orig.GetTextureScale("_BaseMap");
                            texOffset = orig.GetTextureOffset("_BaseMap");
                        }
                    }
                    catch { }
                    if (texScale.sqrMagnitude < 0.0001f) texScale = Vector2.one;

                    if (mainTex != null)
                    {
                        if (fresh.HasProperty("_BaseMap"))
                        {
                            fresh.SetTexture("_BaseMap", mainTex);
                            fresh.SetTextureScale("_BaseMap", texScale);
                            fresh.SetTextureOffset("_BaseMap", texOffset);
                        }
                        if (fresh.HasProperty("_MainTex"))
                        {
                            fresh.SetTexture("_MainTex", mainTex);
                            fresh.SetTextureScale("_MainTex", texScale);
                            fresh.SetTextureOffset("_MainTex", texOffset);
                        }
                    }
                    if (fresh.HasProperty("_BaseColor")) fresh.SetColor("_BaseColor", baseCol);
                    if (fresh.HasProperty("_Color")) fresh.SetColor("_Color", baseCol);
                    if (fresh.HasProperty("_Smoothness")) fresh.SetFloat("_Smoothness", 0.12f);
                    if (fresh.HasProperty("_SpecColor")) fresh.SetColor("_SpecColor", new Color(0.12f, 0.12f, 0.12f, 1f));
                    if (mn.Contains("_eye")) _fixtureCharEyeMats.Add(fresh);
                    else if (mn.Contains("_mouth")) _fixtureCharMouthMats.Add(fresh);

                    // Recover serialized _Cull and _Cutoff even when orig.shader fell back to Hidden/InternalErrorShader
                    // (Unity preserves m_SavedProperties.m_Floats on the Material, but HasProperty returns false on InternalErrorShader).
                    float origCull = (mn.EndsWith("_tree") || mn.Contains("_leaf") || mn.Contains("_foliage") || mn.Contains("_vine") || mn.EndsWith("_flat")) ? 0f : 2f;
                    float origCutoff = 0.45f;
                    if (orig.HasProperty("_Cull"))
                    {
                        origCull = orig.GetFloat("_Cull");
                        if (orig.HasProperty("_Cutoff"))
                        {
                            float c = orig.GetFloat("_Cutoff");
                            if (c > 0.05f && c < 0.95f) origCutoff = c;
                        }
                    }
                    else if (cutoutSh != null)
                    {
                        Shader savedSh = orig.shader;
                        try
                        {
                            orig.shader = cutoutSh;
                            if (orig.HasProperty("_Cull"))
                                origCull = orig.GetFloat("_Cull");
                            if (orig.HasProperty("_Cutoff"))
                            {
                                float c = orig.GetFloat("_Cutoff");
                                if (c > 0.05f && c < 0.95f) origCutoff = c;
                            }
                        }
                        finally
                        {
                            orig.shader = savedSh;
                        }
                    }

                    if (fresh.HasProperty("_Cull"))
                        fresh.SetFloat("_Cull", origCull);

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
                    else if (isCutout)
                    {
                        if (fresh.HasProperty("_Cutoff")) fresh.SetFloat("_Cutoff", origCutoff);
                        fresh.renderQueue = (int)RenderQueue.AlphaTest;
                    }
                    else
                    {
                        if (fresh.HasProperty("_Surface")) fresh.SetFloat("_Surface", 0f);
                        if (fresh.HasProperty("_ZWrite")) fresh.SetFloat("_ZWrite", 1f);
                        fresh.renderQueue = (int)RenderQueue.Geometry;
                    }
                    seen[orig] = fresh;
                    _fixtureClonedMaterials.Add(fresh);
                }
                mats[i] = fresh;
                changed = true;
            }
            if (disableRenderer)
            {
                rend.enabled = false;
            }
            else if (changed)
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

    private static Texture ExtractNamedTexture(Material m, string propName, Shader probeShader)
    {
        if (m == null || string.IsNullOrEmpty(propName)) return null;
        if (m.HasProperty(propName))
        {
            var t = m.GetTexture(propName);
            if (t != null) return t;
        }
        if (probeShader == null) return null;
        Shader saved = m.shader;
        try
        {
            m.shader = probeShader;
            return m.HasProperty(propName) ? m.GetTexture(propName) : null;
        }
        catch { return null; }
        finally { m.shader = saved; }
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

    private static bool IsTransparentMaterial(Material m, string lowerName, Shader probeShader = null)
    {
        if (m.renderQueue >= 2900) return true;

        bool hasSurface = false;
        float surfaceVal = 0f;
        float modeVal = 0f;
        float zWriteVal = 1f;
        float dstBlendVal = 0f;
        bool readProps = false;

        if (m.HasProperty("_Surface") || m.HasProperty("_ZWrite") || m.HasProperty("_DstBlend"))
        {
            readProps = true;
            if (m.HasProperty("_Surface")) { hasSurface = true; surfaceVal = m.GetFloat("_Surface"); }
            if (m.HasProperty("_Mode")) modeVal = m.GetFloat("_Mode");
            if (m.HasProperty("_ZWrite")) zWriteVal = m.GetFloat("_ZWrite");
            if (m.HasProperty("_DstBlend")) dstBlendVal = m.GetFloat("_DstBlend");
        }
        else if (probeShader != null)
        {
            // Recover serialized m_Floats even when mobile shader fell back to Hidden/InternalErrorShader
            Shader savedSh = m.shader;
            try
            {
                m.shader = probeShader;
                readProps = true;
                if (m.HasProperty("_Surface")) { hasSurface = true; surfaceVal = m.GetFloat("_Surface"); }
                if (m.HasProperty("_Mode")) modeVal = m.GetFloat("_Mode");
                if (m.HasProperty("_ZWrite")) zWriteVal = m.GetFloat("_ZWrite");
                if (m.HasProperty("_DstBlend")) dstBlendVal = m.GetFloat("_DstBlend");
            }
            finally
            {
                m.shader = savedSh;
            }
        }

        if (hasSurface && surfaceVal >= 0.5f) return true;
        if (modeVal >= 2.0f) return true;
        if (readProps && (zWriteVal < 0.5f || dstBlendVal > 0.5f)) return true;

        // Explicitly opaque materials (e.g. mat_env0001_fixture_waterbottle1_base with queue=2065, _ZWrite=1, _DstBlend=0)
        // must never be forced transparent by object-name substrings like "water" inside "waterbottle".
        if (readProps && m.renderQueue >= 1900 && m.renderQueue < 2700)
            return false;

        if (lowerName.EndsWith("_alpha") || lowerName.EndsWith("_glass") || lowerName.EndsWith("_trans") ||
            lowerName.EndsWith("_transparent") || lowerName.EndsWith("_water") || lowerName.EndsWith("_eff") ||
            lowerName.Contains("_alpha_") || lowerName.Contains("_glass_") || lowerName.Contains("_trans_"))
            return true;
        return false;
    }

    private static bool IsCutoutMaterial(Material m, string lowerName)
    {
        if (m.IsKeywordEnabled("_USE_ALPHA_CLIP") || m.IsKeywordEnabled("_ALPHATEST_ON"))
            return true;
        // Serialized mobile shader keywords stay in shaderKeywords even when the mobile shader falls back to Hidden/InternalErrorShader
        string[] kws = m.shaderKeywords;
        if (kws != null)
        {
            for (int i = 0; i < kws.Length; i++)
            {
                if (kws[i] == "_USE_ALPHA_CLIP" || kws[i] == "_ALPHATEST_ON")
                    return true;
            }
        }
        if (m.HasProperty("_UseAlphaClip") && m.GetFloat("_UseAlphaClip") >= 0.5f)
            return true;
        if (m.renderQueue >= 2400 && m.renderQueue < 2700)
            return true;
        if (lowerName.EndsWith("_tree") || lowerName.Contains("_leaf") || lowerName.Contains("_foliage") || lowerName.Contains("_vine"))
            return true;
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
        if (!_blinkSuppressed && _eyeMats.Count > 0 && _activeEye.blinkEnabled && _activeEye.closeIdx > 0 && _activeEye.closeIdx != _activeEye.openIdx)
        {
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

        for (int i = 0; i < _companions.Count; i++)
        {
            var comp = _companions[i];
            if (comp == null || comp.blinkSuppressed || comp.eyeMats.Count == 0 || !comp.activeEye.blinkEnabled ||
                comp.activeEye.closeIdx <= 0 || comp.activeEye.closeIdx == comp.activeEye.openIdx)
                continue;

            if (comp.isBlinking)
            {
                comp.blinkHold -= dt;
                if (comp.blinkHold <= 0f)
                {
                    comp.isBlinking = false;
                    ApplyEyeIndexToList(comp.eyeMats, comp.activeEye.openIdx);
                    comp.blinkTimer = UnityEngine.Random.Range(2.6f, 5.6f);
                }
            }
            else
            {
                comp.blinkTimer -= dt;
                if (comp.blinkTimer <= 0f)
                {
                    comp.isBlinking = true;
                    comp.blinkHold = 0.13f;
                    ApplyEyeIndexToList(comp.eyeMats, comp.activeEye.closeIdx);
                }
            }
        }
    }

    private void ApplyEyeIndex(int oneBasedIdx)
    {
        ApplyEyeIndexToList(_eyeMats, oneBasedIdx);
    }

    private void ApplyMouthIndex(int oneBasedIdx)
    {
        ApplyMouthIndexToList(_mouthMats, oneBasedIdx);
    }

    private static void ApplyEyeIndexToList(List<Material> eyeMats, int oneBasedIdx)
    {
        if (eyeMats == null) return;
        int e = Mathf.Max(0, oneBasedIdx - 1);
        Vector2 off = new Vector2((e % 4) * 0.25f, -(e / 4) * 0.125f);
        for (int i = 0; i < eyeMats.Count; i++)
        {
            var m = eyeMats[i];
            if (m == null) continue;
            if (m.HasProperty("_BaseMap")) m.SetTextureOffset("_BaseMap", off);
            if (m.HasProperty("_MainTex")) m.SetTextureOffset("_MainTex", off);
        }
    }

    private static void ApplyMouthIndexToList(List<Material> mouthMats, int oneBasedIdx)
    {
        if (mouthMats == null) return;
        int idx = Mathf.Max(0, oneBasedIdx - 1);
        Vector2 off = new Vector2((idx % 4) * 0.25f, -(idx / 4) * 0.25f);
        for (int i = 0; i < mouthMats.Count; i++)
        {
            var m = mouthMats[i];
            if (m == null) continue;
            if (m.HasProperty("_BaseMap")) m.SetTextureOffset("_BaseMap", off);
            if (m.HasProperty("_MainTex")) m.SetTextureOffset("_MainTex", off);
        }
    }
}
