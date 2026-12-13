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
    private void SetupCamera(MvPlayerContext ctx, Transform camRoot, MusicVideoModel mvModel)
    {
        var mvData = ctx.mvData;
        var camPrefab = Resources.Load<GameObject>("Core/Common/Camera/MainCamera_MV");
        if (camPrefab == null)
        {
            throw new InvalidOperationException("Missing Resources/Core/Common/Camera/MainCamera_MV.prefab");
        }
        var mainCamRootObj = Instantiate(camPrefab, camRoot, true);
        mainCamRootObj.name = "MainCamera_MV";

        ctx.cam = mainCamRootObj.GetComponentInChildren<Camera>(true);
        if (ctx.cam == null)
            throw new InvalidOperationException("MainCamera_MV prefab has no Camera component");

        var camData = ctx.cam.GetUniversalAdditionalCameraData();
        if (camData != null)
        {
            camData.renderPostProcessing = false;
            camData.requiresDepthTexture = mvData.StageInfo.EnableLensFlare || mvData.StageInfo.EnableHeightFog;
            camData.antialiasingQuality = AntialiasingQuality.High;
            camData.SetRenderer(5); // SekaiRendererLive
        }

        try { ctx.cam.gameObject.AddComponent<Sekai.Rendering.Components.EnablePostEffectToCameraDecoration>(); } catch { }

        ctx.postEffect = mainCamRootObj.GetComponentInChildren<PostEffectV2>(true);
        if (ctx.postEffect != null)
        {
            try
            {
                ctx.postEffect.Setup(mvData.PostEffectInfo, RenderingQuality.High);
                ctx.postEffect.Reset();
                ctx.postEffect.SetAntiAliasing(AntialiasingMode.SubpixelMorphologicalAntiAliasing);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MvViewer] PostEffectV2.Setup warning ({ctx.mvId}): {ex.Message}");
            }
        }

        ctx.cam.cullingMask = LayerID.GetMVMainCameraLayerMask();
        ctx.cam.targetTexture = null;

        SetLayerRecursive(mainCamRootObj, LayerID.LiveMV);
        ctx.bindings[mainCamRootObj.name] = mainCamRootObj;
        ctx.bindings["MainCamera"] = mainCamRootObj;

        if (ctx.postEffect != null)
        {
            foreach (string peTrack in PostEffectTrackNames)
                ctx.bindings[peTrack] = ctx.postEffect;
        }

        if (mvData.CameraInfo.HasCameraDecoration)
        {
            string decoPath = $"{OnDemandRoot}live_pv/model/camera_decoration/{ctx.mvId}/decoration.prefab";
            var decoPrefab = LoadAsset<GameObject>(decoPath);
            if (decoPrefab != null)
            {
                var decoObj = Instantiate(decoPrefab, camRoot, false);
                decoObj.name = "CameraDecoration";
                var cd = decoObj.GetComponent<CameraDecoration>() ?? decoObj.AddComponent<CameraDecoration>();
                cd.Setup(ctx.cam);
                SetLayerRecursive(decoObj, LayerID.CameraProp);
                // Solo Virtual Live (30xxxx) camera decorations include a SubCamera LiveMonitor quad
                // whose Virtual Live feed is not driven by standard 3DMV timelines (renders solid white).
                if (ctx.mvId != null && ctx.mvId.Length == 6 && ctx.mvId.StartsWith("3", StringComparison.Ordinal))
                {
                    foreach (var mon in decoObj.GetComponentsInChildren<LiveMonitor>(true))
                    {
                        if (mon != null) mon.gameObject.SetActive(false);
                    }
                }
                ctx.bindings[decoObj.name] = decoObj;
                foreach (var tmp in decoObj.GetComponentsInChildren<TextMeshPro>(true))
                {
                    if (tmp.name.StartsWith("TextOverwrite", StringComparison.Ordinal))
                        ctx.bindings[tmp.gameObject.name] = tmp;
                }
            }
        }

        if (mvData.PostEffectInfo.EnableMeshFlarePara)
        {
            var texData = FindFirstAssetInFolder<MeshFlareParaTexData>($"{OnDemandRoot}live_pv/model/mesh_flare_para/textures/{ctx.mvId}");
            var flarePrefab = LoadAsset<GameObject>($"{OnDemandRoot}live_pv/model/mesh_flare_para/common/meshflarepara.prefab")
                           ?? FindFirstAssetInFolder<GameObject>($"{OnDemandRoot}live_pv/model/mesh_flare_para/common")
                           ?? Resources.Load<GameObject>("Core/Common/MeshFlarePara/MeshFlareParaController")
                           ?? Resources.Load<GameObject>("Core/Common/MeshFlareParaController");
            if (texData != null && flarePrefab != null)
            {
                var flareObj = Instantiate(flarePrefab, camRoot, false);
                var ctrl = flareObj.GetComponent<MeshFlareParaController>();
                if (ctrl != null)
                {
                    try
                    {
                        ctrl.Setup(ctx.cam, texData.Texture2Ds);
                        SetLayerRecursive(flareObj, LayerID.MainCamera);
                        ctx.meshFlare = ctrl;
                        ctx.bindings["MeshFlareParaTrack"] = ctrl;
                        var mfShader = Shader.Find("Sekai/Live/MeshFlarePara");
                        Debug.Log($"[MvViewer] MeshFlarePara ready ({ctx.mvId}): textures={texData.Texture2Ds?.Length ?? 0}, shaderSupported={(mfShader != null && mfShader.isSupported)}");
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning($"[MvViewer] MeshFlarePara.Setup warning ({ctx.mvId}): {ex.Message}");
                    }
                }
            }
        }

        ctx.camAdjustment = mainCamRootObj.GetComponent<CameraAdjustment>();
        var mainCamModel = new MusicVideoCameraModel.MusicVideoMainCameraModel(ctx.cam, ctx.camAdjustment);

        MusicVideoCameraModel.MusicVideoSubCameraModel subCamModel = null;
        bool isSoloVl = ctx.mvId != null && ctx.mvId.Length == 6 && ctx.mvId.StartsWith("3", StringComparison.Ordinal);
        if (mvData.CameraInfo.UseSubCamera && !isSoloVl)
        {
            var subCamPrefab = Resources.Load<GameObject>("Core/Common/Camera/SubCamera");
            if (subCamPrefab != null)
            {
                try
                {
                    var subCamRootObj = Instantiate(subCamPrefab, camRoot, false);
                    subCamRootObj.name = "SubCamera";
                    var subCamComp = subCamRootObj.GetComponentInChildren<SubCamera>(true);
                    if (subCamComp != null)
                    {
                        subCamComp.Setup(10);
                        subCamComp.ApplyCulling(LayerID.GetMVSubCameraLayerMask());
                        subCamComp.Quality = RenderingQuality.High;

                        var lmm = Sekai.Rendering.Utility.System.SingletonMonoBehaviour<LiveMonitorManager>.Instance;
                        if (lmm != null)
                        {
                            if (lmm.subCameraRenderTexture == null)
                                lmm.CreateSubCameraRenderTexture(mvData.CameraInfo.SubCameraResolution, mvData.CameraInfo.SubCameraCustomWidth, mvData.CameraInfo.SubCameraCustomHeight);
                            subCamComp.CurrentCamera.targetTexture = lmm.subCameraRenderTexture;
                            lmm.Begin();
                        }

                        SetLayerRecursive(subCamRootObj, LayerID.LiveMV);
                        ctx.subCam = subCamComp;
                        ctx.subCamAdjustment = subCamRootObj.GetComponent<CameraAdjustment>();
                        ctx.bindings["SubCamera"] = subCamRootObj;
                        subCamModel = new MusicVideoCameraModel.MusicVideoSubCameraModel(subCamComp, ctx.subCamAdjustment);
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[MvViewer] SubCamera setup warning ({ctx.mvId}): {ex.Message}");
                }
            }
        }

        var wrappedCamModel = new MusicVideoCameraModel(mainCamModel, subCamModel);
        if (ctx.isCutIn) mvModel.RegisterCutInCameraModel(wrappedCamModel, ctx.cutInIndex);
        else mvModel.RegisterMainCameraModel(wrappedCamModel);
    }

    private MusicVideoLightModel SetupLights(MvPlayerContext ctx, Transform lightRoot, MusicVideoModel mvModel)
    {
        var mvData = ctx.mvData;
        int charCount = ctx.slots != null ? ctx.slots.Length : (mvData.CharacterInfos != null ? mvData.CharacterInfos.Length : 0);

        SekaiGlobalSettings globalSettings = null;
        try
        {
            globalSettings = GraphicsUtility.CreateGlobalSettings(lightRoot);
            if (globalSettings != null)
            {
                globalSettings.name = "SekaiGlobalSettings";
                globalSettings.Quality = SekaiGlobalSettings.GraphicsQuality.High;
                ctx.bindings["GlobalSettings"] = globalSettings.gameObject;
                ctx.bindings["SekaiGlobalSettings"] = globalSettings.gameObject;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[MvViewer] GlobalSettings warning ({ctx.mvId}): {ex.Message}"); }

        SekaiAmbientLight ambient = null;
        try
        {
            ambient = GraphicsUtility.CreateAmbientLight(lightRoot);
            if (ambient != null)
            {
                ambient.name = "AmbientLight";
                ctx.bindings["AmbientLight"] = ambient.gameObject;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[MvViewer] AmbientLight warning ({ctx.mvId}): {ex.Message}"); }

        SekaiDirectionalLight dirLight = null;
        try
        {
            dirLight = GraphicsUtility.CreateDirectionalLight(lightRoot);
            if (dirLight != null)
            {
                dirLight.name = "DirectionalLight";
                ctx.bindings["DirectionalLight"] = dirLight.gameObject;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[MvViewer] DirectionalLight warning ({ctx.mvId}): {ex.Message}"); }

        SekaiGlobalSpotLight spotLight = null;
        try
        {
            spotLight = GraphicsUtility.CreateGlobalSpotLight(lightRoot);
            if (spotLight != null)
            {
                spotLight.name = "GlobalSpotLight";
                ctx.bindings["GlobalSpotLight"] = spotLight;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[MvViewer] GlobalSpotLight warning ({ctx.mvId}): {ex.Message}"); }

        SekaiGlobalCharacterShadowLight shadowLight = null;
        try
        {
            shadowLight = GraphicsUtility.CreateGlobalCharacterShadowLight(lightRoot);
            if (shadowLight != null)
            {
                shadowLight.name = "SekaiGlobalCharacterShadowLight";
                ctx.bindings[shadowLight.name] = shadowLight.gameObject;
            }
        }
        catch (Exception ex) { Debug.LogWarning($"[MvViewer] ShadowLight warning ({ctx.mvId}): {ex.Message}"); }

        int lightSlots = Math.Min(charCount, 12);
        var ambArray = new SekaiCharacterAmbientLight[lightSlots];
        var rimArray = new SekaiCharacterRimLight[lightSlots];
        int mainIdx = 0;
        int insertIdx = 0;
        for (int i = 0; i < lightSlots; i++)
        {
            bool isInsert = (ctx.slots != null && i < ctx.slots.Length)
                ? ctx.slots[i].isInsertCharacter
                : (mvData.CharacterInfos != null && i < mvData.CharacterInfos.Length && mvData.CharacterInfos[i].IsInsertCharacter);
            int trackNum = isInsert ? insertIdx++ : mainIdx++;

            try
            {
                var cal = GraphicsUtility.CreateCharacterAmbientLight(i, lightRoot);
                if (cal != null)
                {
                    cal.name = TimelineTrackNames.GetCharacterAmbientLightName(trackNum, isInsert);
                    cal.FormationId = i;
                    ambArray[i] = cal;
                    ctx.bindings[cal.name] = cal.gameObject;
                }
            }
            catch (Exception ex) { Debug.LogWarning($"[MvViewer] CharAmbient[{i}] warning ({ctx.mvId}): {ex.Message}"); }

            try
            {
                var crl = GraphicsUtility.CreateCharacterRimLight(lightRoot);
                if (crl != null)
                {
                    crl.name = TimelineTrackNames.GetCharacterRimLightName(trackNum, isInsert);
                    crl.Setup(i, ctx.cam);
                    rimArray[i] = crl;
                    ctx.bindings[crl.name] = crl.gameObject;
                }
            }
            catch (Exception ex) { Debug.LogWarning($"[MvViewer] CharRim[{i}] warning ({ctx.mvId}): {ex.Message}"); }
        }

        // Water caustics flipbook projector (matches LightNode.OnLoad -> SetupFlipBookProjectorUtility.SetupFlipBook)
        ctx.enableWaterCaustics = mvData.StageInfo.EnableWaterCaustics;
        if (ctx.enableWaterCaustics)
        {
            try
            {
                var wcPrefab = FindFirstAssetInFolder<GameObject>($"{OnDemandRoot}live_pv/model/water_caustics");
                if (wcPrefab != null)
                {
                    var wcObj = Instantiate(wcPrefab, lightRoot, true);
                    var proj = wcObj.GetComponent<SekaiGlobalFlipBookProjector>();
                    if (proj != null)
                    {
                        proj.name = "WaterCausticsProjector";
                        proj.Setup();
                        ctx.waterCaustics = proj;
                        ctx.bindings["WaterCausticsProjector"] = proj.gameObject;
                        SekaiGlobalFlipBookProjector.SetFlipBookActive(true);
                        Debug.Log($"[MvViewer] WaterCausticsProjector ready ({ctx.mvId})");
                    }
                    else
                    {
                        ctx.enableWaterCaustics = false;
                        SekaiGlobalFlipBookProjector.SetFlipBookActive(false);
                    }
                }
                else
                {
                    ctx.enableWaterCaustics = false;
                    SekaiGlobalFlipBookProjector.SetFlipBookActive(false);
                }
            }
            catch (Exception ex)
            {
                ctx.enableWaterCaustics = false;
                Debug.LogWarning($"[MvViewer] WaterCausticsProjector warning ({ctx.mvId}): {ex.Message}");
            }
        }
        else if (!ctx.isCutIn)
        {
            SekaiGlobalFlipBookProjector.SetFlipBookActive(false);
        }

        var lightModel = new MusicVideoLightModel(globalSettings, ambient, dirLight, spotLight, rimArray, ambArray, shadowLight, null, null);
        if (ctx.isCutIn) mvModel.RegisterCutInLightModel(lightModel, ctx.cutInIndex);
        else mvModel.RegisterMainLightModel(lightModel);
        return lightModel;
    }

    private void SetupStage(MvPlayerContext ctx, Transform stageRoot, MusicVideoData parentMvData, MusicVideoLightModel lightModel, MusicVideoModel mvModel)
    {
        var mvData = ctx.mvData;
        var stageInfo = mvData.StageInfo;
        bool inherit = stageInfo.InheritStage && parentMvData != null;

        int stageId = inherit ? parentMvData.StageInfo.Id : stageInfo.Id;
        bool skipBaseStage = stageInfo.SkipBaseStageLoad;
        bool enableLensFlare = inherit ? (parentMvData.StageInfo.EnableLensFlare || stageInfo.EnableLensFlare) : stageInfo.EnableLensFlare;
        bool enableHeightFog = inherit ? (parentMvData.StageInfo.EnableHeightFog || stageInfo.EnableHeightFog) : stageInfo.EnableHeightFog;
        ctx.enablePlanarReflection = stageInfo.EnablePlanarReflection;
        ctx.enablePlanarReflectionSorting = stageInfo.EnablePlanarReflectionSorting;
        ctx.enableEffectDistortion = inherit ? (parentMvData.StageInfo.EnableEffectDistortion || stageInfo.EnableEffectDistortion) : stageInfo.EnableEffectDistortion;

        var slots = ctx.slots ?? Array.Empty<SlotConfig>();
        var mvInfos = mvData.CharacterInfos ?? Array.Empty<Sekai.Core.CharacterInfo>();
        int adjustCount = Math.Min(slots.Length, mvInfos.Length);
        var adjustDatas = new CharacterAdjuster.CharacterAdjustData[adjustCount];
        for (int i = 0; i < adjustCount; i++)
        {
            adjustDatas[i] = new CharacterAdjuster.CharacterAdjustData(slots[i].characterId, Math.Max(100f, slots[i].heightCm));
        }

        var overrideTexDict = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
        if (inherit && parentMvData.StageInfo.OverrideTexture)
        {
            foreach (var kv in LoadOverrideTextureDict($"{OnDemandRoot}live_pv/model/stage_override_texture/{_cfg.mvId}"))
                overrideTexDict[kv.Key] = kv.Value;
        }
        if (stageInfo.OverrideTexture)
        {
            foreach (var kv in LoadOverrideTextureDict($"{OnDemandRoot}live_pv/model/stage_override_texture/{ctx.mvId}"))
                overrideTexDict[kv.Key] = kv.Value;
        }
        if (stageInfo.OverrideAdditionalStageTexture && stageInfo.AdditionalOverrideTextureMusicVideoIds != null)
        {
            for (int a = 0; a < stageInfo.AdditionalOverrideTextureMusicVideoIds.Length; a++)
            {
                int addId = stageInfo.AdditionalOverrideTextureMusicVideoIds[a];
                if (addId <= 0) continue;
                foreach (var kv in LoadOverrideTextureDict($"{OnDemandRoot}live_pv/model/stage_override_texture/{addId:D4}"))
                {
                    if (!overrideTexDict.ContainsKey(kv.Key))
                        overrideTexDict[kv.Key] = kv.Value;
                }
            }
        }

        GameObject stageObj = null;
        if (stageId > 0 && !skipBaseStage)
        {
            string stagePath = $"{OnDemandRoot}live_pv/model/stage/{stageId:D4}/stage.prefab";
            var prefab = LoadAsset<GameObject>(stagePath);
            if (prefab != null)
            {
                stageObj = Instantiate(prefab, stageRoot, false);
                stageObj.name = "Stage";
                if (overrideTexDict.Count > 0)
                    ApplyStageOverrideTextures(stageObj, overrideTexDict);
                try { CharacterAdjuster.AdjustGameObjects(stageObj, adjustDatas, true); } catch { }
                SetLayerRecursive(stageObj, LayerID.LiveMV);
                ctx.bindings[stageObj.name] = stageObj;
                ctx.bindings["stage"] = stageObj;
                int unusedSelectIdx = 0;
                // StageNode only binds StageObjDrawCameraSelectTrack on StageDecorations, never base Stage
                BindStageControlGroups(ctx, stageObj, bindDrawSelect: false, ref unusedSelectIdx);
            }
            else
            {
                Debug.LogWarning($"[MvViewer] Stage prefab missing ({ctx.mvId}): {stagePath}");
            }
        }

        if (enableLensFlare)
        {
            try
            {
                var lfPrefab = Resources.Load<GameObject>("live_pv/model/sekai_lens_flare/presets/manager_preset/LensFlareManager");
                if (lfPrefab != null)
                {
                    Transform lfParent = stageObj != null ? stageObj.transform : stageRoot;
                    var lfObj = Instantiate(lfPrefab, lfParent, true);
                    var atlasGo = FindFirstAssetInFolder<GameObject>($"{OnDemandRoot}live_pv/model/sekai_lens_flare/presets/mega_presets/mega_atlas");
                    var atlas = atlasGo != null ? atlasGo.GetComponent<ProFlareAtlas>() : null;
                    var lfMgr = lfObj.GetComponent<LensFlareManager>();
                    if (lfMgr != null)
                    {
                        if (atlas != null) lfMgr.FlareAtlas = atlas;
                        lfMgr.Setup();
                    }
                    SetLayerRecursive(lfObj, LayerID.LiveMV);
                }
            }
            catch (Exception ex) { Debug.LogWarning($"[MvViewer] LensFlareManager warning ({ctx.mvId}): {ex.Message}"); }
        }

        if (enableHeightFog)
        {
            try
            {
                var fogPrefab = LoadAsset<GameObject>($"{OnDemandRoot}live_pv/model/height_fog/{ctx.mvId}/heightfog.prefab")
                             ?? FindFirstAssetInFolder<GameObject>($"{OnDemandRoot}live_pv/model/height_fog/{ctx.mvId}");
                if (fogPrefab == null && inherit)
                {
                    fogPrefab = LoadAsset<GameObject>($"{OnDemandRoot}live_pv/model/height_fog/{_cfg.mvId}/heightfog.prefab")
                             ?? FindFirstAssetInFolder<GameObject>($"{OnDemandRoot}live_pv/model/height_fog/{_cfg.mvId}");
                }
                if (fogPrefab != null)
                {
                    var fogObj = Instantiate(fogPrefab, stageRoot);
                    fogObj.name = "HeightFog";
                    var fogCtrl = fogObj.GetComponent<HeightFogController>();
                    if (fogCtrl != null)
                    {
                        Transform dirLightTf = (lightModel != null && lightModel.DirectionalLight != null)
                            ? lightModel.DirectionalLight.transform
                            : null;
                        fogCtrl.Setup(ctx.cam, dirLightTf);
                        ctx.bindings["HeightFog"] = fogCtrl;
                        ctx.bindings[fogObj.name] = fogCtrl;
                    }
                    fogObj.layer = LayerID.MainCamera;
                }
            }
            catch (Exception ex) { Debug.LogWarning($"[MvViewer] HeightFog warning ({ctx.mvId}): {ex.Message}"); }
        }

        var decoList = new List<GameObject>();
        int drawSelectIdx = 0;
        var decos = stageInfo.StageDecorationInfos;
        if (decos != null)
        {
            InstantiateStageDecorations(ctx, stageRoot, decos, 0, overrideTexDict, adjustDatas, decoList, ref drawSelectIdx);
        }
        if (inherit && parentMvData.StageInfo.StageDecorationInfos != null)
        {
            InstantiateStageDecorations(ctx, stageRoot, parentMvData.StageInfo.StageDecorationInfos, decoList.Count, overrideTexDict, adjustDatas, decoList, ref drawSelectIdx);
        }

        if (ctx.enablePlanarReflection)
        {
            WaterSurfaceController waterCtrl = stageObj != null ? stageObj.GetComponentInChildren<WaterSurfaceController>(true) : null;
            if (waterCtrl == null)
            {
                foreach (var d in decoList)
                {
                    waterCtrl = d.GetComponentInChildren<WaterSurfaceController>(true);
                    if (waterCtrl != null) break;
                }
            }
            if (waterCtrl != null)
                ctx.bindings["WaterSurface"] = waterCtrl;
        }

        RegisterCopyTransforms(ctx, stageRoot);

        var stageModel = new MusicVideoStageModel(stageObj, decoList.ToArray(), null);
        if (ctx.isCutIn) mvModel.RegisterCutInStageModel(stageModel, ctx.cutInIndex);
        else mvModel.RegisterMainStageModel(stageModel);
    }

    private void InstantiateStageDecorations(
        MvPlayerContext ctx,
        Transform stageRoot,
        StageDecorationInfo[] decos,
        int baseIndex,
        Dictionary<string, Texture2D> overrideTexDict,
        CharacterAdjuster.CharacterAdjustData[] adjustDatas,
        List<GameObject> decoList,
        ref int drawSelectIdx)
    {
        for (int i = 0; i < decos.Length; i++)
        {
            int did = decos[i].Id;
            if (did <= 0) continue;
            string decoPath = $"{OnDemandRoot}live_pv/model/stage_decoration/{did:D4}/decoration.prefab";
            var prefab = LoadAsset<GameObject>(decoPath);
            if (prefab != null)
            {
                int slotIdx = baseIndex + i;
                var go = Instantiate(prefab, stageRoot, false);
                go.name = $"StageDecoration{slotIdx}";
                if (overrideTexDict != null && overrideTexDict.Count > 0)
                    ApplyStageOverrideTextures(go, overrideTexDict);
                try { CharacterAdjuster.AdjustGameObjects(go, adjustDatas, true); } catch { }
                SetLayerRecursive(go, LayerID.LiveMV);
                ctx.bindings[go.name] = go;
                if (slotIdx == 0) ctx.bindings["StageDecoration"] = go;
                BindStageControlGroups(ctx, go, bindDrawSelect: true, ref drawSelectIdx);
                decoList.Add(go);
            }
            else
            {
                Debug.LogWarning($"[MvViewer] StageDecoration prefab missing ({ctx.mvId}): {decoPath}");
            }
        }
    }

    private static void BindStageControlGroups(MvPlayerContext ctx, GameObject rootObj, bool bindDrawSelect, ref int drawSelectIdx)
    {
        foreach (var tmp in rootObj.GetComponentsInChildren<TextMeshPro>(true))
        {
            if (tmp.name.StartsWith("TypeWriter", StringComparison.Ordinal) || tmp.name.StartsWith("TextOverwrite", StringComparison.Ordinal))
                ctx.bindings[tmp.gameObject.name] = tmp;
        }
        if (bindDrawSelect)
        {
            var selectCtrls = rootObj.GetComponentsInChildren<StageObjDrawCameraSelectController>(true);
            for (int i = 0; i < selectCtrls.Length; i++)
            {
                ctx.bindings["StageObjDrawCameraSelectTrack" + drawSelectIdx] = selectCtrls[i];
                drawSelectIdx++;
            }
        }
        foreach (var cg in rootObj.GetComponentsInChildren<ControlGroupBase>(true))
            ctx.bindings[cg.name] = cg;
    }

    private static Dictionary<string, Texture2D> LoadOverrideTextureDict(string folderPath)
    {
        var dict = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
        if (_useRuntimeBundles)
        {
            string prefix = NormalizeBundleFolderPrefix(folderPath);
            foreach (var kv in _bundleAssetIndex)
            {
                if (!kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var tex = kv.Value.bundle.LoadAsset<Texture2D>(kv.Value.exactName);
                if (tex != null && !dict.ContainsKey(tex.name))
                    dict[tex.name] = tex;
            }
            return dict;
        }
#if UNITY_EDITOR
        string trimmed = folderPath.TrimEnd('/');
        if (AssetDatabase.IsValidFolder(trimmed))
        {
            foreach (string g in AssetDatabase.FindAssets("t:Texture2D", new[] { trimmed }))
            {
                var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(AssetDatabase.GUIDToAssetPath(g));
                if (tex != null && !dict.ContainsKey(tex.name))
                    dict[tex.name] = tex;
            }
        }
#endif
        return dict;
    }

    private static void ApplyStageOverrideTextures(GameObject rootObj, Dictionary<string, Texture2D> overrideDict)
    {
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
}
