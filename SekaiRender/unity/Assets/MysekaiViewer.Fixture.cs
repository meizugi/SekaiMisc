using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Timeline;

public partial class MysekaiViewer
{
    // =========================================================================
    // Interactive Furniture Spawning, Timeline Sync & Automatic Despawning
    // =========================================================================
    private void PlayFixtureFromCommand(FixtureCommand cmd)
    {
        if (_chibiRoot == null || _chibiAnimator == null)
            throw new Exception("No chibi loaded yet.");

        ClearActiveFixture(returnToIdle: false);
        DestroyMotionGraph();

        if (cmd.depBundles != null)
        {
            foreach (string dep in cmd.depBundles)
            {
                if (string.IsNullOrEmpty(dep) || !File.Exists(dep)) continue;
                string full = Path.GetFullPath(dep);
                if (!_loadedBundles.ContainsKey(full))
                {
                    if (GetOrLoadBundle(full) != null)
                        _fixtureBundleKeys.Add(full);
                }
            }
        }

        AssetBundle fixAb = GetOrLoadBundle(cmd.fixtureBundle);
        AssetBundle tlAb = GetOrLoadBundle(cmd.timelineBundle);
        if (fixAb == null) throw new Exception($"Failed to load fixture bundle: {cmd.fixtureBundle}");
        if (tlAb == null) throw new Exception($"Failed to load timeline bundle: {cmd.timelineBundle}");

        string fixKey = Path.GetFullPath(cmd.fixtureBundle);
        string tlKey = Path.GetFullPath(cmd.timelineBundle);
        if (!_fixtureBundleKeys.Contains(fixKey)) _fixtureBundleKeys.Add(fixKey);
        if (!_fixtureBundleKeys.Contains(tlKey)) _fixtureBundleKeys.Add(tlKey);

        // Load the actual Unity .prefab (which contains loc_startXXX anchors & Animator), NOT the raw .fbx mesh!
        string fixPrefabPath = fixAb.GetAllAssetNames()
            .FirstOrDefault(n => n.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase));
        GameObject fixPrefab = !string.IsNullOrEmpty(fixPrefabPath)
            ? fixAb.LoadAsset<GameObject>(fixPrefabPath)
            : null;
        if (fixPrefab == null)
        {
            var fixPrefabs = fixAb.LoadAllAssets<GameObject>();
            fixPrefab = fixPrefabs.FirstOrDefault(p => p != null && p.GetComponentInChildren<Renderer>(true) != null)
                        ?? fixPrefabs.FirstOrDefault(p => p != null);
        }
        if (fixPrefab == null)
            throw new Exception($"No prefab found in fixture bundle: {cmd.fixtureBundle}");

        _fixtureRoot = Instantiate(fixPrefab, _stageRoot);
        _fixtureRoot.name = $"Fixture_{cmd.fixtureName}";
        _fixtureRoot.transform.localPosition = Vector3.zero;
        _fixtureRoot.transform.localRotation = Quaternion.identity;
        _fixtureRoot.transform.localScale = Vector3.one;

        DisableProblematicChibiComponents(_fixtureRoot);
        RebindFixtureMaterials(_fixtureRoot);

        Bounds b = ComputeCombinedBounds(_fixtureRoot);
        _fixtureAnchorRadius = Mathf.Clamp(Mathf.Max(b.extents.x, b.extents.z) + 0.45f, 0.75f, 2.8f);
        UpdateFloorScale(_fixtureAnchorRadius * 1.9f);

        int desiredSlots = Math.Max(1, cmd.desiredSlots);
        if (cmd.companions != null && cmd.companions.Length > 0)
            desiredSlots = Math.Max(desiredSlots, 1 + cmd.companions.Length);
        var requestedUnits = new HashSet<int> { _currentUnitId };
        if (cmd.companions != null)
        {
            foreach (var cs in cmd.companions)
                if (cs != null && cs.unitId > 0) requestedUnits.Add(cs.unitId);
        }

        string requestedSurface = NormalizeSurfaceMode(cmd.surface);
        bool hasHeightVariants = BundleHasHeightVariants(tlAb);
        TimelineAsset chosen = LoadRequestedFixtureTimeline(
            tlAb, cmd.timelineName, _currentUnitId, _currentIsMale, desiredSlots, requestedUnits,
            requestedSurface, out string chosenAssetPath);

        float fixtureElevY = 0f;
        if (hasHeightVariants && chosen != null)
        {
            string cLower = (chosenAssetPath ?? "").ToLowerInvariant();
            if (cLower.Contains("-ground"))
                fixtureElevY = 0f;
            else if (cLower.Contains("-low"))
                fixtureElevY = 0.22f; // Measured Sega MySEKAI low table stackHeight (ext0001_table2 / env0001_table1)
            else
                fixtureElevY = 0.35f; // Measured Sega MySEKAI normal table stackHeight (ext0001_table1 / env0007_table1)
        }

        if (fixtureElevY > 0.001f)
        {
            _fixtureRoot.transform.localPosition = new Vector3(0f, fixtureElevY, 0f);
            b = ComputeCombinedBounds(_fixtureRoot);
        }

        // Some fixtures (e.g. mdl_mis0001_fixture_chair1, birthday cakes) ship AnimationClips (_S/_L/_E)
        // without a TimelineAsset. Synthesize a real TimelineAsset so they use the exact same
        // loc_startXXX anchoring, root motion, camera framing, hold-at-end, and Replay pipeline.
        if (chosen == null)
        {
            var actClips = tlAb.LoadAllAssets<AnimationClip>();
            if (actClips != null && actClips.Length > 0)
            {
                chosen = BuildSyntheticClipTimeline(actClips, _currentIsMale, _fixtureRoot);
            }
        }

        _chibiRoot.transform.localPosition = Vector3.zero;
        _chibiRoot.transform.localRotation = Quaternion.identity;
        _chibiAnimator.runtimeAnimatorController = null;
        _chibiAnimator.applyRootMotion = true;

