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

        // Load official MySEKAI emoticon prefabs & decoded fixture SE clips
        if (cmd.emoticonBundles != null)
        {
            foreach (var eb in cmd.emoticonBundles)
            {
                if (eb == null || string.IsNullOrEmpty(eb.name) || string.IsNullOrEmpty(eb.path) || !File.Exists(eb.path)) continue;
                string full = Path.GetFullPath(eb.path);
                AssetBundle emAb = GetOrLoadBundle(full);
                if (emAb != null)
                {
                    if (!_fixtureBundleKeys.Contains(full)) _fixtureBundleKeys.Add(full);
                    if (!_emoticonPrefabs.ContainsKey(eb.name))
                    {
                        var pref = emAb.LoadAllAssets<GameObject>().FirstOrDefault(g => g != null);
                        if (pref != null) _emoticonPrefabs[eb.name] = pref;
                    }
                }
            }
        }
        if (cmd.seAudioMap != null)
        {
            foreach (var se in cmd.seAudioMap)
            {
                if (se == null || string.IsNullOrEmpty(se.key) || string.IsNullOrEmpty(se.path) || !File.Exists(se.path)) continue;
                if (!_seAudioClips.ContainsKey(se.key))
                {
                    try
                    {
                        var clip = WavLoader.LoadClip(se.path);
                        if (clip != null) _seAudioClips[se.key] = clip;
                    }
                    catch { }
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
            int boundControlEffects = 0;
            double maxAnimEnd = 0.0;
            var charTracks = new List<AnimationTrack>();
            bool hasExactCharTrack = HasExactCharacterAnimatorTrack(chosen);

            _fixtureHasLoopWindow = false;
            _fixtureLoopStart = 0.0;
            _fixtureLoopEnd = 0.0;

            var fixtureParticles = CollectFixtureParticles(_fixtureRoot);
            Dictionary<ControlPlayableAsset, string> effectBindByAsset = null;
            Dictionary<PropertyName, string> effectBindByExposed = null;

            foreach (var track in chosen.GetOutputTracks())
            {
                if (track == null) continue;
                string tn = track.name ?? "";
                string typeName = track.GetType().Name ?? "";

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
                else if (track is ControlTrack controlTrack)
                {
                    int boundOnTrack = BindControlTrackEffects(
                        controlTrack, _fixtureDirector, fixtureParticles, tlAb, chosen,
                        ref effectBindByAsset, ref effectBindByExposed);
                    boundControlEffects += boundOnTrack;
                    try { track.muted = boundOnTrack == 0; } catch { }
                }
                else
                {
                    // Extract official JP LoopFlagTrack / FixtureIdleAnimationLoopFlagTrack windows
                    // (from LoopFlagBehaviour.OnBehaviourPause / FixtureIdleAnimationLoopFlagBehaviour.OnBehaviourPause)
                    // while keeping the track muted so stubbed in-game NPC/EventDispatcher calls never fire.
                    if (typeName.IndexOf("LoopFlag", StringComparison.OrdinalIgnoreCase) >= 0)
                        ExtractLoopFlagWindow(track);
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
            _fixtureLooping = cmd.loop || boundChibiTracks == 0 || _fixtureHasLoopWindow;
            _fixtureHasChibiTrack = boundChibiTracks > 0;
            _fixtureActive = true;
            _fixtureFinished = false;

            _fixtureDirector.time = 0.0;
            _fixtureDirector.Play();
            _fixtureDirector.Evaluate();

            // Extract authentic in-game ChangeEyePresetTrack / ChangeLipSyncPresetTrack / LipSyncState / BlinkState / Emoticon / SE cues per actor
            ExtractFixtureFacialCues(chosen, primaryBoundTrackName);
            for (int ci = 0; ci < _companions.Count; ci++)
            {
                var comp = _companions[ci];
                comp.headBone = FindChibiHeadBone(comp.root);
                ExtractActorFacialCues(
                    chosen, comp.unitId, comp.boundTrackName,
                    comp.eyeCues, comp.mouthCues,
                    comp.lipSyncWindows, comp.blinkWindows, comp.emoticonCues);
                comp.lastEyeCueIdx = -1;
                comp.lastMouthCueIdx = -1;
                comp.activeMouthAppliedIdx = -1;
                comp.blinkSuppressed = false;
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

            Debug.Log($"[MysekaiViewer] Playing fixture '{cmd.fixtureName}' timeline='{chosen.name}' surface='{requestedSurface}' elevY={fixtureElevY:F2} dur={_fixtureDuration:F2}s actors={1 + _companions.Count} chibiTracks={boundChibiTracks} fxBound={boundControlEffects} loopWin={(_fixtureHasLoopWindow ? $"{_fixtureLoopStart:F2}-{_fixtureLoopEnd:F2}s" : "none")} startLoc={(primaryStartLoc != null ? primaryStartLoc.name : "front_bounds")} faceYaw={faceYaw:F1}");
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
            RebindChibiMaterials(comp.root, comp.eyeMats, comp.mouthMats, _fixtureClonedMaterials);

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
            _lastEyeCueIdx = -1;
            _lastMouthCueIdx = -1;
            _activeMouthAppliedIdx = -1;
            _lastFixtureCharEyeIdx = -1;
            _lastFixtureCharMouthIdx = -1;
            ResetFixtureSeTriggers();
            if (_chibiAnimator != null) _chibiAnimator.applyRootMotion = true;
            if (_chibiRoot != null) _chibiRoot.transform.SetPositionAndRotation(_primaryAnchorPos, _primaryAnchorRot);
            for (int i = 0; i < _companions.Count; i++)
            {
                var c = _companions[i];
                c.lastEyeCueIdx = -1;
                c.lastMouthCueIdx = -1;
                c.activeMouthAppliedIdx = -1;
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
        _fixtureClonedMaterials.Add(topMat);
        if (topMat.HasProperty("_BaseMap")) topMat.SetTexture("_BaseMap", Texture2D.whiteTexture);
        if (topMat.HasProperty("_MainTex")) topMat.SetTexture("_MainTex", Texture2D.whiteTexture);
        if (topMat.HasProperty("_BaseColor")) topMat.SetColor("_BaseColor", topCol);
        if (topMat.HasProperty("_Color")) topMat.SetColor("_Color", topCol);
        if (topMat.HasProperty("_Smoothness")) topMat.SetFloat("_Smoothness", 0.12f);
        Material legMat = new Material(sh);
        _fixtureClonedMaterials.Add(legMat);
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

    private static Dictionary<string, GameObject> CollectFixtureParticles(GameObject fixtureRoot)
    {
        var map = new Dictionary<string, GameObject>(StringComparer.OrdinalIgnoreCase);
        if (fixtureRoot == null) return map;
        foreach (var ps in fixtureRoot.GetComponentsInChildren<ParticleSystem>(true))
        {
            if (ps == null || ps.gameObject == null) continue;
            string n = ps.gameObject.name;
            if (!string.IsNullOrEmpty(n) && !map.ContainsKey(n))
                map[n] = ps.gameObject;
        }
        return map;
    }

    private static void CollectTimelineEffectBindings(
        AssetBundle tlAb,
        TimelineAsset chosen,
        Dictionary<ControlPlayableAsset, string> byAsset,
        Dictionary<PropertyName, string> byExposed)
    {
        if (tlAb == null || chosen == null) return;
        try
        {
            var prefabs = tlAb.LoadAllAssets<GameObject>();
            if (prefabs == null || prefabs.Length == 0) return;

            // Prefer the NPCFixtureTimelineView prefab whose PlayableDirector references `chosen`
            MonoBehaviour matchedView = null;
            MonoBehaviour fallbackView = null;
            foreach (var go in prefabs)
            {
                if (go == null) continue;
                foreach (var mb in go.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (mb == null) continue;
                    string tn = mb.GetType().Name ?? "";
                    if (tn != "NPCFixtureTimelineView" && tn != "PlayerFixtureTimelineView") continue;
                    if (fallbackView == null) fallbackView = mb;
                    var dir = GetFieldOrPropValue(mb, "_playableDirector") as PlayableDirector
                              ?? go.GetComponentInChildren<PlayableDirector>(true);
                    if (dir != null && dir.playableAsset == chosen)
                    {
                        matchedView = mb;
                        break;
                    }
                }
                if (matchedView != null) break;
            }

            var targetView = matchedView ?? fallbackView;
            if (targetView == null) return;
            var listObj = GetFieldOrPropValue(targetView, "_effectDataList") as System.Collections.IEnumerable;
            if (listObj == null) return;

            foreach (var entry in listObj)
            {
                if (entry == null) continue;
                string bindName = GetFieldOrPropValue(entry, "BindName") as string;
                if (string.IsNullOrEmpty(bindName)) continue;
                var cpa = GetFieldOrPropValue(entry, "ControlPlayableAsset") as ControlPlayableAsset;
                if (cpa != null && !byAsset.ContainsKey(cpa))
                    byAsset[cpa] = bindName;
                object expObj = GetFieldOrPropValue(entry, "ExposedName");
                if (expObj is PropertyName pn && !PropertyName.IsNullOrEmpty(pn) && !byExposed.ContainsKey(pn))
                    byExposed[pn] = bindName;
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[MysekaiViewer] Effect binding metadata scan warning: {ex.Message}");
        }
    }

    private static int BindControlTrackEffects(
        ControlTrack track,
        PlayableDirector director,
        Dictionary<string, GameObject> fixtureParticles,
        AssetBundle tlAb,
        TimelineAsset chosen,
        ref Dictionary<ControlPlayableAsset, string> byAsset,
        ref Dictionary<PropertyName, string> byExposed)
    {
        if (track == null || director == null) return 0;
        int bound = 0;
        foreach (var clip in track.GetClips())
        {
            if (clip == null || !(clip.asset is ControlPlayableAsset cpa)) continue;
            if (cpa.prefabGameObject != null)
            {
                bound++;
                continue;
            }
            PropertyName expName = cpa.sourceGameObject.exposedName;
            if (PropertyName.IsNullOrEmpty(expName)) continue;

            // Fast path: ControlTrack clip displayName usually matches the fixture ParticleSystem GameObject directly
            string displayKey = (clip.displayName ?? "").Trim();
            if (!string.IsNullOrEmpty(displayKey) &&
                fixtureParticles.TryGetValue(displayKey, out var directGo) && directGo != null)
            {
                director.SetReferenceValue(expName, directGo);
                bound++;
                continue;
            }

            // Fallback: lazily scan NPCFixtureTimelineView._effectDataList only when displayName didn't match
            if (byAsset == null)
            {
                byAsset = new Dictionary<ControlPlayableAsset, string>();
                byExposed = new Dictionary<PropertyName, string>();
                CollectTimelineEffectBindings(tlAb, chosen, byAsset, byExposed);
            }

            string bindName = null;
            if (!byAsset.TryGetValue(cpa, out bindName) || string.IsNullOrEmpty(bindName))
                byExposed.TryGetValue(expName, out bindName);
            if (string.IsNullOrEmpty(bindName)) continue;

            if (fixtureParticles.TryGetValue(bindName.Trim(), out var targetGo) && targetGo != null)
            {
                director.SetReferenceValue(expName, targetGo);
                bound++;
            }
        }
        return bound;
    }

    private void ExtractLoopFlagWindow(TrackAsset track)
    {
        if (track == null) return;
        foreach (var clip in track.GetClips())
        {
            if (clip == null || clip.asset == null || clip.duration <= 0.05) continue;
            string assetType = clip.asset.GetType().Name ?? "";
            if (assetType == "LoopFlagClip")
            {
                object lfObj = GetFieldOrPropValue(clip.asset, "_loopFlag");
                bool isLoop = lfObj is bool b && b;
                if (isLoop)
                {
                    _fixtureHasLoopWindow = true;
                    _fixtureLoopStart = clip.start;
                    _fixtureLoopEnd = clip.end;
                    return;
                }
            }
            else if (assetType == "FixtureIdleAnimationLoopFlagClip")
            {
                int loopCount = ConvertToInt(GetFieldOrPropValue(clip.asset, "_loopCount"), 0);
                if (loopCount > 0)
                {
                    _fixtureHasLoopWindow = true;
                    _fixtureLoopStart = clip.start;
                    _fixtureLoopEnd = clip.end;
                    return;
                }
            }
        }
    }

    private void UpdateFixturePlayback(float dt)
    {
        if (!_fixtureActive || _fixtureDirector == null) return;
        if (_fixtureFinished) return;

        // Official in-game LoopFlagBehaviour.OnBehaviourPause behavior:
        // rewind PlayableDirector.time by the LoopFlagClip duration to seamlessly loop the middle section.
        if (_fixtureLooping && _fixtureHasLoopWindow && _fixtureLoopEnd > _fixtureLoopStart + 0.05)
        {
            double loopTrig = _fixtureLoopEnd - 0.03;
            if (_fixtureDirector.time >= loopTrig)
            {
                double loopDur = _fixtureLoopEnd - _fixtureLoopStart;
                double nextT = _fixtureLoopStart + ((_fixtureDirector.time - _fixtureLoopStart) % loopDur);
                if (nextT < _fixtureLoopStart || nextT >= _fixtureLoopEnd) nextT = _fixtureLoopStart;
                _lastEyeCueIdx = -1;
                _lastMouthCueIdx = -1;
                _activeMouthAppliedIdx = -1;
                _lastFixtureCharEyeIdx = -1;
                _lastFixtureCharMouthIdx = -1;
                for (int i = 0; i < _fixtureSeCues.Count; i++)
                {
                    if (_fixtureSeCues[i].start >= _fixtureLoopStart - 0.05)
                    {
                        var sc = _fixtureSeCues[i];
                        sc.triggered = false;
                        sc.stopped = false;
                        _fixtureSeCues[i] = sc;
                    }
                }
                for (int i = 0; i < _companions.Count; i++)
                {
                    _companions[i].lastEyeCueIdx = -1;
                    _companions[i].lastMouthCueIdx = -1;
                    _companions[i].activeMouthAppliedIdx = -1;
                }
                _fixtureDirector.time = nextT;
                _fixtureDirector.Evaluate();
                UpdateFixtureFacialCues(nextT);
                return;
            }
        }

        double holdTime = Math.Max(0.0, _fixtureDuration - 0.05);
        if (_fixtureDirector.time >= holdTime)
        {
            if (_fixtureLooping)
            {
                _lastEyeCueIdx = -1;
                _lastMouthCueIdx = -1;
                _activeMouthAppliedIdx = -1;
                _lastFixtureCharEyeIdx = -1;
                _lastFixtureCharMouthIdx = -1;
                ResetFixtureSeTriggers();
                for (int i = 0; i < _companions.Count; i++)
                {
                    _companions[i].lastEyeCueIdx = -1;
                    _companions[i].lastMouthCueIdx = -1;
                    _companions[i].activeMouthAppliedIdx = -1;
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
        _fixtureHasLoopWindow = false;
        _fixtureLoopStart = 0.0;
        _fixtureLoopEnd = 0.0;
        _fixtureEyeCues.Clear();
        _fixtureMouthCues.Clear();
        _fixtureLipSyncWindows.Clear();
        _fixtureBlinkWindows.Clear();
        DestroyEmoticonInstances(_fixtureEmoticonCues);
        _fixtureEmoticonCues.Clear();
        ResetFixtureSeTriggers();
        _fixtureSeCues.Clear();
        _fixtureCharEyeCues.Clear();
        _fixtureCharMouthCues.Clear();
        _fixtureCharEyeMats.Clear();
        _fixtureCharMouthMats.Clear();
        _emoticonPrefabs.Clear();
        _blinkSuppressed = false;
        _activeMouthAppliedIdx = -1;
        _lastFixtureCharEyeIdx = -1;
        _lastFixtureCharMouthIdx = -1;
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
            DestroyEmoticonInstances(comp.emoticonCues);
            comp.emoticonCues.Clear();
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
        DestroyTrackedMaterials(_fixtureClonedMaterials);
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
