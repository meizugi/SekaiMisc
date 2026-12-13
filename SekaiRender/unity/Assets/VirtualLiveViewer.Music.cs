using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Sekai;
using Sekai.Core;
using Sekai.Core.Graphics;
using Sekai.Core.Live;
using Sekai.Core.Rendering;
using Sekai.Core.Setup3DUtility;
using Sekai.Live;
using Sekai.Scripts.Live.Common;
using Sekai.Timeline.Common;
using Sekai.VirtualLive;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.Rendering.Universal;
using UnityEngine.Timeline;

public partial class VirtualLiveViewer
{
    // =========================================================================
    // Music & Connect Live Chapter (PlayableDirector + 6-Bundle TimelineAssets)
    // =========================================================================
    private void SetupTimelineChapter(VlChapterConfig ch)
    {
        bool isConnect = ch.kind == "connect_music";

        // Spawn characters with exact per-slot formation index for standard VL music.
        // For Connect Live (streaming_live), real-time character mocap was SSE-streamed and is absent from
        // CDN timelines, so skip spawning static T-pose mannequins and play the full stage/lighting/audio show cleanly.
        if (!isConnect && ch.characters != null)
        {
            int n = ch.characters.Length;
            for (int i = 0; i < n; i++)
            {
                var cm = BuildCharacterV2(ch.characters[i], _charRoot.transform, i);
                if (cm == null) continue;
                cm.gameObject.name = TimelineTrackNames.GetCharacterTrackName(i, false);
                cm.transform.localPosition = Vector3.zero;
                cm.transform.localRotation = Quaternion.identity;
                _musicChars.Add(cm);
            }
        }

        // Instantiate official MainCamera_MV prefab for [C] Stage Director Cam (falls back to clean camera)
        GameObject dirCamRoot = null;
        var mvCamPrefab = Resources.Load<GameObject>("Core/Common/Camera/MainCamera_MV");
        if (mvCamPrefab != null)
        {
            dirCamRoot = Instantiate(mvCamPrefab, _charRoot.transform, false);
            dirCamRoot.name = "MainCamera_MV";
            _directorCam = dirCamRoot.GetComponentInChildren<Camera>(true);
            _directorPostEffect = dirCamRoot.GetComponentInChildren<PostEffectV2>(true);
        }
        if (_directorCam == null)
        {
            dirCamRoot = new GameObject("VLDirectorCamera");
            dirCamRoot.transform.SetParent(_charRoot.transform, false);
            _directorCam = dirCamRoot.AddComponent<Camera>();
            _directorCam.fieldOfView = 45f;
            _directorCam.nearClipPlane = 0.05f;
            _directorCam.farClipPlane = 500f;
        }
        _directorCam.clearFlags = CameraClearFlags.SolidColor;
        _directorCam.backgroundColor = new Color(0.03f, 0.04f, 0.08f, 1f);
        _directorCam.cullingMask = ~0;
        var dUrp = _directorCam.GetComponent<UniversalAdditionalCameraData>() ?? _directorCam.gameObject.AddComponent<UniversalAdditionalCameraData>();
        dUrp.renderPostProcessing = false;
        dUrp.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
        dUrp.antialiasingQuality = AntialiasingQuality.High;
        dUrp.requiresDepthTexture = true;
        if (_directorPostEffect != null)
        {
            try
            {
                dUrp.SetRenderer(5);
                _directorPostEffect.Setup(default, RenderingQuality.High);
                _directorPostEffect.Reset();
                _directorPostEffect.SetAntiAliasing(AntialiasingMode.SubpixelMorphologicalAntiAliasing);
                _directorPostEffect.enabled = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[VirtualLiveViewer] DirectorCam PostEffectV2.Setup warning: {ex.Message}");
                try { dUrp.SetRenderer(0); } catch { }
            }
        }
        _directorCam.enabled = false;

        // Build EXACT Timeline binding dictionary (ZERO off-by-one shift, ZERO gender clobbering!)
        var bindings = new Dictionary<string, UnityEngine.Object>(StringComparer.OrdinalIgnoreCase);
        if (_mainStageObj != null)
        {
            bindings["Stage"] = _mainStageObj;
            foreach (var cg in _mainStageObj.GetComponentsInChildren<ControlGroupBase>(true))
                bindings[cg.name] = cg;
        }
        for (int i = 0; i < _stageDecoObjs.Count; i++)
        {
            bindings[$"StageDecoration{i}"] = _stageDecoObjs[i];
            if (i == 0) bindings["StageDecoration"] = _stageDecoObjs[i];
            foreach (var cg in _stageDecoObjs[i].GetComponentsInChildren<ControlGroupBase>(true))
                bindings[cg.name] = cg;
        }
        if (_musicExtensionObj != null)
        {
            bindings["MusicExtension"] = _musicExtensionObj;
            foreach (var cg in _musicExtensionObj.GetComponentsInChildren<ControlGroupBase>(true))
                bindings[cg.name] = cg;
        }

        // Bind WaterCausticsProjector (SekaiGlobalFlipBookProjector) if present on stage or in bundles
        _waterCaustics = _stageRoot != null ? _stageRoot.GetComponentInChildren<SekaiGlobalFlipBookProjector>(true) : null;
        if (_waterCaustics != null)
        {
            try { _waterCaustics.Setup(); } catch { }
            bindings["WaterCausticsProjector"] = _waterCaustics;
        }
        int spawnedItems = 0;
        for (int i = 0; i < _musicChars.Count; i++)
        {
            var cm = _musicChars[i];
            var cfg = (ch.characters != null && i < ch.characters.Length) ? ch.characters[i] : null;
            bool isMale = cfg != null && cfg.isMale;
            string baseKey = TimelineTrackNames.GetCharacterTrackName(i, false); // Character0, Character1...
            bindings[baseKey] = cm.gameObject;
            bindings[baseKey + "_MV"] = cm.gameObject;
            bindings[baseKey + (isMale ? "_Male" : "_Female")] = cm.gameObject;
            bindings[baseKey + (isMale ? "_Male_MV" : "_Female_MV")] = cm.gameObject;
            bindings[$"Water Eye Track {i}"] = cm;
            bindings[$"Spring Bone Control Track {i}"] = cm;

            // Spawn MusicItemModel instruments/props (guitars, bass, drums, mics, etc.) matching MusicVideoManager.BindObjects
            if (cfg != null && cfg.musicItems != null && cfg.musicItems.Length > 0)
            {
                float heightMeters = Mathf.Max(1.0f, cfg.heightCm) * 0.01f;
                for (int m = 0; m < cfg.musicItems.Length; m++)
                {
                    var mi = cfg.musicItems[m];
                    if (mi == null || mi.id <= 0) continue;
                    string itemDir = $"{OnDemandRoot}live_pv/model/music_item/{mi.id:D4}";
                    var itemPrefab = LoadAsset<GameObject>(itemDir + "/item.prefab") ?? FindFirstAssetInFolder<GameObject>(itemDir);
                    if (itemPrefab == null)
                    {
                        Debug.LogWarning($"[VirtualLiveViewer] Missing MusicItem prefab id={mi.id:D4} at {itemDir}");
                        continue;
                    }
                    string itemKey = $"MusicItem{i}_{m}";
                    var itemGo = Instantiate(itemPrefab, _charRoot.transform, false);
                    itemGo.name = itemKey;
                    var itemCloned = new HashSet<Material>();
                    CloneCharacterMaterials(itemGo, itemCloned);
                    RebindObjectMaterials(itemGo);

                    var mim = itemGo.GetComponent<MusicItemModel>() ?? itemGo.AddComponent<MusicItemModel>();
                    try { mim.FormationId = i; } catch { }
                    try { mim.Setup(heightMeters, cm.HeelOffset); } catch (Exception ex) { Debug.LogWarning($"[VirtualLiveViewer] MusicItem.Setup({itemKey}): {ex.Message}"); }
                    try { mim.SetUseNonDefaultShader(mi.useNonDefaultShader); } catch { }
                    SetLayerRecursive(itemGo, LayerID.LiveMV);
                    try { _musicItemStartMethod?.Invoke(mim, null); } catch { }

                    _musicItems.Add(mim);
                    spawnedItems++;
                    bindings[itemKey] = itemGo;
                    // Do NOT bind MusicItem*_MV in Virtual Live free-roam mode: those 3DMV-only MeshEnable clips
                    // hide drums/keyboards during 3DMV camera cutaways when the audience can still see the whole stage!
                    bindings[itemKey + "_Opacity"] = mim;
                    bindings[itemKey + "_UvScroll"] = mim;
                    bindings[TimelineTrackNames.GetMusicItemScaleOverrideTrackName(i, m)] = mim;
                }
            }
        }
        if (spawnedItems > 0)
            Debug.Log($"[VirtualLiveViewer] Spawned {spawnedItems} MusicItem(s) for '{ch.title}'.");
        RegisterCopyTransforms(_charRoot.transform, _chapterRoot.transform);

        if (isConnect)
        {
            if (_renderGlobalSettings != null) bindings["GlobalSettings"] = _renderGlobalSettings;
            if (_renderStageAmbientLight != null) bindings["StageAmbientLight"] = _renderStageAmbientLight;
            for (int i = 0; i < _renderCharAmbientLights.Count; i++)
                bindings[$"CharacterAmbientLight{i}"] = _renderCharAmbientLights[i];
        }
        else
        {
            if (_sekaiGlobalSettings != null)
            {
                bindings["GlobalSettings"] = _sekaiGlobalSettings.gameObject;
                bindings["SekaiGlobalSettings"] = _sekaiGlobalSettings.gameObject;
            }
            if (_ambientLight != null)
            {
                bindings["AmbientLight"] = _ambientLight.gameObject;
                bindings["StageAmbientLight"] = _ambientLight.gameObject;
            }
        }
        if (_dirLight != null) bindings["DirectionalLight"] = _dirLight.gameObject;
        if (_spotLight != null) bindings["GlobalSpotLight"] = _spotLight;
        if (_shadowLight != null)
        {
            bindings["SekaiGlobalCharacterShadowLight"] = _shadowLight.gameObject;
            bindings["SekaiGlobalCharacterShadowLight_VL"] = _shadowLight.gameObject;
        }
        if (_flareLight != null) bindings["FlareLight"] = _flareLight.gameObject;

        for (int i = 0; i < _charAmbientLights.Count; i++)
        {
            var go = _charAmbientLights[i].gameObject;
            bindings[TimelineTrackNames.GetCharacterAmbientLightName(i, false)] = go;
            bindings[$"CharacterAmbientLight{i}"] = go;
        }
        for (int i = 0; i < _rimLights.Count; i++)
        {
            var go = _rimLights[i].gameObject;
            bindings[TimelineTrackNames.GetCharacterRimLightName(i, false)] = go;
            if (i == 0) bindings["CharacterRimLight"] = go;
        }
        for (int i = 0; i < _stagePointLights.Count; i++)
            bindings[$"StagePointLight{i}"] = _stagePointLights[i];

        bindings["MainCamera"] = dirCamRoot;
        bindings["Camera"] = dirCamRoot;
        if (_directorPostEffect != null)
        {
            string[] peTracks = {
                "Sekai Dof Track", "Legacy Bloom Track", "Light Overlay Track", "Incident Light Track",
                "Saturation Track", "Fade Out Track", "Vignette Track", "Lut Track"
            };
            for (int i = 0; i < peTracks.Length; i++)
                bindings[peTracks[i]] = _directorPostEffect;
        }

        // Collect all timeline bundles (all 6 base 3DMV/VL bundles + optional V2 VL override OR Connect Live timeline)
        var tlBundleList = new List<string>();
        if (ch.timelineBundles != null && ch.timelineBundles.Length > 0)
            tlBundleList.AddRange(ch.timelineBundles);
        else if (!string.IsNullOrEmpty(ch.timelineBundle))
            tlBundleList.Add(ch.timelineBundle);

        // Check if any VL timeline override bundle already embeds its own character_timeline (LiveState.cs:133)
        bool vlHasCharTimeline = false;
        for (int bIdx = 0; bIdx < tlBundleList.Count; bIdx++)
        {
            string normPath = tlBundleList[bIdx].Replace('\\', '/').ToLowerInvariant();
            if (!normPath.Contains("virtual_live/timeline/")) continue;
            var tlAb = GetLoadedBundle(tlBundleList[bIdx]);
            if (tlAb == null) continue;
            var tls = tlAb.LoadAllAssets<TimelineAsset>();
            for (int t = 0; t < tls.Length; t++)
            {
                if (tls[t] != null && tls[t].name.Equals("character_timeline", StringComparison.OrdinalIgnoreCase))
                {
                    vlHasCharTimeline = true;
                    break;
                }
            }
        }

        bool hasCameraTrack = false;
        double maxTimelineDur = 0.0;
        double charTimelineDur = 0.0;
        // Track Animators already driven by an earlier PlayableDirector (e.g. live_pv/timeline/{mk}/character).
        // In Unity, binding a second PlayableDirector's AnimationTrack (such as VL override vrl_clip_meshenable_*)
        // onto the same Animator detaches the first director's AnimationPlayableOutput and freezes all bone/instrument motion!
        var primaryBoundAnimators = new HashSet<Animator>();
        _mutedDuplicateTracks.Clear();

        for (int bIdx = 0; bIdx < tlBundleList.Count; bIdx++)
        {
            string normPath = tlBundleList[bIdx].Replace('\\', '/').ToLowerInvariant();
            if (vlHasCharTimeline && normPath.EndsWith("/character", StringComparison.Ordinal))
                continue;

            var tlAb = GetLoadedBundle(tlBundleList[bIdx]);
            if (tlAb == null) continue;
            var timelines = tlAb.LoadAllAssets<TimelineAsset>();
            for (int tIdx = 0; tIdx < timelines.Length; tIdx++)
            {
                var tl = timelines[tIdx];
                if (tl == null) continue;
                var dirGo = new GameObject($"Director_{bIdx}_{tl.name}");
                dirGo.transform.SetParent(_chapterRoot.transform, false);
                var pd = dirGo.AddComponent<PlayableDirector>();
                pd.playOnAwake = false;
                pd.timeUpdateMode = DirectorUpdateMode.Manual;
                pd.playableAsset = tl;

                bool isEffectTl = tl.name.IndexOf("effect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  normPath.EndsWith("/effect", StringComparison.Ordinal);
                bool isCharTl = tl.name.IndexOf("character", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                normPath.EndsWith("/character", StringComparison.Ordinal);

                var thisDirectorAnimators = new HashSet<Animator>();
                foreach (var output in tl.outputs)
                {
                    var track = output.sourceObject as TrackAsset;
                    if (track == null) continue;
                    string tname = track.name ?? "";
                    if (tname.Equals("MainCamera", StringComparison.OrdinalIgnoreCase) || tname.Equals("Camera", StringComparison.OrdinalIgnoreCase))
                        hasCameraTrack = true;

                    // Pre-rebind embedded particle/effect/mesh prefabs BEFORE RebuildGraph instantiates them
                    if (track is Sekai.LivePerformance.EffectTrack effTrack)
                    {
                        foreach (var clip in effTrack.GetClips())
                        {
                            var ec = clip.asset as Sekai.LivePerformance.EffectClip;
                            if (ec != null && ec.template != null && ec.template.prefab != null)
                                RebindObjectMaterials(ec.template.prefab);
                        }
                    }
                    else if (track is LiveEffectTrack liveEffTrack)
                    {
                        foreach (var clip in liveEffTrack.GetClips())
                        {
                            var lec = clip.asset as LiveEffectClip;
                            if (lec != null && lec.template != null && lec.template.prefab != null)
                                RebindObjectMaterials(lec.template.prefab);
                        }
                    }
                    else if (track is Sekai.LivePerformance.MeshTrack meshTrack)
                    {
                        foreach (var clip in meshTrack.GetClips())
                        {
                            var mc = clip.asset as Sekai.LivePerformance.MeshClip;
                            if (mc != null && mc.template != null && mc.template.prefab != null)
                                RebindObjectMaterials(mc.template.prefab);
                        }
                    }

                    if (bindings.TryGetValue(tname, out var target) && target != null)
                    {
                        var bindObj = ResolveTrackBindingObject(output.outputTargetType, target);
                        if (bindObj is Animator animTarget)
                        {
                            if (primaryBoundAnimators.Contains(animTarget))
                            {
                                // Do not let a secondary director (e.g. VL override meshenable track) detach an earlier director's Animator!
                                if (!track.muted)
                                {
                                    track.muted = true;
                                    _mutedDuplicateTracks.Add(track);
                                }
                                continue;
                            }
                            thisDirectorAnimators.Add(animTarget);
                        }
                        if (bindObj != null)
                            pd.SetGenericBinding(track, bindObj);
                    }
                    else if (_directorPostEffect != null && output.outputTargetType != null &&
                             output.outputTargetType.IsAssignableFrom(_directorPostEffect.GetType()))
                    {
                        pd.SetGenericBinding(track, _directorPostEffect);
                    }
                }

                if (isEffectTl)
                {
                    try
                    {
                        var effMgr = dirGo.AddComponent<LiveEffectTimelineManager>();
                        effMgr.IsSwitchExecutable = false;
                        effMgr.Setup(false, -1);
                    }
                    catch { }
                }

                try
                {
                    pd.RebuildGraph();

                    // Bind clip targets/parents BEFORE Play() so MeshBehaviour.targetScale is Vector3.one
                    // even if a MeshClip starts at t=0.0 (matching MusicVideoManager.BindClipObjects)
                    foreach (var output in tl.outputs)
                    {
                        if (output.sourceObject is Sekai.LivePerformance.EffectTrack effTrack)
                        {
                            _activeEffectTracks.Add(effTrack);
                            foreach (var clip in effTrack.GetClips())
                            {
                                var ec = clip.asset as Sekai.LivePerformance.EffectClip;
                                if (ec == null) continue;
                                var eb = ec.Behaviour;
                                if (eb != null)
                                {
                                    Transform effParent = (_stageRoot != null) ? _stageRoot.transform : _chapterRoot.transform;
                                    if (eb.characterID >= 0 && eb.characterID < _musicChars.Count && _musicChars[eb.characterID] != null && _musicChars[eb.characterID].PositionNote != null)
                                        effParent = _musicChars[eb.characterID].PositionNote;
                                    try { eb.SetParent(effParent); } catch { }
                                }
                                if (ec.EffectObject != null)
                                {
                                    RebindObjectMaterials(ec.EffectObject);
                                    SetLayerRecursive(ec.EffectObject, LayerID.LiveMV);
                                }
                            }
                        }
                        else if (output.sourceObject is Sekai.LivePerformance.MeshTrack meshTrack)
                        {
                            foreach (var clip in meshTrack.GetClips())
                            {
                                var mc = clip.asset as Sekai.LivePerformance.MeshClip;
                                if (mc == null || mc.Behaviour == null) continue;
                                var mb = mc.Behaviour;
                                Transform meshTarget = (_stageRoot != null) ? _stageRoot.transform : _chapterRoot.transform;
                                if (mb.characterID >= 0 && mb.characterID < _musicChars.Count && _musicChars[mb.characterID] != null && _musicChars[mb.characterID].PositionNote != null)
                                    meshTarget = _musicChars[mb.characterID].PositionNote;
                                try { mb.SetTarget(meshTarget, Vector3.one); } catch { }
                                if (_meshBehaviourGoField != null)
                                {
                                    var meshGo = _meshBehaviourGoField.GetValue(mb) as GameObject;
                                    if (meshGo != null)
                                    {
                                        RebindObjectMaterials(meshGo);
                                        SetLayerRecursive(meshGo, LayerID.LiveMV);
                                    }
                                }
                            }
                        }
                    }

                    // CRITICAL: Play() on a DirectorUpdateMode.Manual director fires OnGraphStart()
                    // on AmbientLightMixerBehaviour & FogMixerBehaviour while keeping time 100% manual!
                    pd.Play();
                    pd.time = 0.0;
                    pd.Evaluate();
                    _directors.Add(pd);
                    primaryBoundAnimators.UnionWith(thisDirectorAnimators);
                    if (tl.duration > maxTimelineDur) maxTimelineDur = tl.duration;
                    if (isCharTl && tl.duration > charTimelineDur) charTimelineDur = tl.duration;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[VirtualLiveViewer] Director '{tl.name}' init warning: {ex.Message}");
                }
            }
        }

        // Sweep any embedded/runtime materials instantiated by timelines or particle prefabs (e.g. 0133_001)
        RebindAllLoadedMaterials();

        if (!hasCameraTrack && dirCamRoot != null)
        {
            Destroy(dirCamRoot);
            _directorCam = null;
            _directorPostEffect = null;
        }

        var mainClip = LoadWavCached(ch.audioPath);
        if (mainClip != null && _musicSource != null)
        {
            _musicSource.Stop();
            _musicSource.clip = mainClip;
            _musicSource.time = 0f;
            _musicSource.volume = _muted ? 0f : _volume;
            _musicSource.Play();
            if (mainClip.length > 1f) _duration = mainClip.length;
            Debug.Log($"[VirtualLiveViewer] Music audio ready: '{Path.GetFileName(ch.audioPath)}' len={mainClip.length:F2}s playing={_musicSource.isPlaying} vol={_musicSource.volume:F2}");
        }
        else
        {
            Debug.LogWarning($"[VirtualLiveViewer] Music audio unavailable: path='{ch.audioPath}'");
            if (charTimelineDur > 1.0)
                _duration = (float)charTimelineDur;
            else if (maxTimelineDur > 1.0)
                _duration = (float)maxTimelineDur;
        }

        var audClip = LoadWavCached(ch.audienceAudioPath);
        if (audClip != null && _audienceSource != null)
        {
            _audienceSource.clip = audClip;
            _audienceSource.time = 0f;
            _audienceSource.Play();
        }
    }

    private static UnityEngine.Object ResolveTrackBindingObject(Type targetType, UnityEngine.Object candidate)
    {
        if (candidate == null) return null;
        if (targetType == null || targetType.IsInstanceOfType(candidate)) return candidate;
        var go = candidate as GameObject ?? (candidate as Component)?.gameObject;
        if (go == null) return null;
        if (targetType == typeof(GameObject)) return go;
        if (typeof(Component).IsAssignableFrom(targetType))
        {
            var comp = go.GetComponent(targetType) ?? go.GetComponentInChildren(targetType, true);
            if (comp != null) return comp;
            if (targetType == typeof(Animator)) return go.AddComponent<Animator>();
        }
        return null;
    }

    private void UpdateTimelinePlayback(float t, float dt, bool isSeek)
    {
        if (!isSeek && !_paused && _musicSource != null && _musicSource.clip != null)
        {
            if (!_musicSource.isPlaying && _time < _musicSource.clip.length - 0.15f)
            {
                ResumeAudioSource(_musicSource, _time, allowLoop: false);
            }
            else if (_musicSource.isPlaying)
            {
                float audioT = _musicSource.time;
                if (Mathf.Abs(audioT - _time) > 0.12f)
                    _time = audioT;
                t = _time;
            }
        }
        else if (isSeek)
        {
            if (_musicSource != null && _musicSource.clip != null)
            {
                _musicSource.time = Mathf.Clamp(t, 0f, Mathf.Max(0f, _musicSource.clip.length - 0.05f));
                if (!_paused && !_musicSource.isPlaying) _musicSource.Play();
            }
            if (_audienceSource != null && _audienceSource.clip != null)
            {
                _audienceSource.time = Mathf.Clamp(t, 0f, Mathf.Max(0f, _audienceSource.clip.length - 0.05f));
                if (!_paused && !_audienceSource.isPlaying) _audienceSource.Play();
            }
        }

        for (int i = 0; i < _directors.Count; i++)
        {
            var pd = _directors[i];
            if (pd == null) continue;
            try
            {
                pd.time = t;
                pd.Evaluate();
            }
            catch { }
        }

        // Bridge Connect Live SekaiRenderPipeline lighting tracks -> active URP lighting rig
        if (_chapter != null && _chapter.kind == "connect_music")
        {
            if (_renderStageAmbientLight != null && _ambientLight != null)
            {
                Color c = _renderStageAmbientLight.AmbientColor;
                float inten = _renderStageAmbientLight.Intensity;
                // Keep concert hall readable if RenderAmbientLightTrack is un-keyed at (0,0,0)
                if (c.r + c.g + c.b < 0.05f || inten < 0.05f)
                {
                    _ambientLight.AmbientColor = new Color(0.45f, 0.48f, 0.56f, 1f);
                    _ambientLight.Intensity = 1f;
                }
                else
                {
                    _ambientLight.AmbientColor = c;
                    _ambientLight.Intensity = Mathf.Clamp(inten, 0.25f, 2f);
                }
            }
            if (_renderGlobalSettings != null && _sekaiGlobalSettings != null)
            {
                if (_renderGlobalSettings.FogEnd > _renderGlobalSettings.FogStart + 1f)
                {
                    _sekaiGlobalSettings.FogColor = _renderGlobalSettings.FogColor;
                    _sekaiGlobalSettings.FogStart = _renderGlobalSettings.FogStart;
                    _sekaiGlobalSettings.FogEnd = _renderGlobalSettings.FogEnd;
                }
            }
        }
    }
}