        if (chosen != null)
        {
            // Strip empty-track easeIn/easeOut fades on AnimationTracks before building the PlayableGraph:
            // Sega authors easeIn/easeOut (0.25s-0.50s) on newer fixtures (Concert Hall marimba/timpani/piano/violin,
            // bakery stall, table2) assuming a live base Idle AnimatorController underneath. Without one,
            // Unity blends toward the un-animated bind pose (Hips.y = 0), making chibis sink/crouch into the floor.
            foreach (var tr in chosen.GetOutputTracks())
            {
                if (!(tr is AnimationTrack)) continue;
                foreach (var cl in tr.GetClips())
                {
                    if (cl == null) continue;
                    if (!cl.hasBlendIn && cl.easeInDuration > 0.0)
                        cl.easeInDuration = 0.0;
                    if (!cl.hasBlendOut && cl.easeOutDuration > 0.0)
                        cl.easeOutDuration = 0.0;
                }
            }

            _fixtureDirector = _fixtureRoot.GetComponent<PlayableDirector>() ?? _fixtureRoot.AddComponent<PlayableDirector>();
            _fixtureDirector.playableAsset = chosen;
            _fixtureDirector.timeUpdateMode = DirectorUpdateMode.GameTime;
            _fixtureDirector.extrapolationMode = DirectorWrapMode.Hold;

            var fixAnims = _fixtureRoot.GetComponentsInChildren<Animator>(true);
            foreach (var fa in fixAnims)
            {
                if (fa == null) continue;
                fa.runtimeAnimatorController = null;
                fa.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                fa.enabled = true;
            }
            Animator fixAnim = fixAnims.Length > 0 ? fixAnims[0] : null;

            int boundFixIdx = 0;
            double maxAnimEnd = 0.0;
            var charTracks = new List<AnimationTrack>();
            bool hasExactCharTrack = HasExactCharacterAnimatorTrack(chosen);

            foreach (var track in chosen.GetOutputTracks())
            {
                if (track == null) continue;
                string tn = track.name ?? "";

                if (track is AnimationTrack animTrack)
                {
                    if (IsSecondaryCharacterHelperTrack(tn, hasExactCharTrack))
                    {
                        try { track.muted = true; } catch { }
                        continue;
                    }
                    bool hasRealClip = false;
                    foreach (var clip in track.GetClips())
                    {
                        if (clip == null) continue;
                        if (clip.end > maxAnimEnd) maxAnimEnd = clip.end;
                        if (clip.asset is AnimationPlayableAsset apa && apa.clip != null)
                            hasRealClip = true;
                    }
                    if (tn.IndexOf("Fixture", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        Animator targetFix = boundFixIdx < fixAnims.Length ? fixAnims[boundFixIdx] : fixAnim;
                        if (targetFix != null)
                            _fixtureDirector.SetGenericBinding(track, targetFix);
                        boundFixIdx++;
                    }
                    else if (hasRealClip)
                    {
                        charTracks.Add(animTrack);
                    }
                }
                else
                {
                    try { track.muted = true; } catch { }
                }
            }

            // Spawn requested companion chibis up to the available character tracks on this timeline
            if (cmd.companions != null && charTracks.Count >= 2)
            {
                int maxComp = Math.Min(cmd.companions.Length, charTracks.Count - 1);
                for (int ci = 0; ci < maxComp; ci++)
                {
                    var spec = cmd.companions[ci];
                    if (spec == null || string.IsNullOrEmpty(spec.modelBundle)) continue;
                    var comp = SpawnCompanionActor(spec, ci + 1);
                    if (comp != null)
                        _companions.Add(comp);
                }
            }

            // Match actors (Slot 0 = primary chibi, Slots 1..N = companions) to character tracks.
            // Official matching unitIds claim their canonical track first; remaining actors take open tracks in order.
            int totalActors = 1 + _companions.Count;
            var assignedTracks = new AnimationTrack[totalActors];
            var claimedTrackIdx = new HashSet<int>();

            for (int ai = 0; ai < totalActors; ai++)
            {
                int uid = ai == 0 ? _currentUnitId : _companions[ai - 1].unitId;
                string uidStr = uid.ToString();
                for (int ti = 0; ti < charTracks.Count; ti++)
                {
                    if (claimedTrackIdx.Contains(ti)) continue;
                    if (string.Equals((charTracks[ti].name ?? "").Trim(), uidStr, StringComparison.Ordinal))
                    {
                        assignedTracks[ai] = charTracks[ti];
                        claimedTrackIdx.Add(ti);
                        break;
                    }
                }
            }
            for (int ai = 0; ai < totalActors; ai++)
            {
                if (assignedTracks[ai] != null) continue;
                for (int ti = 0; ti < charTracks.Count; ti++)
                {
                    if (claimedTrackIdx.Contains(ti)) continue;
                    assignedTracks[ai] = charTracks[ti];
                    claimedTrackIdx.Add(ti);
                    break;
                }
            }

            int boundChibiTracks = 0;
            string primaryBoundTrackName = null;
            Transform primaryStartLoc = null;
            var usedLocs = new HashSet<Transform>();

            for (int ai = 0; ai < totalActors; ai++)
            {
                AnimationTrack animTrack = assignedTracks[ai];
                GameObject actorRoot = ai == 0 ? _chibiRoot : _companions[ai - 1].root;
                Animator actorAnim = ai == 0 ? _chibiAnimator : _companions[ai - 1].animator;
                if (actorRoot == null || actorAnim == null) continue;

                if (animTrack != null)
                {
                    _fixtureDirector.SetGenericBinding(animTrack, actorAnim);
                    boundChibiTracks++;
                    if (ai == 0) primaryBoundTrackName = animTrack.name;
                    else _companions[ai - 1].boundTrackName = animTrack.name;
                }

                string detectedActionCode = null;
                if (animTrack != null)
                {
                    foreach (var clip in animTrack.GetClips())
                    {
                        if (clip?.asset is AnimationPlayableAsset apa && apa.clip != null)
                        {
                            string code = ExtractActionPointCode(apa.clip.name);
                            if (!string.IsNullOrEmpty(code))
                            {
                                detectedActionCode = code;
                                break;
                            }
                        }
                    }
                }

                Transform startLoc = FindFixtureStartLoc(_fixtureRoot, detectedActionCode, usedLocs);
                if (startLoc != null) usedLocs.Add(startLoc);
                if (ai == 0) primaryStartLoc = startLoc;

                Vector3 anchorPos;
                Quaternion anchorRot;
                if (animTrack == null && ai == 0)
                {
                    // Pet-only / fixture-only animated prop (e.g. Tamagotchi collab egg1..4):
                    anchorPos = new Vector3(b.max.x + 0.36f, 0f, b.center.z);
                    anchorRot = Quaternion.Euler(0f, 165f, 0f);
                }
                else if (startLoc != null)
                {
                    anchorPos = startLoc.position;
                    // Tabletop fixtures are lifted by fixtureElevY, but chibis always stand on the floor (y = 0)
                    if (fixtureElevY > 0.001f) anchorPos.y = 0f;
                    anchorRot = startLoc.rotation;
                }
                else
                {
                    float sideOff = ai == 0 ? 0f : (ai % 2 == 1 ? 0.45f : -0.45f) * ((ai + 1) / 2);
                    anchorPos = new Vector3(b.center.x + sideOff, 0f, b.min.z - 0.34f);
                    anchorRot = Quaternion.identity;
                }

                actorRoot.transform.SetPositionAndRotation(anchorPos, anchorRot);
                if (ai == 0)
                {
                    _primaryAnchorPos = anchorPos;
                    _primaryAnchorRot = anchorRot;
                }
                else
                {
                    _companions[ai - 1].anchorPos = anchorPos;
                    _companions[ai - 1].anchorRot = anchorRot;
                }
                if (animTrack != null)
                {
                    animTrack.trackOffset = TrackOffset.ApplyTransformOffsets;
                    animTrack.position = anchorPos;
                    animTrack.rotation = anchorRot;
                }
            }

            if (fixtureElevY > 0.001f)
            {
                _fixturePedestal = BuildStudioPedestal(b, fixtureElevY, primaryStartLoc);
                if (_fixturePedestal != null)
                {
                    Bounds pedB = ComputeCombinedBounds(_fixturePedestal);
                    if (pedB.size.sqrMagnitude > 0.001f) b.Encapsulate(pedB);
                }
            }

            double tlDur = 0.0;
            try { tlDur = chosen.duration; } catch { }
            _fixtureDuration = Math.Max(1.0, Math.Max(maxAnimEnd, tlDur));
            _fixtureLooping = cmd.loop || boundChibiTracks == 0;
            _fixtureHoldTimer = 0f;
            _fixtureHasChibiTrack = boundChibiTracks > 0;
            _fixtureActive = true;
            _fixtureFinished = false;

            _fixtureDirector.time = 0.0;
            _fixtureDirector.Play();
            _fixtureDirector.Evaluate();

            // Extract authentic in-game ChangeEyePresetTrack / ChangeLipSyncPresetTrack cues per actor
            ExtractFixtureFacialCues(chosen, primaryBoundTrackName);
            for (int ci = 0; ci < _companions.Count; ci++)
            {
                var comp = _companions[ci];
                ExtractActorFacialCues(chosen, comp.unitId, comp.boundTrackName, comp.eyeCues, comp.mouthCues);
                comp.lastEyeCueIdx = -1;
                comp.lastMouthCueIdx = -1;
            }
            UpdateFixtureFacialCues(0.0);

            float faceYaw;
            Bounds frameBounds = b;
            if (boundChibiTracks == 0)
            {
                PlayIdleBesideFixture();
                faceYaw = 0f;
                Bounds chibiBounds = ComputeCombinedBounds(_chibiRoot);
                if (chibiBounds.size.sqrMagnitude > 0.001f)
                    frameBounds.Encapsulate(chibiBounds);
            }
            else
            {
                double probeT = Math.Min(_fixtureDuration * 0.50, 3.6);
                _fixtureDirector.time = probeT;
                _fixtureDirector.Evaluate();

                Bounds primaryB = ComputeCombinedBounds(_chibiRoot);
                Vector3 actorCenterSum = Vector3.zero;
                int actorCenterCount = 0;
                if (primaryB.size.sqrMagnitude > 0.001f)
                {
                    frameBounds.Encapsulate(primaryB);
                    actorCenterSum += primaryB.center;
                    actorCenterCount++;
                }
                for (int ci = 0; ci < _companions.Count; ci++)
                {
                    if (_companions[ci]?.root == null) continue;
                    Bounds cb = ComputeCombinedBounds(_companions[ci].root);
                    if (cb.size.sqrMagnitude > 0.001f)
                    {
                        frameBounds.Encapsulate(cb);
                        actorCenterSum += cb.center;
                        actorCenterCount++;
                    }
                }

                if (_companions.Count == 0 && primaryStartLoc != null && (b.size.y > 1.55f || Vector3.Distance(primaryStartLoc.position, b.center) > 1.15f))
                {
                    Vector3 toCenter = b.center - primaryStartLoc.position;
                    toCenter.y = 0f;
                    faceYaw = toCenter.sqrMagnitude > 0.001f
                        ? Mathf.Atan2(toCenter.x, toCenter.z) * Mathf.Rad2Deg
                        : 0f;
                }
                else
                {
                    faceYaw = _companions.Count > 0 ? DetectGroupFacingYaw() : DetectChibiFacingYaw();
                }

                // Prevent tall/enclosed fixtures (mirrors, whiteboards, crane games, arcade cabinets, high-back couches)
                // from placing the camera behind their solid back wall when the chibi faces into the fixture.
                if (b.size.y >= 0.72f && actorCenterCount > 0)
                {
                    Vector3 avgActorPos = actorCenterSum / actorCenterCount;
                    Vector3 actorSide = avgActorPos - b.center;
                    actorSide.y = 0f;
                    if (actorSide.magnitude >= 0.16f)
                    {
                        Vector3 camDir = Quaternion.Euler(0f, faceYaw, 0f) * Vector3.back;
                        camDir.y = 0f;
                        if (Vector3.Dot(camDir.normalized, actorSide.normalized) < -0.15f)
                        {
                            faceYaw = Mathf.Atan2(-actorSide.x, -actorSide.z) * Mathf.Rad2Deg;
                        }
                    }
                }

                _fixtureDirector.time = 0.0;
                _fixtureDirector.Evaluate();
            }

            ResetAllChibiCloth();
            bool snapCam = !string.IsNullOrEmpty(_cfg?.capturePath);
            FrameFixtureBounds(frameBounds, faceYaw, snapCam);

            Debug.Log($"[MysekaiViewer] Playing fixture '{cmd.fixtureName}' timeline='{chosen.name}' surface='{requestedSurface}' elevY={fixtureElevY:F2} dur={_fixtureDuration:F2}s actors={1 + _companions.Count} chibiTracks={boundChibiTracks} startLoc={(primaryStartLoc != null ? primaryStartLoc.name : "front_bounds")} faceYaw={faceYaw:F1}");
        }
        else
        {
            FrameFixtureBounds(b, 180f, !string.IsNullOrEmpty(_cfg?.capturePath));
            Debug.LogWarning($"[MysekaiViewer] Fixture '{cmd.fixtureName}' had neither TimelineAsset nor AnimationClip.");
        }
    }

