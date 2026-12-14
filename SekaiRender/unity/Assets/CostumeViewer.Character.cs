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
    private readonly List<Material> _clonedMaterials = new List<Material>();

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

    // =========================================================================
    // Live Character Assembly & Official Costume-Setting Animation
    // =========================================================================
    private void UnloadCurrentCharacter()
    {
        if (_animGraphValid)
        {
            try { _animGraph.Destroy(); } catch { }
            _animGraphValid = false;
        }
        _clipMotionIntro = _clipMotionLoop = _clipFaceIntro = _clipFaceLoop = null;
        _playingMotionIntro = _playingFaceIntro = false;
        _springManagers.Clear();
        _hairs.Clear();

        if (_character != null)
        {
            try { _character.DisposeSpringManagers(); } catch { }
            Destroy(_character.gameObject);
            _character = null;
        }

        // Destroy any leftover children under stageRoot
        if (_stageRoot != null)
        {
            for (int i = _stageRoot.childCount - 1; i >= 0; i--)
                Destroy(_stageRoot.GetChild(i).gameObject);
        }

        for (int i = 0; i < _clonedMaterials.Count; i++)
        {
            if (_clonedMaterials[i] != null)
                Destroy(_clonedMaterials[i]);
        }
        _clonedMaterials.Clear();
    }

    private void SyncCharacterBundles(string[] desiredFiles)
    {
        var desired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (desiredFiles != null)
        {
            foreach (string raw in desiredFiles)
            {
                if (string.IsNullOrEmpty(raw) || !File.Exists(raw)) continue;
                string full = Path.GetFullPath(raw);
                if (_coreBundlesByPath.ContainsKey(full)) continue;
                desired.Add(full);
            }
        }

        // Unload only character bundles no longer needed by the new outfit
        var toUnload = new List<string>();
        foreach (var kv in _charBundlesByPath)
        {
            if (!desired.Contains(kv.Key))
                toUnload.Add(kv.Key);
        }
        foreach (string path in toUnload)
        {
            var ab = _charBundlesByPath[path];
            _charBundlesByPath.Remove(path);
            if (ab != null)
            {
                try { ab.Unload(true); } catch { }
            }
        }

        // Load newly needed character/costume/motion bundles
        foreach (string path in desired)
        {
            if (_charBundlesByPath.ContainsKey(path)) continue;
            var ab = AssetBundle.LoadFromFile(path);
            if (ab != null)
            {
                _charBundlesByPath[path] = ab;
                RebindBundleMaterials(ab);
            }
            else
            {
                Debug.LogWarning($"[CostumeViewer] Failed to load bundle: {path}");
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

    private void LoadCharacterFromRequest(CostumeLoadRequest req)
    {
        if (req == null) return;
        _isSwapping = true;
        try
        {
            bool charChanged = _currentCharacterId != req.characterId;
            if (!charChanged && !req.playReaction && _animGraphValid)
            {
                _resumeExistingAnim = true;
                _savedPlayingMotionIntro = _playingMotionIntro;
                _savedPlayingFaceIntro = _playingFaceIntro;
                _savedMotionTime = _motionPlayable.IsValid() ? _motionPlayable.GetTime() : 0.0;
                _savedFaceTime = _facePlayable.IsValid() ? _facePlayable.GetTime() : 0.0;
                _savedMotionIntroElapsed = _motionIntroElapsed;
                _savedFaceIntroElapsed = _faceIntroElapsed;
            }
            else
            {
                _resumeExistingAnim = false;
                _savedPlayingMotionIntro = false;
                _savedPlayingFaceIntro = false;
                _savedMotionTime = 0.0;
                _savedFaceTime = 0.0;
                _savedMotionIntroElapsed = 0.0;
                _savedFaceIntroElapsed = 0.0;
            }
            _currentCharacterId = req.characterId;
            _enableSpringBones = req.enableSpringBones;

            if (req.coreBundleFiles != null && req.coreBundleFiles.Length > 0)
                LoadCoreBundles(req.coreBundleFiles);

            UnloadCurrentCharacter();

            var allCharFiles = new List<string>();
            if (req.bundleFiles != null) allCharFiles.AddRange(req.bundleFiles);
            if (!string.IsNullOrEmpty(req.motionBundlePath)) allCharFiles.Add(req.motionBundlePath);
            SyncCharacterBundles(allCharFiles.ToArray());

            float heightMeters = Mathf.Max(1.0f, req.heightCm) * 0.01f;
            _currentHeightMeters = heightMeters;

            string bodyDir = $"{OnDemandRoot}live_pv/model/characterv2/body/{req.bodyName}/{req.bodyType}/";
            GameObject bodyPrefab = LoadAsset<GameObject>(bodyDir + "body.prefab");
            string facePath = $"{OnDemandRoot}live_pv/model/characterv2/face/{req.faceName}/face.prefab";
            GameObject facePrefab = LoadAsset<GameObject>(facePath);

            if (bodyPrefab == null || facePrefab == null)
            {
                Debug.LogError($"[CostumeViewer] Missing prefab body={bodyPrefab != null} ({bodyDir}) face={facePrefab != null} ({facePath})");
                return;
            }

            var partsGroup = new CharacterModelPartsGroup
            {
                AssetBundleNames = new List<string>
                {
                    $"live_pv/model/characterv2/face/{req.faceName}",
                    $"live_pv/model/characterv2/body/{req.bodyName}/{req.bodyType}",
                },
                Face = new CharacterModelParts { Prefab = facePrefab },
                Body = new CharacterModelParts { Prefab = bodyPrefab },
            };

            if (!string.IsNullOrEmpty(req.bodyColorBundle))
            {
                string colDir = OnDemandRoot + req.bodyColorBundle + "/";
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
            if (!string.IsNullOrEmpty(req.headName))
            {
                string headPath = $"{OnDemandRoot}live_pv/model/characterv2/head_optional/{req.headName}/optional.prefab";
                var headPrefab = LoadAsset<GameObject>(headPath)
                                 ?? LoadAsset<GameObject>($"{OnDemandRoot}live_pv/model/character/head_optional/{req.headName}/optional.prefab");
                if (headPrefab != null)
                {
                    partsGroup.Accessory = new CharacterModelParts { Prefab = headPrefab };
                    string[] segs = req.headName.Split('/');
                    accessoryPart = segs.Length > 0 ? segs[segs.Length - 1] : "";
                    if (!string.IsNullOrEmpty(req.headColorBundle))
                    {
                        string hColDir = OnDemandRoot + req.headColorBundle + "/";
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

            var faceGo = Instantiate(facePrefab, _stageRoot);
            var bodyGo = Instantiate(bodyPrefab, _stageRoot);

            var clonedSet = new HashSet<Material>();
            CloneRendererMaterials(faceGo, clonedSet, _clonedMaterials);
            CloneRendererMaterials(bodyGo, clonedSet, _clonedMaterials);

            var cm = bodyGo.AddComponent<CharacterModel>();
            GameObject tempHolder = null;
            try
            {
                if (partsGroup.Accessory != null && partsGroup.Accessory.Prefab != null)
                {
                    tempHolder = new GameObject("TempHeadHolder");
                    tempHolder.SetActive(false);
                    GameObject tempHead = Instantiate(partsGroup.Accessory.Prefab, tempHolder.transform);
                    CloneRendererMaterials(tempHead, clonedSet, _clonedMaterials);
                    partsGroup.Accessory.Prefab = tempHead;
                }
                ModelUtility.CreateCharacterGameObject(cm, bodyGo, faceGo, partsGroup, accessoryPart, heightMeters, combineMesh: false);
            }
            finally
            {
                if (tempHolder != null) Destroy(tempHolder);
            }
            CloneRendererMaterials(bodyGo, clonedSet, _clonedMaterials);

            var anim = bodyGo.GetComponent<Animator>();
            if (anim != null)
            {
                anim.Rebind();
                anim.Update(0f);
            }

            Color skin0 = ParseHexColor(req.skinColor, new Color(1f, 0.96f, 0.91f));
            Color skin1 = ParseHexColor(req.skinShadow1, new Color(0.95f, 0.71f, 0.80f));
            Color skin2 = ParseHexColor(req.skinShadow2, new Color(0.91f, 0.51f, 0.65f));

            cm.Setup(
                req.characterId,
                new CharacterSetupSignals(req.isHeelOffset),
                heightMeters,
                _charLightData,
                new[] { skin0, skin1, skin2 }
            );
            cm.SetupFormation(0);
            cm.SetupHairShadow(req.useHairShadow);
            try { cm.SetupShadowController(); } catch { }
            if (req.isHeelOffset)
            {
                try { cm.SetupHeelOffset(); } catch { }
            }
            try { cm.SetupRenderQueueAndStencil(); } catch { }
            try { cm.UpdateMeshView(true); } catch { }
            foreach (var smr in cm.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (smr == null) continue;
                smr.shadowCastingMode = ShadowCastingMode.Off;
                smr.receiveShadows = false;
            }

            SetLayerRecursive(cm.gameObject, LayerID.LiveMV);
            _character = cm;

            foreach (var h in cm.GetComponentsInChildren<SekaiCharacterHair>(true))
            {
                if (h != null) _hairs.Add(h);
            }
            foreach (var sm in cm.GetComponentsInChildren<SpringManager>(true))
            {
                if (sm != null)
                {
                    sm.enabled = false;
                    _springManagers.Add(sm);
                }
            }

            SetupCostumeSettingAnimations(anim, req.motionBundlePath, req.playReaction);
            _springCalmFrames = 3;

            if (charChanged && !string.IsNullOrEmpty(req.cameraPreset))
                ApplyCameraPreset(req.cameraPreset, immediate: false);

            Debug.Log($"[CostumeViewer] Loaded char={req.characterId} body={req.bodyName} face={req.faceName} head={req.headName} springs={_springManagers.Count}");
        }
        finally
        {
            _isSwapping = false;
        }
    }

    private void SetupCostumeSettingAnimations(Animator anim, string motionBundlePath, bool playReaction)
    {
        if (anim == null || string.IsNullOrEmpty(motionBundlePath) || !File.Exists(motionBundlePath))
            return;

        string full = Path.GetFullPath(motionBundlePath);
        if (!_charBundlesByPath.TryGetValue(full, out var ab) || ab == null)
            return;

        var clips = ab.LoadAllAssets<AnimationClip>();
        if (clips == null || clips.Length == 0) return;

        _clipMotionIntro = _clipMotionLoop = _clipFaceIntro = _clipFaceLoop = null;
        for (int i = 0; i < clips.Length; i++)
        {
            var c = clips[i];
            if (c == null) continue;
            string n = c.name.ToLowerInvariant();
            if (n == "motion") _clipMotionIntro = c;
            else if (n == "motion_loop") _clipMotionLoop = c;
            else if (n == "face") _clipFaceIntro = c;
            else if (n == "face_loop") _clipFaceLoop = c;
        }

        if (_clipMotionLoop == null) _clipMotionLoop = _clipMotionIntro;
        if (_clipFaceLoop == null) _clipFaceLoop = _clipFaceIntro;
        if (_clipMotionLoop == null && _clipFaceLoop == null) return;

        // PlayableGraph with 2 layers:
        // Layer 0 = full-body costume_setting motion (override)
        // Layer 1 = facial blendshapes (additive so it never resets Layer 0 body bones to A-pose)
        anim.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        _animGraph = PlayableGraph.Create("CostumeSettingGraph");
        _animGraph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
        var mixer = AnimationLayerMixerPlayable.Create(_animGraph, 2);

        bool wantMotionIntro = _resumeExistingAnim ? _savedPlayingMotionIntro : playReaction;
        var startMotion = (wantMotionIntro && _clipMotionIntro != null) ? _clipMotionIntro : _clipMotionLoop;
        if (startMotion != null)
        {
            _motionPlayable = AnimationClipPlayable.Create(_animGraph, startMotion);
            _motionPlayable.SetApplyFootIK(false);
            if (_resumeExistingAnim && _savedMotionTime > 0.0 && startMotion.length > 0.01f)
            {
                double tM = wantMotionIntro ? Math.Min(_savedMotionTime, startMotion.length - 0.02) : (_savedMotionTime % startMotion.length);
                _motionPlayable.SetTime(Math.Max(0.0, tM));
            }
            _animGraph.Connect(_motionPlayable, 0, mixer, 0);
            mixer.SetInputWeight(0, 1f);
            _playingMotionIntro = wantMotionIntro && _clipMotionIntro != null && _clipMotionIntro != _clipMotionLoop;
            _motionIntroElapsed = (_resumeExistingAnim && _playingMotionIntro) ? _savedMotionIntroElapsed : 0.0;
        }

        bool wantFaceIntro = _resumeExistingAnim ? _savedPlayingFaceIntro : playReaction;
        var startFace = (wantFaceIntro && _clipFaceIntro != null) ? _clipFaceIntro : _clipFaceLoop;
        if (startFace != null)
        {
            _facePlayable = AnimationClipPlayable.Create(_animGraph, startFace);
            _facePlayable.SetApplyFootIK(false);
            if (_resumeExistingAnim && _savedFaceTime > 0.0 && startFace.length > 0.01f)
            {
                double tF = wantFaceIntro ? Math.Min(_savedFaceTime, startFace.length - 0.02) : (_savedFaceTime % startFace.length);
                _facePlayable.SetTime(Math.Max(0.0, tF));
            }
            _animGraph.Connect(_facePlayable, 0, mixer, 1);
            mixer.SetLayerAdditive(1, true);
            mixer.SetInputWeight(1, 1f);
            _playingFaceIntro = wantFaceIntro && _clipFaceIntro != null && _clipFaceIntro != _clipFaceLoop;
            _faceIntroElapsed = (_resumeExistingAnim && _playingFaceIntro) ? _savedFaceIntroElapsed : 0.0;
        }

        var output = AnimationPlayableOutput.Create(_animGraph, "CostumeAnimOutput", anim);
        output.SetSourcePlayable(mixer);
        _animGraph.Play();
        _animGraph.Evaluate(_resumeExistingAnim ? 0.0f : 0.05f);
        _animGraphValid = true;
    }

    private void ResetAllBlendShapes()
    {
        if (_character == null) return;
        foreach (var smr in _character.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (smr == null || smr.sharedMesh == null) continue;
            int cnt = smr.sharedMesh.blendShapeCount;
            for (int i = 0; i < cnt; i++)
                smr.SetBlendShapeWeight(i, 0f);
        }
    }

    private void ReplayReactionMotion()
    {
        if (_character == null) return;
        var anim = _character.GetComponent<Animator>();
        if (anim == null || (_clipMotionIntro == null && _clipMotionLoop == null)) return;

        if (_animGraphValid)
        {
            try { _animGraph.Destroy(); } catch { }
            _animGraphValid = false;
        }

        // Clear any stale mid-blink / facial blendshape weights from face_loop before starting face intro
        ResetAllBlendShapes();
        anim.Rebind();
        anim.Update(0f);

        anim.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        _animGraph = PlayableGraph.Create("CostumeSettingGraph");
        _animGraph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
        var mixer = AnimationLayerMixerPlayable.Create(_animGraph, 2);

        var mClip = _clipMotionIntro ?? _clipMotionLoop;
        if (mClip != null)
        {
            _motionPlayable = AnimationClipPlayable.Create(_animGraph, mClip);
            _motionPlayable.SetApplyFootIK(false);
            _animGraph.Connect(_motionPlayable, 0, mixer, 0);
            mixer.SetInputWeight(0, 1f);
            _playingMotionIntro = _clipMotionIntro != null && _clipMotionIntro != _clipMotionLoop;
            _motionIntroElapsed = 0.0;
        }

        var fClip = _clipFaceIntro ?? _clipFaceLoop;
        if (fClip != null)
        {
            _facePlayable = AnimationClipPlayable.Create(_animGraph, fClip);
            _facePlayable.SetApplyFootIK(false);
            _animGraph.Connect(_facePlayable, 0, mixer, 1);
            mixer.SetLayerAdditive(1, true);
            mixer.SetInputWeight(1, 1f);
            _playingFaceIntro = _clipFaceIntro != null && _clipFaceIntro != _clipFaceLoop;
            _faceIntroElapsed = 0.0;
        }

        var output = AnimationPlayableOutput.Create(_animGraph, "CostumeAnimOutput", anim);
        output.SetSourcePlayable(mixer);
        _animGraph.Play();
        _animGraph.Evaluate(0.05f);
        _animGraphValid = true;
        _motionPaused = false;
    }

    private void UpdateAnimationState(float dt)
    {
        if (!_animGraphValid || _motionPaused) return;

        if (_playingMotionIntro && _clipMotionIntro != null && _clipMotionLoop != null)
        {
            _motionIntroElapsed += dt;
            if (_motionIntroElapsed >= _clipMotionIntro.length)
            {
                SwitchGraphLayerClip(0, _clipMotionLoop, ref _motionPlayable);
                _playingMotionIntro = false;
            }
        }
        else if (!_playingMotionIntro && _clipMotionLoop != null && _motionPlayable.IsValid() && _clipMotionLoop.length > 0.01f)
        {
            double t = _motionPlayable.GetTime();
            if (t >= _clipMotionLoop.length)
                _motionPlayable.SetTime(t % _clipMotionLoop.length);
        }

        if (_playingFaceIntro && _clipFaceIntro != null && _clipFaceLoop != null)
        {
            _faceIntroElapsed += dt;
            if (_faceIntroElapsed >= _clipFaceIntro.length)
            {
                SwitchGraphLayerClip(1, _clipFaceLoop, ref _facePlayable);
                _playingFaceIntro = false;
            }
        }
        else if (!_playingFaceIntro && _clipFaceLoop != null && _facePlayable.IsValid() && _clipFaceLoop.length > 0.01f)
        {
            double t = _facePlayable.GetTime();
            if (t >= _clipFaceLoop.length)
                _facePlayable.SetTime(t % _clipFaceLoop.length);
        }

        _animGraph.Evaluate(dt);
    }

    private void SwitchGraphLayerClip(int layerIndex, AnimationClip newClip, ref AnimationClipPlayable slot)
    {
        if (!_animGraphValid || newClip == null) return;
        var output = (AnimationPlayableOutput)_animGraph.GetOutput(0);
        var mixer = (AnimationLayerMixerPlayable)output.GetSourcePlayable();
        if (slot.IsValid())
        {
            _animGraph.Disconnect(mixer, layerIndex);
            slot.Destroy();
        }
        slot = AnimationClipPlayable.Create(_animGraph, newClip);
        slot.SetApplyFootIK(false);
        _animGraph.Connect(slot, 0, mixer, layerIndex);
        mixer.SetInputWeight(layerIndex, 1f);
    }

}
