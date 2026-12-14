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
    private void SetupCharacters(MvPlayerContext ctx, Transform charaRoot, MusicVideoLightModel lightModel, MusicVideoModel mvModel)
    {
        var mvData = ctx.mvData;
        var slots = ctx.slots ?? Array.Empty<SlotConfig>();
        var mvInfos = mvData.CharacterInfos ?? Array.Empty<Sekai.Core.CharacterInfo>();
        var charLightData = lightModel != null && lightModel.DirectionalLight != null
            ? new CharacterLightData(lightModel.DirectionalLight)
            : null;

        if (ctx.bindings.ContainsKey("ReflectionColorBlend"))
            ctx.bindings["ReflectionColorBlend"] = charaRoot.gameObject;

        var modelArray = new CharacterModel[slots.Length];
        var heights = new float[slots.Length];
        var heelOffsets = new float[slots.Length];
        var defaultHeelOffsets = new float[slots.Length];

        int mainIdx = 0;
        int insertIdx = 0;

        for (int i = 0; i < slots.Length; i++)
        {
            var s = slots[i];
            int trackCharIdx = s.isInsertCharacter ? insertIdx++ : mainIdx++;
            float heightMeters = Math.Max(1.0f, s.heightCm) * 0.01f;

            CharacterModel cm = AssembleCharacterV2(s, heightMeters, charaRoot, charLightData);
            if (cm == null)
            {
                Debug.LogError($"[MvViewer] Failed to assemble character ({ctx.mvId}) slot {i} (char={s.characterId}, body={s.bodyName}, face={s.faceName})");
                continue;
            }

            cm.gameObject.name = TimelineTrackNames.GetCharacterTrackName(trackCharIdx, s.isInsertCharacter);
            cm.SetupFormation(i);
            cm.SetupHairShadow(s.useHairShadow);
            try { cm.SetupShadowController(); } catch { }
            if (s.isHeelOffset)
            {
                try { cm.SetupHeelOffset(); } catch { }
            }
            try { cm.CalmDownSpringBone(); } catch { }
            try { cm.SetupRenderQueueAndStencil(); } catch { }

            if (cm.ShadowController != null && lightModel != null && lightModel.ShadowLight != null)
            {
                try { cm.ShadowController.SetTargetLight(lightModel.ShadowLight.transform); } catch { }
            }

            SetLayerRecursive(cm.gameObject, LayerID.LiveMV);
            modelArray[i] = cm;
            ctx.characters.Add(cm);

            heights[i] = cm.Height > 0.1f ? cm.Height : heightMeters;
            heelOffsets[i] = cm.HeelOffset;
            defaultHeelOffsets[i] = s.defaultHeelOffset;

            var hair = cm.GetComponentInChildren<SekaiCharacterHair>(true);
            if (hair != null) ctx.hairs.Add(hair);

            foreach (var sm in cm.GetComponentsInChildren<SpringManager>(true))
            {
                if (sm != null)
                {
                    sm.enabled = false;
                    ctx.springManagers.Add(sm);
                }
            }

            string charKey = TimelineTrackNames.GetCharacterTrackName(trackCharIdx, s.isInsertCharacter);
            if (i < mvInfos.Length && mvInfos[i].MotionInfo.MotionType == MotionType.Gender)
            {
                string genderKey = $"Character{i}_{(s.isMale ? "Male" : "Female")}";
                if (ctx.bindings.ContainsKey(genderKey) || ctx.bindings.ContainsKey(genderKey + "_MV"))
                    charKey = genderKey;
            }

            bool isLoadInActive = i < mvInfos.Length && mvInfos[i].IsLoadInActive;

            ctx.bindings[charKey] = cm.gameObject;
            ctx.bindings[charKey + "_MV"] = cm.gameObject;
            ctx.bindings[$"Character{i}_{(s.isMale ? "Male" : "Female")}"] = cm.gameObject;
            ctx.bindings[$"Character{i}_{(s.isMale ? "Male" : "Female")}_MV"] = cm.gameObject;

            ctx.bindings[TimelineTrackNames.GetMeshOffTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            if (cm.ShadowController != null)
                ctx.bindings[cm.ShadowController.name] = cm.ShadowController;
            ctx.bindings[TimelineTrackNames.GetReflectionOffTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            ctx.bindings["ReflectionOff_All"] = cm;
            ctx.bindings[TimelineTrackNames.GetHeelOffsetOffTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            ctx.bindings[TimelineTrackNames.GetHeightOverrideTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            ctx.bindings[TimelineTrackNames.GetWaterEyeTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            ctx.bindings[TimelineTrackNames.GetEyeFlipbookTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            ctx.bindings[TimelineTrackNames.GetDrawCameraSelectTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            ctx.bindings[TimelineTrackNames.GetSpringBoneSlowTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            ctx.bindings[TimelineTrackNames.GetSpringBoneControlTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            ctx.bindings[TimelineTrackNames.GetCharacterWindVolumeTrackName(trackCharIdx, s.isInsertCharacter)] = cm;
            ctx.bindings[TimelineTrackNames.GetCharacterPartsAmbientLight(trackCharIdx, s.isInsertCharacter)] = cm;

            bool isSoloVlHiddenInsert = ctx.mvId != null && ctx.mvId.Length == 6
                && ctx.mvId.StartsWith("3", StringComparison.Ordinal) && s.isInsertCharacter;
            try { cm.UpdateMeshView(!isLoadInActive && !isSoloVlHiddenInsert); } catch { }
            if (isSoloVlHiddenInsert)
                cm.gameObject.SetActive(false);
        }

        SetupMusicItems(ctx, charaRoot, slots, mvInfos, heights, heelOffsets);

        var mvCharModel = new MusicVideoCharacterModel(modelArray, mvInfos);
        if (ctx.isCutIn) mvModel.RegisterCutInCharacterModel(mvCharModel, ctx.cutInIndex);
        else mvModel.RegisterMainCharacterModel(mvCharModel);

        if (ctx.camAdjustment != null && slots.Length > 0)
        {
            try { ctx.camAdjustment.SetCharacterHeight(heights, heelOffsets, defaultHeelOffsets); }
            catch (Exception ex) { Debug.LogWarning($"[MvViewer] CameraAdjustment.SetCharacterHeight warning ({ctx.mvId}): {ex.Message}"); }
        }
        if (ctx.subCamAdjustment != null && slots.Length > 0)
        {
            try { ctx.subCamAdjustment.SetCharacterHeight(heights, heelOffsets, defaultHeelOffsets); }
            catch (Exception ex) { Debug.LogWarning($"[MvViewer] SubCameraAdjustment.SetCharacterHeight warning ({ctx.mvId}): {ex.Message}"); }
        }
    }

    private void RegisterCopyTransforms(MvPlayerContext ctx, Transform searchRoot)
    {
        if (ctx == null || searchRoot == null) return;
        foreach (var ct in searchRoot.GetComponentsInChildren<CopyTransform>(true))
        {
            if (ct == null) continue;
            try
            {
                Transform existingTarget = _copyTransformTargetField != null ? _copyTransformTargetField.GetValue(ct) as Transform : null;
                if (existingTarget == null && _copyTransformParentNameField != null)
                {
                    string nodeName = _copyTransformParentNameField.GetValue(ct) as string;
                    if (!string.IsNullOrEmpty(nodeName))
                    {
                        Transform found = FindTransformByName(ctx.contentRoot != null ? ctx.contentRoot.transform : ctx.root.transform, nodeName);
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
                Debug.LogWarning($"[MvViewer] CopyTransform setup warning ({ctx.mvId}/{ct.name}): {ex.Message}");
            }
            ctx.copyTransforms.Add(ct);
        }
        if (ctx.copyTransforms.Count > 0)
            Debug.Log($"[MvViewer] Registered {ctx.copyTransforms.Count} CopyTransform(s) for {ctx.mvId}");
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

    private void SetupMusicItems(
        MvPlayerContext ctx,
        Transform charaRoot,
        SlotConfig[] slots,
        Sekai.Core.CharacterInfo[] mvInfos,
        float[] heights,
        float[] heelOffsets)
    {
        int count = Math.Min(slots.Length, mvInfos.Length);
        for (int i = 0; i < count; i++)
        {
            var items = mvInfos[i].MusicItemInfos;
            if (items == null || items.Length == 0) continue;
            bool isInsert = slots[i].isInsertCharacter;

            for (int m = 0; m < items.Length; m++)
            {
                var info = items[m];
                if (info.Id <= 0) continue;

                string baseKey = $"MusicItem{i}_{m}";
                string mvKey = baseKey + "_MV";
                string opKey = TimelineTrackNames.GetMusicItemOpacityTrackName(i, m, isInsert);
                string opKeyStd = baseKey + "_Opacity";
                string uvKey = TimelineTrackNames.GetMusicItemUVScrollTrackName(i, m, isInsert);
                string uvKeyStd = baseKey + "_UvScroll";
                string scaleKey = TimelineTrackNames.GetMusicItemScaleOverrideTrackName(i, m);

                if (!ctx.bindings.ContainsKey(baseKey) && !ctx.bindings.ContainsKey(mvKey) && !ctx.bindings.ContainsKey(opKey) && !ctx.bindings.ContainsKey(opKeyStd))
                    continue;

                string itemDir = $"{OnDemandRoot}live_pv/model/music_item/{info.Id:D4}";
                var prefab = LoadAsset<GameObject>(itemDir + "/item.prefab") ?? FindFirstAssetInFolder<GameObject>(itemDir);
                if (prefab == null)
                {
                    Debug.LogWarning($"[MvViewer] Missing MusicItem prefab ({ctx.mvId}) id={info.Id:D4} at {itemDir}");
                    continue;
                }

                var itemGo = Instantiate(prefab, charaRoot);
                itemGo.name = baseKey;
                CloneRendererMaterials(itemGo);

                var mim = itemGo.GetComponent<MusicItemModel>() ?? itemGo.AddComponent<MusicItemModel>();
                try
                {
                    mim.Setup(heights[i] > 0.1f ? heights[i] : 1.58f, heelOffsets[i]);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[MvViewer] MusicItemModel.Setup warning ({ctx.mvId}/{baseKey}): {ex.Message}");
                }
                try { mim.SetUseNonDefaultShader(info.UseNonDefaultShader); } catch { }
                try { mim.FormationId = i; } catch { }
                SetLayerRecursive(itemGo, LayerID.LiveMV);
                try { _musicItemStartMethod?.Invoke(mim, null); } catch { }

                ctx.musicItems.Add(mim);
                ctx.bindings[baseKey] = itemGo;
                ctx.bindings[mvKey] = itemGo;
                ctx.bindings[opKey] = mim;
                ctx.bindings[opKeyStd] = mim;
                ctx.bindings[uvKey] = mim;
                ctx.bindings[uvKeyStd] = mim;
                ctx.bindings[scaleKey] = mim;
            }
        }
    }

    private static void CloneRendererMaterials(GameObject rootObj, HashSet<Material> alreadyCloned = null, List<Material> tracker = null)
    {
        if (rootObj == null) return;
        foreach (var r in rootObj.GetComponentsInChildren<Renderer>(true))
        {
            if (r == null) continue;
            var mats = r.sharedMaterials;
            if (mats == null || mats.Length == 0) continue;
            bool changed = false;
            var cloned = new Material[mats.Length];
            for (int i = 0; i < mats.Length; i++)
            {
                var m = mats[i];
                if (m != null && (alreadyCloned == null || !alreadyCloned.Contains(m)))
                {
                    var inst = Instantiate(m);
                    cloned[i] = inst;
                    alreadyCloned?.Add(inst);
                    tracker?.Add(inst);
                    changed = true;
                }
                else
                {
                    cloned[i] = m;
                }
            }
            if (changed) r.sharedMaterials = cloned;
        }
    }

    private CharacterModel AssembleCharacterV2(SlotConfig s, float heightMeters, Transform parent, CharacterLightData lightData)
    {
        string bodyDir = $"{OnDemandRoot}live_pv/model/characterv2/body/{s.bodyName}/{s.bodyType}/";
        string bodyPrefabName = s.prefabType == 1 ? "sit_body.prefab" : (s.prefabType == 2 ? "guitar_body.prefab" : "body.prefab");
        GameObject bodyPrefab = LoadAsset<GameObject>(bodyDir + bodyPrefabName) ?? LoadAsset<GameObject>(bodyDir + "body.prefab");
        if (bodyPrefab == null)
        {
            Debug.LogError($"[MvViewer] Missing body prefab at {bodyDir}{bodyPrefabName}");
            return null;
        }

        string facePath = $"{OnDemandRoot}live_pv/model/characterv2/face/{s.faceName}/face.prefab";
        GameObject facePrefab = LoadAsset<GameObject>(facePath);
        if (facePrefab == null)
        {
            Debug.LogError($"[MvViewer] Missing face prefab at {facePath}");
            return null;
        }

        var partsGroup = new CharacterModelPartsGroup
        {
            AssetBundleNames = new List<string>
            {
                $"live_pv/model/characterv2/face/{s.faceName}",
                $"live_pv/model/characterv2/body/{s.bodyName}/{s.bodyType}"
            },
            Face = new CharacterModelParts { Prefab = facePrefab },
            Body = new CharacterModelParts { Prefab = bodyPrefab },
        };

        if (!string.IsNullOrEmpty(s.bodyColorBundle))
        {
            string colDir = OnDemandRoot + s.bodyColorBundle + "/";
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
        if (!string.IsNullOrEmpty(s.headName))
        {
            string headPath = $"{OnDemandRoot}live_pv/model/characterv2/head_optional/{s.headName}/optional.prefab";
            var headPrefab = LoadAsset<GameObject>(headPath)
                             ?? LoadAsset<GameObject>($"{OnDemandRoot}live_pv/model/character/head_optional/{s.headName}/optional.prefab");
            if (headPrefab != null)
            {
                partsGroup.Accessory = new CharacterModelParts { Prefab = headPrefab };
                string[] segs = s.headName.Split('/');
                accessoryPart = segs.Length > 0 ? segs[segs.Length - 1] : "";
                if (!string.IsNullOrEmpty(s.headColorBundle))
                {
                    string hColDir = OnDemandRoot + s.headColorBundle + "/";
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

        var faceGo = Instantiate(facePrefab, parent);
        var bodyGo = Instantiate(bodyPrefab, parent);

        // CRITICAL: Clone all body, face, and accessory materials per character slot!
        // CharacterModel.SetupFormation(i) writes _CharacterId & Stencil onto sharedMaterial, and
        // SetupFaceShadowAction() writes per-head lighting vectors onto Face.SharedMaterial.
        // Without per-slot cloning, duplicate characters or synced Insert slots (e.g. mv_0767)
        // overwrite Main slots' face _CharacterId with an Insert slot's dark/red ambient light!
        var clonedSet = new HashSet<Material>();
        CloneRendererMaterials(faceGo, clonedSet);
        CloneRendererMaterials(bodyGo, clonedSet);

        var cm = bodyGo.AddComponent<CharacterModel>();
        GameObject tempHolder = null;
        try
        {
            if (partsGroup.Accessory != null && partsGroup.Accessory.Prefab != null)
            {
                tempHolder = new GameObject("TempHeadHolder");
                tempHolder.SetActive(false);
                GameObject tempHead = Instantiate(partsGroup.Accessory.Prefab, tempHolder.transform);
                CloneRendererMaterials(tempHead, clonedSet);
                partsGroup.Accessory.Prefab = tempHead;
            }
            ModelUtility.CreateCharacterGameObject(cm, bodyGo, faceGo, partsGroup, accessoryPart, heightMeters, combineMesh: false);
        }
        finally
        {
            if (tempHolder != null) Destroy(tempHolder);
        }
        CloneRendererMaterials(bodyGo, clonedSet);

        var anim = bodyGo.GetComponent<Animator>();
        if (anim != null)
        {
            anim.Rebind();
            anim.Update(0f);
        }

        Color skin0 = ParseHexColor(s.skinColor, new Color(1f, 0.96f, 0.91f));
        Color skin1 = ParseHexColor(s.skinShadow1, new Color(0.95f, 0.71f, 0.80f));
        Color skin2 = ParseHexColor(s.skinShadow2, new Color(0.91f, 0.51f, 0.65f));

        cm.Setup(
            s.characterId,
            new CharacterSetupSignals(s.isHeelOffset),
            heightMeters,
            lightData,
            new[] { skin0, skin1, skin2 }
        );

        return cm;
    }

    private void SetupPenlight(MvPlayerContext ctx, Transform penRoot, MusicVideoModel mvModel)
    {
        int pid = ctx.mvData.StageInfo.PenlightInfo.Id;
        if (pid <= 0) return;
        string penPath = $"{OnDemandRoot}live_pv/model/penlight/{pid:D4}/penlight.prefab";
        var prefab = LoadAsset<GameObject>(penPath);
        if (prefab == null) return;

        var go = Instantiate(prefab, penRoot, false);
        go.name = "Penlight";
        var param = go.GetComponent<PenlightParameter>();
        if (param != null)
        {
            try { param.Initialize(); } catch { }
        }
        foreach (var t in go.GetComponentsInChildren<Transform>(true))
            ctx.bindings[t.name] = t.gameObject;
        ctx.bindings["penlight"] = go;
        SetLayerRecursive(go, LayerID.LiveMV);
        var penModel = new MusicVideoPenlightModel(go);
        if (ctx.isCutIn) mvModel.RegisterCutInPenlightModel(penModel, ctx.cutInIndex);
        else mvModel.RegisterMainPenlightModel(penModel);
    }
}