    private TimelineAsset BuildSyntheticClipTimeline(AnimationClip[] actClips, bool isMale, GameObject fixtureRoot)
    {
        if (actClips == null || actClips.Length == 0) return null;

        string preferredGender = isMale ? "act_cm_" : "act_cw_";
        var filtered = actClips
            .Where(c => c != null && c.name.IndexOf(preferredGender, StringComparison.OrdinalIgnoreCase) >= 0)
            .ToArray();
        if (filtered.Length == 0)
            filtered = actClips.Where(c => c != null).ToArray();
        if (filtered.Length == 0) return null;

        // Group clips by 3-digit action point code (e.g. "013") and pick one that matches a real loc_startXXX on this fixture
        var byCode = filtered
            .GroupBy(c => ExtractActionPointCode(c.name) ?? "")
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        List<AnimationClip> chosenGroup = null;
        foreach (string prefCode in new[] { "013", "011", "012", "014" })
        {
            if (byCode.TryGetValue(prefCode, out var grp) && FindFixtureStartLoc(fixtureRoot, prefCode) != null)
            {
                chosenGroup = grp;
                break;
            }
        }
        if (chosenGroup == null)
        {
            foreach (var kv in byCode)
            {
                if (!string.IsNullOrEmpty(kv.Key) && FindFixtureStartLoc(fixtureRoot, kv.Key) != null)
                {
                    chosenGroup = kv.Value;
                    break;
                }
            }
        }
        if (chosenGroup == null)
            chosenGroup = byCode.Values.OrderByDescending(g => g.Count).First();

        // Pick coherent _S (start/enter) -> _L (loop/hold pose) sequence so the chibi enters and stays comfortably posed on the furniture
        AnimationClip clipS = chosenGroup.FirstOrDefault(c => c.name.EndsWith("_S", StringComparison.OrdinalIgnoreCase));
        AnimationClip clipL = chosenGroup.FirstOrDefault(c => c.name.EndsWith("_L", StringComparison.OrdinalIgnoreCase));
        AnimationClip clipE = chosenGroup.FirstOrDefault(c => c.name.EndsWith("_E", StringComparison.OrdinalIgnoreCase));

        var seq = new System.Collections.Generic.List<AnimationClip>();
        if (clipS != null) seq.Add(clipS);
        if (clipL != null)
        {
            seq.Add(clipL);
            // Play loop segment twice so sitting/interaction feels lively before holding at the seated pose
            if (clipL.length < 2.2f) seq.Add(clipL);
        }
        if (seq.Count == 0)
        {
            if (clipE != null) seq.Add(clipE);
            else seq.AddRange(chosenGroup.OrderBy(c => c.name));
        }

        _syntheticTimeline = ScriptableObject.CreateInstance<TimelineAsset>();
        _syntheticTimeline.name = $"synthetic_{seq[0].name}";
        var animTrack = _syntheticTimeline.CreateTrack<AnimationTrack>(null, "CharacterAnimator");

        double cursor = 0.0;
        foreach (var clip in seq)
        {
            double dur = Math.Max(0.1, clip.length);
            var tlClip = animTrack.CreateClip(clip);
            tlClip.start = cursor;
            tlClip.duration = dur;
            tlClip.displayName = clip.name;
            cursor += dur;
        }

        Debug.Log($"[MysekaiViewer] Synthesized timeline ({seq.Count} clip(s), {cursor:F2}s) for gender={(isMale ? "cm" : "cw")}: {string.Join(" -> ", seq.Select(x => x.name))}");
        return _syntheticTimeline;
    }

    private CompanionActor SpawnCompanionActor(CompanionSpec spec, int slotIdx)
    {
        try
        {
            string key = Path.GetFullPath(spec.modelBundle);
            bool alreadyLoaded = _loadedBundles.ContainsKey(key);
            AssetBundle modelAb = GetOrLoadBundle(spec.modelBundle);
            if (modelAb == null) return null;
            if (!alreadyLoaded && !_chibiBundleKeys.Contains(key) && !_companionBundleKeys.Contains(key))
                _companionBundleKeys.Add(key);

            string prefabPath = modelAb.GetAllAssetNames()
                .FirstOrDefault(n => n.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase));
            GameObject prefab = !string.IsNullOrEmpty(prefabPath)
                ? modelAb.LoadAsset<GameObject>(prefabPath)
                : null;
            if (prefab == null)
            {
                var prefabs = modelAb.LoadAllAssets<GameObject>();
                prefab = prefabs.FirstOrDefault(p => p != null && p.GetComponentInChildren<SkinnedMeshRenderer>(true) != null)
                         ?? prefabs.FirstOrDefault(p => p != null);
            }
            if (prefab == null) return null;

            var comp = new CompanionActor { unitId = spec.unitId };
            comp.root = Instantiate(prefab, _stageRoot);
            comp.root.name = $"ChibiCompanion_{slotIdx}_{spec.unitId}";
            comp.root.transform.localPosition = Vector3.zero;
            comp.root.transform.localRotation = Quaternion.identity;
            comp.root.transform.localScale = Vector3.one;

            DisableProblematicChibiComponents(comp.root);
            RebindChibiMaterials(comp.root, comp.eyeMats, comp.mouthMats);

            foreach (var anim in comp.root.GetComponentsInChildren<Animator>(true))
            {
                if (anim == null) continue;
                anim.runtimeAnimatorController = null;
                anim.applyRootMotion = true;
                anim.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                anim.enabled = true;
            }
            comp.animator = comp.root.GetComponentInChildren<Animator>(true);
            comp.skirtSolver.Build(comp.root, comp.animator);

            // Seed default facial expression for this companion
            string defEye = "normal";
            string defMouth = "smile01";
            if (_defaultFacialByUnit.TryGetValue(spec.unitId, out var df))
            {
                defEye = df.eye;
                defMouth = df.mouth;
            }
            comp.activeEye = _eyePresets.TryGetValue(defEye, out var ep)
                ? ep
                : new EyePreset { openIdx = 1, closeIdx = 5, blinkEnabled = true };
            comp.activeMouth = _mouthPresets.TryGetValue(defMouth, out var mp)
                ? mp
                : new MouthPreset { closeIdx = 1, openIdx = 3 };
            comp.blinkTimer = UnityEngine.Random.Range(2.2f, 4.8f);
            ApplyEyeIndexToList(comp.eyeMats, comp.activeEye.openIdx);
            ApplyMouthIndexToList(comp.mouthMats, comp.activeMouth.closeIdx);
            return comp;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[MysekaiViewer] Failed to spawn companion unit={spec?.unitId}: {ex.Message}");
            return null;
        }
    }

    private void ReplayCurrentAction()
    {
        if (_fixtureActive && _fixtureDirector != null)
        {
            _fixtureFinished = false;
            _fixtureHoldTimer = 0f;
            _lastEyeCueIdx = -1;
            _lastMouthCueIdx = -1;
            if (_chibiAnimator != null) _chibiAnimator.applyRootMotion = true;
            if (_chibiRoot != null) _chibiRoot.transform.SetPositionAndRotation(_primaryAnchorPos, _primaryAnchorRot);
            for (int i = 0; i < _companions.Count; i++)
            {
                var c = _companions[i];
                c.lastEyeCueIdx = -1;
                c.lastMouthCueIdx = -1;
                if (c.animator != null) c.animator.applyRootMotion = true;
                if (c.root != null) c.root.transform.SetPositionAndRotation(c.anchorPos, c.anchorRot);
            }
            _fixtureDirector.timeUpdateMode = DirectorUpdateMode.GameTime;
            _fixtureDirector.time = 0.0;
            _fixtureDirector.Play();
            if (_fixtureDirector.playableGraph.IsValid() && _fixtureDirector.playableGraph.GetRootPlayableCount() > 0)
                _fixtureDirector.playableGraph.GetRootPlayable(0).SetSpeed(1.0);
            _fixtureDirector.Evaluate();
            UpdateFixtureFacialCues(0.0);
            ResetAllChibiCloth();
            UpdateSkirtPhysics();
            Debug.Log("[MysekaiViewer] Replaying active furniture interaction from t=0.");
            return;
        }
        if (_lastMotionCmd != null && _chibiAnimator != null)
        {
            PlayMotionFromCommand(_lastMotionCmd);
            Debug.Log($"[MysekaiViewer] Replaying chibi motion '{_lastMotionCmd.clipBase}' from t=0.");
        }
    }

    private static string NormalizeSurfaceMode(string surface)
    {
        string s = (surface ?? "").Trim().ToLowerInvariant();
        if (s == "low" || s == "low_table" || s == "lowtable") return "low";
        if (s == "table" || s == "high" || s == "normal") return "table";
        return "ground";
    }

    private static bool BundleHasHeightVariants(AssetBundle tlAb)
    {
        if (tlAb == null) return false;
        foreach (string ap in tlAb.GetAllAssetNames())
        {
            if (string.IsNullOrEmpty(ap) || !ap.EndsWith(".playable", StringComparison.OrdinalIgnoreCase)) continue;
            string al = ap.ToLowerInvariant();
            if (al.Contains("-ground") || al.Contains("-low"))
                return true;
        }
        return false;
    }

    private static string RewriteTimelineNameForSurface(string reqLower, string surfaceMode)
    {
        if (string.IsNullOrEmpty(reqLower)) return reqLower;
        string cleaned = reqLower.Replace("-ground", "").Replace("-low", "");
        if (surfaceMode == "table") return cleaned;
        string tag = surfaceMode == "low" ? "-low" : "-ground";
        int idx = cleaned.IndexOf("_fixture_", StringComparison.Ordinal);
        if (idx >= 0)
        {
            int afterFixture = cleaned.IndexOf('_', idx + "_fixture_".Length);
            if (afterFixture > 0)
                return cleaned.Substring(0, afterFixture) + tag + cleaned.Substring(afterFixture);
        }
        int lastUs = cleaned.LastIndexOf('_');
        return lastUs > 0 ? cleaned.Substring(0, lastUs) + tag + cleaned.Substring(lastUs) : cleaned + tag;
    }

    private GameObject BuildStudioPedestal(Bounds fixtureBounds, float topY, Transform primaryStartLoc)
    {
        var ped = new GameObject("StudioTablePedestal");
        ped.transform.SetParent(_stageRoot, false);

        float cx = fixtureBounds.center.x;
        float cz = fixtureBounds.center.z;
        float halfX = Mathf.Clamp(fixtureBounds.extents.x + 0.14f, 0.22f, 0.56f);
        float halfZ = Mathf.Clamp(fixtureBounds.extents.z + 0.14f, 0.20f, 0.44f);

        // Keep front edge clear of chibi standing position so legs never clip into the studio table
        if (primaryStartLoc != null)
        {
            float dz = Mathf.Abs(primaryStartLoc.position.z - cz);
            if (dz > 0.16f)
                halfZ = Mathf.Min(halfZ, Mathf.Max(0.14f, dz - 0.12f));
        }

        float topThick = 0.036f;
        float width = halfX * 2f;
        float depth = halfZ * 2f;

        Shader sh = FindDesktopShader("Universal Render Pipeline/Simple Lit", "Universal Render Pipeline/Unlit", "Sprites/Default");
        Color topCol = new Color(0.93f, 0.87f, 0.78f, 1f);
        Color legCol = new Color(0.76f, 0.65f, 0.52f, 1f);
        Material topMat = new Material(sh);
        if (topMat.HasProperty("_BaseMap")) topMat.SetTexture("_BaseMap", Texture2D.whiteTexture);
        if (topMat.HasProperty("_MainTex")) topMat.SetTexture("_MainTex", Texture2D.whiteTexture);
        if (topMat.HasProperty("_BaseColor")) topMat.SetColor("_BaseColor", topCol);
        if (topMat.HasProperty("_Color")) topMat.SetColor("_Color", topCol);
        if (topMat.HasProperty("_Smoothness")) topMat.SetFloat("_Smoothness", 0.12f);
        Material legMat = new Material(sh);
        if (legMat.HasProperty("_BaseMap")) legMat.SetTexture("_BaseMap", Texture2D.whiteTexture);
        if (legMat.HasProperty("_MainTex")) legMat.SetTexture("_MainTex", Texture2D.whiteTexture);
        if (legMat.HasProperty("_BaseColor")) legMat.SetColor("_BaseColor", legCol);
        if (legMat.HasProperty("_Color")) legMat.SetColor("_Color", legCol);
        if (legMat.HasProperty("_Smoothness")) legMat.SetFloat("_Smoothness", 0.12f);

        GameObject top = GameObject.CreatePrimitive(PrimitiveType.Cube);
        top.name = "TableTop";
        Destroy(top.GetComponent<Collider>());
        top.transform.SetParent(ped.transform, false);
        top.transform.localPosition = new Vector3(cx, topY - topThick * 0.5f, cz);
        top.transform.localScale = new Vector3(width, topThick, depth);
        var topRend = top.GetComponent<Renderer>();
        if (topRend != null)
        {
            topRend.sharedMaterial = topMat;
            topRend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            topRend.receiveShadows = false;
        }

        float legH = Mathf.Max(0.02f, topY - topThick);
        float legInsetX = Mathf.Max(0.04f, halfX - 0.045f);
        float legInsetZ = Mathf.Max(0.04f, halfZ - 0.045f);
        Vector2[] corners =
        {
            new Vector2(-legInsetX, -legInsetZ),
            new Vector2( legInsetX, -legInsetZ),
            new Vector2(-legInsetX,  legInsetZ),
            new Vector2( legInsetX,  legInsetZ),
        };
        for (int i = 0; i < corners.Length; i++)
        {
            GameObject leg = GameObject.CreatePrimitive(PrimitiveType.Cube);
            leg.name = $"TableLeg_{i}";
            Destroy(leg.GetComponent<Collider>());
            leg.transform.SetParent(ped.transform, false);
            leg.transform.localPosition = new Vector3(cx + corners[i].x, legH * 0.5f, cz + corners[i].y);
            leg.transform.localScale = new Vector3(0.032f, legH, 0.032f);
            var lr = leg.GetComponent<Renderer>();
            if (lr != null)
            {
                lr.sharedMaterial = legMat;
                lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                lr.receiveShadows = false;
            }
        }
        return ped;
    }

    private static TimelineAsset LoadRequestedFixtureTimeline(
        AssetBundle tlAb, string requestedName, int unitId, bool isMale, int desiredSlots,
        HashSet<int> requestedUnits, string surfaceMode, out string selectedPath)
    {
        selectedPath = "";
        if (tlAb == null) return null;

        string[] assetPaths = tlAb.GetAllAssetNames();
        var playablePaths = new List<string>();
        bool hasHeightVariants = false;
        foreach (string ap in assetPaths)
        {
            if (!string.IsNullOrEmpty(ap) && ap.EndsWith(".playable", StringComparison.OrdinalIgnoreCase))
            {
                playablePaths.Add(ap);
                string al = ap.ToLowerInvariant();
                if (al.Contains("-ground") || al.Contains("-low"))
                    hasHeightVariants = true;
            }
        }

        // 1. Exact AssetBundle path match for requested timelineName (rewritten to requested surface when height variants exist)
        if (!string.IsNullOrEmpty(requestedName))
        {
            string reqLower = requestedName.Trim().ToLowerInvariant();
            string effectiveReq = hasHeightVariants ? RewriteTimelineNameForSurface(reqLower, surfaceMode) : reqLower;
            string[] candidates = effectiveReq != reqLower ? new[] { effectiveReq, reqLower } : new[] { reqLower };
            foreach (string cand in candidates)
            {
                string suffix = "/" + cand + ".playable";
                string folderToken = "/" + cand + "/";
                foreach (string ap in playablePaths)
                {
                    string al = ap.ToLowerInvariant();
                    if (al.EndsWith(suffix, StringComparison.Ordinal) || al.Contains(folderToken))
                    {
                        var exact = tlAb.LoadAsset<TimelineAsset>(ap);
                        if (exact != null)
                        {
                            int exactCharTracks = CountRealCharAnimationTracks(exact);
                            if (desiredSlots <= 1 || exactCharTracks >= desiredSlots)
                            {
                                selectedPath = ap;
                                Debug.Log($"[MysekaiViewer] Matched requested timeline by asset path ({exactCharTracks} slot(s), surface={surfaceMode}): {ap}");
                                return exact;
                            }
                        }
                    }
                }
            }
        }

        // 2. Score every .playable in the bundle according to desiredSlots (1P solo vs 2P/4P multi-character)
        TimelineAsset best = null;
        string bestPath = "";
        int bestScore = int.MinValue;
        double bestDur = -1.0;

        string unitTag = $"_{unitId:D3}";
        string unitStr = unitId.ToString();
        string genderTag = isMale ? "_m_" : "_w_";
        string genderEnd = isMale ? "_m.playable" : "_w.playable";
        string otherGenderTag = isMale ? "_w_" : "_m_";
        string otherGenderEnd = isMale ? "_w.playable" : "_m.playable";

        foreach (string ap in playablePaths)
        {
            var tl = tlAb.LoadAsset<TimelineAsset>(ap);
            if (tl == null) continue;

            string al = ap.ToLowerInvariant();
            int realClipCount = 0;
            int charTrackCount = 0;
            bool hasGenericCharTrack = false;
            bool hasUnitTrack = false;
            int matchedRequestedUnits = 0;
            double maxEnd = 0.0;

            bool tlHasExactCharTrack = HasExactCharacterAnimatorTrack(tl);
            foreach (var track in tl.GetOutputTracks())
            {
                if (!(track is AnimationTrack)) continue;
                string tn = (track.name ?? "").Trim();
                if (tn.IndexOf("Fixture", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (IsSecondaryCharacterHelperTrack(tn, tlHasExactCharTrack)) continue;

                int trackClips = 0;
                foreach (var clip in track.GetClips())
                {
                    if (clip == null) continue;
                    if (clip.end > maxEnd) maxEnd = clip.end;
                    if (clip.asset is AnimationPlayableAsset apa && apa.clip != null && !string.IsNullOrEmpty(apa.clip.name))
                        trackClips++;
                }
                if (trackClips == 0) continue;

                charTrackCount++;
                realClipCount += trackClips;
                if (tn.IndexOf("Character", StringComparison.OrdinalIgnoreCase) >= 0)
                    hasGenericCharTrack = true;
                if (tn == unitStr)
                    hasUnitTrack = true;
                if (requestedUnits != null && int.TryParse(tn, out int trackUid) && requestedUnits.Contains(trackUid))
                    matchedRequestedUnits++;
            }

            int score = (realClipCount > 0 ? 100 : -500);
            if (desiredSlots >= 2)
            {
                if (charTrackCount == desiredSlots) score += 500;
                else if (charTrackCount > desiredSlots) score += 360;
                else if (charTrackCount >= 2) score += 220;
                else score -= 400;
                score += matchedRequestedUnits * 120;
            }
            else
            {
                bool isMultiChar = al.Contains("_099_") || charTrackCount > 1;
                if (hasUnitTrack || al.Contains(unitTag)) score += 160;
                if (!isMultiChar && hasGenericCharTrack) score += 200;
                else if (!isMultiChar) score += 80;
                else score -= 120;

                if (al.Contains(genderTag) || al.EndsWith(genderEnd, StringComparison.Ordinal)) score += 45;
                else if (al.Contains(otherGenderTag) || al.EndsWith(otherGenderEnd, StringComparison.Ordinal)) score -= 35;
            }

            if (hasHeightVariants)
            {
                bool isGround = al.Contains("-ground");
                bool isLow = al.Contains("-low");
                bool isTable = !isGround && !isLow;
                bool surfaceMatch = (surfaceMode == "ground" && isGround)
                                 || (surfaceMode == "low" && isLow)
                                 || (surfaceMode == "table" && isTable);
                score += surfaceMatch ? 650 : -650;
            }

            if (al.Contains("_ex01") || al.Contains("_all") || al.Contains("_000_f")) score += 20;
            if (al.Contains("wait_loop") || al.Contains("idle_loop") || tl.name.IndexOf("loop", StringComparison.OrdinalIgnoreCase) >= 0) score += 15;
            if (al.Contains("initialize") || tl.name.IndexOf("initialize", StringComparison.OrdinalIgnoreCase) >= 0) score -= 250;

            if (score > bestScore || (score == bestScore && maxEnd > bestDur))
            {
                bestScore = score;
                bestDur = maxEnd;
                best = tl;
                bestPath = ap;
            }
        }

        if (best != null)
        {
            selectedPath = bestPath;
            Debug.Log($"[MysekaiViewer] Selected best timeline (desiredSlots={desiredSlots}, surface={surfaceMode}, score={bestScore}): {bestPath}");
            return best;
        }

        var allTls = tlAb.LoadAllAssets<TimelineAsset>();
        return allTls.Length > 0 ? allTls[0] : null;
    }

    private static bool HasExactCharacterAnimatorTrack(TimelineAsset tl)
    {
        if (tl == null) return false;
        foreach (var track in tl.GetOutputTracks())
        {
            if (!(track is AnimationTrack)) continue;
            string tn = (track.name ?? "").Trim();
            if (!string.Equals(tn, "CharacterAnimator", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var clip in track.GetClips())
            {
                if (clip?.asset is AnimationPlayableAsset apa && apa.clip != null && !string.IsNullOrEmpty(apa.clip.name))
                    return true;
            }
        }
        return false;
    }

    private static bool IsSecondaryCharacterHelperTrack(string trackName, bool hasExactCharacterAnimator)
    {
        if (!hasExactCharacterAnimator) return false;
        string tn = (trackName ?? "").Trim();
        if (string.Equals(tn, "CharacterAnimator", StringComparison.OrdinalIgnoreCase)) return false;
        if (int.TryParse(tn, out _)) return false;
        // Redundant idle-bookend / override tracks accompanying a single CharacterAnimator track
        // (e.g. "CharacterAnimator (1)", "Override 0", "" on mdl_ext0030_fixture_bakerystall1)
        return string.IsNullOrEmpty(tn)
            || tn.StartsWith("CharacterAnimator", StringComparison.OrdinalIgnoreCase)
            || tn.StartsWith("Override", StringComparison.OrdinalIgnoreCase);
    }

    private static int CountRealCharAnimationTracks(TimelineAsset tl)
    {
        if (tl == null) return 0;
        int count = 0;
        bool hasExact = HasExactCharacterAnimatorTrack(tl);
        foreach (var track in tl.GetOutputTracks())
        {
            if (!(track is AnimationTrack)) continue;
            string tn = track.name ?? "";
            if (tn.IndexOf("Fixture", StringComparison.OrdinalIgnoreCase) >= 0) continue;
            if (IsSecondaryCharacterHelperTrack(tn, hasExact)) continue;
            foreach (var clip in track.GetClips())
            {
                if (clip?.asset is AnimationPlayableAsset apa && apa.clip != null && !string.IsNullOrEmpty(apa.clip.name))
                {
                    count++;
                    break;
                }
            }
        }
        return count;
    }

    private static string ExtractActionPointCode(string clipName)
    {
        if (string.IsNullOrEmpty(clipName)) return null;
        string[] parts = clipName.Split('_');
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            string p = parts[i];
            if (p.Length == 3 && char.IsDigit(p[0]) && char.IsDigit(p[1]) && char.IsDigit(p[2]))
                return p;
        }
        return null;
    }

    private static Transform FindFixtureStartLoc(GameObject fixtureRoot, string actionCode, HashSet<Transform> usedLocs = null)
    {
        if (fixtureRoot == null) return null;
        var all = fixtureRoot.GetComponentsInChildren<Transform>(true);
        if (!string.IsNullOrEmpty(actionCode))
        {
            string exact = "loc_start" + actionCode;
            foreach (var t in all)
            {
                if (t != null && (usedLocs == null || !usedLocs.Contains(t)) &&
                    string.Equals(t.name, exact, StringComparison.OrdinalIgnoreCase))
                    return t;
            }
            foreach (var t in all)
            {
                if (t != null && (usedLocs == null || !usedLocs.Contains(t)) &&
                    t.name.StartsWith(exact, StringComparison.OrdinalIgnoreCase))
                    return t;
            }
        }
        foreach (string pref in new[] { "loc_start013", "loc_start023", "loc_start011", "loc_start021", "loc_start012", "loc_start014" })
        {
            foreach (var t in all)
            {
                if (t != null && (usedLocs == null || !usedLocs.Contains(t)) &&
                    t.name.StartsWith(pref, StringComparison.OrdinalIgnoreCase))
                    return t;
            }
        }
        foreach (var t in all)
        {
            if (t != null && (usedLocs == null || !usedLocs.Contains(t)) &&
                t.name.StartsWith("loc_start", StringComparison.OrdinalIgnoreCase))
                return t;
        }
        return null;
    }

    private static Vector3 GetAnimatedActorForward(GameObject root, Animator anim)
    {
        if (root == null) return Vector3.zero;
        // Prefer the actual animated hip-to-hip cross product (handles clips that turn Hips 180 deg inside a static Root)
        Transform lLeg = null;
        Transform rLeg = null;
        foreach (var t in root.GetComponentsInChildren<Transform>(true))
        {
            if (t == null) continue;
            if (lLeg == null && string.Equals(t.name, "LeftUpLeg", StringComparison.OrdinalIgnoreCase)) lLeg = t;
            else if (rLeg == null && string.Equals(t.name, "RightUpLeg", StringComparison.OrdinalIgnoreCase)) rLeg = t;
            if (lLeg != null && rLeg != null) break;
        }
        if (lLeg != null && rLeg != null)
        {
            Vector3 rightVec = rLeg.position - lLeg.position;
            rightVec.y = 0f;
            if (rightVec.sqrMagnitude > 1e-6f)
                return Vector3.Cross(rightVec.normalized, Vector3.up).normalized;
        }
        Vector3 f = anim != null ? anim.transform.forward : root.transform.forward;
        f.y = 0f;
        return f.sqrMagnitude > 0.001f ? f.normalized : Vector3.zero;
    }

    private float DetectGroupFacingYaw()
    {
        Vector3 sumFwd = Vector3.zero;
        int count = 0;

        Vector3 f0 = GetAnimatedActorForward(_chibiRoot, _chibiAnimator);
        if (f0.sqrMagnitude > 0.01f) { sumFwd += f0; count++; }
        for (int i = 0; i < _companions.Count; i++)
        {
            var c = _companions[i];
            if (c == null) continue;
            Vector3 fc = GetAnimatedActorForward(c.root, c.animator);
            if (fc.sqrMagnitude > 0.01f) { sumFwd += fc; count++; }
        }

        // If actors face roughly the same way (Sofa, 2-Person Treadmill, Swing), frame from their front
        if (count > 0 && (sumFwd / count).magnitude >= 0.35f)
        {
            Vector3 avg = sumFwd.normalized;
            return Mathf.Atan2(avg.x, avg.z) * Mathf.Rad2Deg + 180f;
        }

        // Opposing face-to-face players (e.g. Ping Pong, 4P Booth): frame perpendicular to the axis between Actor 0 and Actor 1
        if (_chibiRoot != null && _companions.Count > 0 && _companions[0]?.root != null)
        {
            Vector3 axis = _companions[0].root.transform.position - _chibiRoot.transform.position;
            axis.y = 0f;
            if (axis.sqrMagnitude > 0.01f)
            {
                Vector3 side = Vector3.Cross(Vector3.up, axis.normalized).normalized;
                return Mathf.Atan2(side.x, side.z) * Mathf.Rad2Deg;
            }
        }
        return DetectChibiFacingYaw();
    }

    private float DetectChibiFacingYaw()
    {
        Vector3 fwd = GetAnimatedActorForward(_chibiRoot, _chibiAnimator);
        if (fwd.sqrMagnitude < 0.001f) return 180f;
        return Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg + 180f;
    }

    private void PlayIdleBesideFixture()
    {
        if (_chibiAnimator == null) return;
        _chibiAnimator.applyRootMotion = false;
        AnimationClip idle = FindClip(_currentIdleClip + "_L") ?? FindClip(_currentIdleClip) ?? _motionClips.Values.FirstOrDefault();
        if (idle == null) return;
        _clipQueue.Clear();
        _clipQueue.Enqueue(idle);
        _loopActiveClip = true;
        PlayNextQueuedClip(crossfadeSec: 0.05f);
    }

    private void ExtractFixtureFacialCues(TimelineAsset timeline, string boundCharTrackName)
    {
        _lastEyeCueIdx = -1;
        _lastMouthCueIdx = -1;
        ExtractActorFacialCues(timeline, _currentUnitId, boundCharTrackName, _fixtureEyeCues, _fixtureMouthCues);
    }

    private void ExtractActorFacialCues(TimelineAsset timeline, int unitId, string boundCharTrackName, List<EyeCue> eyeCues, List<MouthCue> mouthCues)
    {
        eyeCues.Clear();
        mouthCues.Clear();
        if (timeline == null) return;

        string unitStr = unitId.ToString();
        string trackStr = (boundCharTrackName ?? "").Trim();
        TrackAsset bestEyeTrack = null;
        int bestEyeScore = int.MinValue;
        TrackAsset bestMouthTrack = null;
        int bestMouthScore = int.MinValue;

        foreach (var track in timeline.GetOutputTracks())
        {
            if (track == null) continue;
            string typeName = track.GetType().Name;
            bool isEye = typeName == "ChangeEyePresetTrack";
            bool isMouth = typeName == "ChangeLipSyncPresetTrack";
            if (!isEye && !isMouth) continue;

            int clipCount = 0;
            foreach (var c in track.GetClips())
            {
                if (c != null && c.asset != null) clipCount++;
            }
            if (clipCount == 0) continue;

            string tn = (track.name ?? "").Trim();
            int score = clipCount;
            // Exact match to the bound animation track name takes top priority (essential for 2P/4P custom casts!)
            if (!string.IsNullOrEmpty(trackStr) && tn == trackStr) score += 1200;
            else if (tn == unitStr) score += 800;
            else if (!int.TryParse(tn, out _)) score += 300;

            if (isEye && score > bestEyeScore)
            {
                bestEyeScore = score;
                bestEyeTrack = track;
            }
            else if (isMouth && score > bestMouthScore)
            {
                bestMouthScore = score;
                bestMouthTrack = track;
            }
        }

        if (bestEyeTrack != null)
        {
            foreach (var clip in bestEyeTrack.GetClips())
            {
                if (clip == null || clip.asset == null) continue;
                int selIdx = ConvertToInt(GetFieldOrPropValue(clip.asset, "SelectIndex"), -1);
                var listObj = GetFieldOrPropValue(clip.asset, "EyeDataList") as System.Collections.IList;
                if (listObj == null || selIdx < 0 || selIdx >= listObj.Count) continue;
                object item = listObj[selIdx];
                if (item == null) continue;
                int openIdx = ConvertToInt(GetFieldOrPropValue(item, "OpenEyeIndex"), 1);
                int closeIdx = ConvertToInt(GetFieldOrPropValue(item, "CloseEyeIndex"), -1);
                bool blink = ConvertToInt(GetFieldOrPropValue(item, "BlinkEnabled"), 0) != 0;
                eyeCues.Add(new EyeCue
                {
                    time = clip.start,
                    preset = new EyePreset { openIdx = openIdx, closeIdx = closeIdx, blinkEnabled = blink },
                });
            }
            eyeCues.Sort((a, b) => a.time.CompareTo(b.time));
        }

        if (bestMouthTrack != null)
        {
            foreach (var clip in bestMouthTrack.GetClips())
            {
                if (clip == null || clip.asset == null) continue;
                int selIdx = ConvertToInt(GetFieldOrPropValue(clip.asset, "SelectIndex"), -1);
                var listObj = GetFieldOrPropValue(clip.asset, "LipSyncDataList") as System.Collections.IList;
                if (listObj == null || selIdx < 0 || selIdx >= listObj.Count) continue;
                object item = listObj[selIdx];
                if (item == null) continue;
                int closeIdx = ConvertToInt(GetFieldOrPropValue(item, "CloseLipSyncIndex"), 1);
                int openIdx = ConvertToInt(GetFieldOrPropValue(item, "OpenLipSyncIndex"), closeIdx);
                mouthCues.Add(new MouthCue
                {
                    time = clip.start,
                    preset = new MouthPreset { closeIdx = closeIdx, openIdx = openIdx },
                });
            }
            mouthCues.Sort((a, b) => a.time.CompareTo(b.time));
        }

        if (eyeCues.Count > 0 || mouthCues.Count > 0)
            Debug.Log($"[MysekaiViewer] Loaded fixture facial cues (unit={unitId}, track='{trackStr}'): eye={eyeCues.Count}, mouth={mouthCues.Count}");
    }

    private void UpdateFixtureFacialCues(double directorTime)
    {
        if (_fixtureEyeCues.Count > 0)
        {
            int idx = -1;
            for (int i = 0; i < _fixtureEyeCues.Count; i++)
            {
                if (_fixtureEyeCues[i].time <= directorTime + 0.005) idx = i;
                else break;
            }
            if (idx >= 0 && idx != _lastEyeCueIdx)
            {
                _lastEyeCueIdx = idx;
                _activeEye = _fixtureEyeCues[idx].preset;
                _isBlinking = false;
                _blinkTimer = UnityEngine.Random.Range(2.4f, 4.6f);
                ApplyEyeIndex(_activeEye.openIdx);
            }
        }

        if (_fixtureMouthCues.Count > 0)
        {
            int idx = -1;
            for (int i = 0; i < _fixtureMouthCues.Count; i++)
            {
                if (_fixtureMouthCues[i].time <= directorTime + 0.005) idx = i;
                else break;
            }
            if (idx >= 0 && idx != _lastMouthCueIdx)
            {
                _lastMouthCueIdx = idx;
                _activeMouth = _fixtureMouthCues[idx].preset;
                ApplyMouthIndex(_activeMouth.closeIdx);
            }
        }

        for (int c = 0; c < _companions.Count; c++)
        {
            var comp = _companions[c];
            if (comp == null) continue;
            if (comp.eyeCues.Count > 0)
            {
                int idx = -1;
                for (int i = 0; i < comp.eyeCues.Count; i++)
                {
                    if (comp.eyeCues[i].time <= directorTime + 0.005) idx = i;
                    else break;
                }
                if (idx >= 0 && idx != comp.lastEyeCueIdx)
                {
                    comp.lastEyeCueIdx = idx;
                    comp.activeEye = comp.eyeCues[idx].preset;
                    comp.isBlinking = false;
                    comp.blinkTimer = UnityEngine.Random.Range(2.4f, 4.6f);
                    ApplyEyeIndexToList(comp.eyeMats, comp.activeEye.openIdx);
                }
            }
            if (comp.mouthCues.Count > 0)
            {
                int idx = -1;
                for (int i = 0; i < comp.mouthCues.Count; i++)
                {
                    if (comp.mouthCues[i].time <= directorTime + 0.005) idx = i;
                    else break;
                }
                if (idx >= 0 && idx != comp.lastMouthCueIdx)
                {
                    comp.lastMouthCueIdx = idx;
                    comp.activeMouth = comp.mouthCues[idx].preset;
                    ApplyMouthIndexToList(comp.mouthMats, comp.activeMouth.closeIdx);
                }
            }
        }
    }

    private void UpdateFixturePlayback(float dt)
    {
        if (!_fixtureActive || _fixtureDirector == null) return;
        if (_fixtureFinished) return;

        double holdTime = Math.Max(0.0, _fixtureDuration - 0.05);
        if (_fixtureDirector.time >= holdTime)
        {
            if (_fixtureLooping)
            {
                _lastEyeCueIdx = -1;
                _lastMouthCueIdx = -1;
                for (int i = 0; i < _companions.Count; i++)
                {
                    _companions[i].lastEyeCueIdx = -1;
                    _companions[i].lastMouthCueIdx = -1;
                }
                _fixtureDirector.time = 0.0;
                _fixtureDirector.Evaluate();
                UpdateFixtureFacialCues(0.0);
                return;
            }
            // Switch to Manual update mode strictly BEFORE clip.end so PlayableDirector stops
            // advancing .time and never crosses clip.end into the un-animated bind pose (Hips.y = 0).
            _fixtureFinished = true;
            _fixtureDirector.timeUpdateMode = DirectorUpdateMode.Manual;
            if (_fixtureDirector.playableGraph.IsValid() && _fixtureDirector.playableGraph.GetRootPlayableCount() > 0)
                _fixtureDirector.playableGraph.GetRootPlayable(0).SetSpeed(0.0);
            UpdateFixtureFacialCues(_fixtureDirector.time);
            return;
        }
        UpdateFixtureFacialCues(_fixtureDirector.time);
    }

    private void ClearActiveFixture(bool returnToIdle)
    {
        bool hadFixture = _fixtureRoot != null || _fixtureActive || _companions.Count > 0;
        _fixtureActive = false;
        _fixtureFinished = false;
        _fixtureHasChibiTrack = false;
        _fixtureHoldTimer = 0f;
        _fixtureEyeCues.Clear();
        _fixtureMouthCues.Clear();
        _lastEyeCueIdx = -1;
        _lastMouthCueIdx = -1;

        if (_fixtureDirector != null)
        {
            try { _fixtureDirector.Stop(); } catch { }
            _fixtureDirector = null;
        }
        if (_syntheticTimeline != null)
        {
            Destroy(_syntheticTimeline);
            _syntheticTimeline = null;
        }
        for (int i = 0; i < _companions.Count; i++)
        {
            var comp = _companions[i];
            if (comp == null) continue;
            comp.skirtSolver.Clear();
            if (comp.root != null) Destroy(comp.root);
        }
        _companions.Clear();

        if (_fixturePedestal != null)
        {
            Destroy(_fixturePedestal);
            _fixturePedestal = null;
        }
        if (_fixtureRoot != null)
        {
            Destroy(_fixtureRoot);
            _fixtureRoot = null;
        }
        foreach (string key in _companionBundleKeys)
        {
            if (_chibiBundleKeys.Contains(key)) continue;
            if (_loadedBundles.TryGetValue(key, out var ab) && ab != null)
            {
                try { ab.Unload(true); } catch { }
            }
            _loadedBundles.Remove(key);
        }
        _companionBundleKeys.Clear();

        foreach (string key in _fixtureBundleKeys)
        {
            if (_chibiBundleKeys.Contains(key)) continue;
            if (_loadedBundles.TryGetValue(key, out var ab) && ab != null)
            {
                try { ab.Unload(true); } catch { }
            }
            _loadedBundles.Remove(key);
        }
        _fixtureBundleKeys.Clear();

        if (_chibiAnimator != null)
            _chibiAnimator.applyRootMotion = false;
        if (_chibiRoot != null)
        {
            _chibiRoot.transform.localPosition = Vector3.zero;
            _chibiRoot.transform.localRotation = Quaternion.identity;
        }
        UpdateFloorScale(0.95f);

        if (hadFixture && returnToIdle && _chibiAnimator != null)
        {
            string defEye = "normal";
            string defMouth = "smile01";
            if (_defaultFacialByUnit.TryGetValue(_currentUnitId, out var df))
            {
                defEye = df.eye;
                defMouth = df.mouth;
            }
            PlayMotionFromCommand(new MotionCommand
            {
                clipBase = _currentIdleClip,
                eyePreset = defEye,
                mouthPreset = defMouth,
                loop = true,
            });
            ApplyCameraPreset("front", immediate: false);
        }
    }

    private static Bounds ComputeCombinedBounds(GameObject root)
    {
        var rends = root.GetComponentsInChildren<Renderer>(true);
        Bounds b = new Bounds(new Vector3(0f, 0.45f, 0f), new Vector3(0.9f, 0.9f, 0.9f));
        bool init = false;
        foreach (var r in rends)
        {
            if (r == null || !r.enabled) continue;
            string n = r.gameObject.name.ToLowerInvariant();
            if (n.Contains("shadow") || n.Contains("collider")) continue;
            if (!init) { b = r.bounds; init = true; }
            else b.Encapsulate(r.bounds);
        }
        return b;
    }
}
