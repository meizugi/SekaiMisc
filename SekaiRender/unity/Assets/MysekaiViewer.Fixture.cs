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

        TimelineAsset chosen = LoadRequestedFixtureTimeline(tlAb, cmd.timelineName, _currentUnitId, _currentIsMale);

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

            int boundChibiTracks = 0;
            int boundFixIdx = 0;
            double maxAnimEnd = 0.0;
            AnimationTrack primaryChibiTrack = null;
            string boundCharTrackName = null;
            string detectedActionCode = null;

            foreach (var track in chosen.GetOutputTracks())
            {
                if (track == null) continue;
                string tn = track.name ?? "";

                if (track is AnimationTrack animTrack)
                {
                    foreach (var clip in track.GetClips())
                    {
                        if (clip != null && clip.end > maxAnimEnd)
                            maxAnimEnd = clip.end;
                    }
                    if (tn.IndexOf("Fixture", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        Animator targetFix = boundFixIdx < fixAnims.Length ? fixAnims[boundFixIdx] : fixAnim;
                        if (targetFix != null)
                            _fixtureDirector.SetGenericBinding(track, targetFix);
                        boundFixIdx++;
                    }
                    else if (boundChibiTracks == 0 ||
                             tn.IndexOf("Character", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             tn == _currentUnitId.ToString())
                    {
                        if (boundChibiTracks == 0 || tn == _currentUnitId.ToString())
                        {
                            _fixtureDirector.SetGenericBinding(track, _chibiAnimator);
                            primaryChibiTrack = animTrack;
                            boundCharTrackName = tn;
                            boundChibiTracks++;
                        }
                    }
                }
                else
                {
                    try { track.muted = true; } catch { }
                }
            }

            // Extract loc_startXXX code strictly from the bound chibi track (never from Fixture1 or an unbound track)
            if (primaryChibiTrack != null)
            {
                foreach (var clip in primaryChibiTrack.GetClips())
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

            // Place chibi & CharacterAnimator AnimationTrack at the fixture's exact loc_startXXX anchor point.
            // If the fixture has no loc_startXXX (e.g. birthday cakes, standalone pets), stand cleanly in front of its bounds
            // instead of spawning inside the fixture mesh at (0,0,0).
            Transform startLoc = FindFixtureStartLoc(_fixtureRoot, detectedActionCode);
            Vector3 anchorPos;
            Quaternion anchorRot;
            if (boundChibiTracks == 0)
            {
                // Pet-only / fixture-only animated prop (e.g. Tamagotchi collab egg1..4):
                // These pets are modeled facing -Z, so stand neatly beside the pet facing -Z toward the camera too.
                anchorPos = new Vector3(b.max.x + 0.36f, 0f, b.center.z);
                anchorRot = Quaternion.Euler(0f, 165f, 0f);
            }
            else if (startLoc != null)
            {
                anchorPos = startLoc.position;
                anchorRot = startLoc.rotation;
            }
            else
            {
                anchorPos = new Vector3(b.center.x, 0f, b.min.z - 0.34f);
                anchorRot = Quaternion.identity;
            }

            _chibiRoot.transform.SetPositionAndRotation(anchorPos, anchorRot);
            if (primaryChibiTrack != null)
            {
                primaryChibiTrack.trackOffset = TrackOffset.ApplyTransformOffsets;
                primaryChibiTrack.position = anchorPos;
                primaryChibiTrack.rotation = anchorRot;
            }

            double tlDur = 0.0;
            try { tlDur = chosen.duration; } catch { }
            _fixtureDuration = Math.Max(1.0, Math.Max(maxAnimEnd, tlDur));
            _fixtureLooping = cmd.loop || boundChibiTracks == 0;
            _fixtureHoldTimer = 0f;
            _fixtureHasChibiTrack = boundChibiTracks > 0;
            _fixtureActive = true;

            _fixtureDirector.time = 0.0;
            _fixtureDirector.Play();
            _fixtureDirector.Evaluate();

            // Extract authentic in-game ChangeEyePresetTrack / ChangeLipSyncPresetTrack cues from this Timeline
            ExtractFixtureFacialCues(chosen, boundCharTrackName);
            UpdateFixtureFacialCues(0.0);

            float faceYaw;
            Bounds frameBounds = b;
            if (boundChibiTracks == 0)
            {
                // Keep chibi gently idling beside animated pet fixtures, looking from the -Z front side of the pet
                PlayIdleBesideFixture();
                faceYaw = 0f;
                Bounds chibiBounds = ComputeCombinedBounds(_chibiRoot);
                if (chibiBounds.size.sqrMagnitude > 0.001f)
                    frameBounds.Encapsulate(chibiBounds);
            }
            else if (startLoc != null && (b.size.y > 1.55f || Vector3.Distance(startLoc.position, b.center) > 1.15f))
            {
                // Tall walk-in buildings (Boutique, Cafe, Sweet Shop): always frame from the front entrance side (startLoc -> building)
                Vector3 toCenter = b.center - startLoc.position;
                toCenter.y = 0f;
                faceYaw = toCenter.sqrMagnitude > 0.001f
                    ? Mathf.Atan2(toCenter.x, toCenter.z) * Mathf.Rad2Deg
                    : 0f;
            }
            else
            {
                double probeT = Math.Min(_fixtureDuration * 0.50, 3.6);
                _fixtureDirector.time = probeT;
                _fixtureDirector.Evaluate();
                faceYaw = DetectChibiFacingYaw();
                _fixtureDirector.time = 0.0;
                _fixtureDirector.Evaluate();
            }

            bool snapCam = !string.IsNullOrEmpty(_cfg?.capturePath);
            FrameFixtureBounds(frameBounds, faceYaw, snapCam);

            Debug.Log($"[MysekaiViewer] Playing fixture '{cmd.fixtureName}' timeline='{chosen.name}' dur={_fixtureDuration:F2}s chibiTracks={boundChibiTracks} startLoc={(startLoc != null ? startLoc.name : "front_bounds")} pos={anchorPos} faceYaw={faceYaw:F1}");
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

    private void ReplayCurrentAction()
    {
        if (_fixtureActive && _fixtureDirector != null)
        {
            _fixtureHoldTimer = 0f;
            _lastEyeCueIdx = -1;
            _lastMouthCueIdx = -1;
            _fixtureDirector.time = 0.0;
            _fixtureDirector.Play();
            _fixtureDirector.Evaluate();
            UpdateFixtureFacialCues(0.0);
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

    private static TimelineAsset LoadRequestedFixtureTimeline(AssetBundle tlAb, string requestedName, int unitId, bool isMale)
    {
        if (tlAb == null) return null;

        string[] assetPaths = tlAb.GetAllAssetNames();
        var playablePaths = new List<string>();
        foreach (string ap in assetPaths)
        {
            if (!string.IsNullOrEmpty(ap) && ap.EndsWith(".playable", StringComparison.OrdinalIgnoreCase))
                playablePaths.Add(ap);
        }

        // 1. Exact AssetBundle path match for requested timelineName (e.g. .../tl_ext0025_fixture_boutique1_ex01.playable)
        if (!string.IsNullOrEmpty(requestedName))
        {
            string reqLower = requestedName.Trim().ToLowerInvariant();
            string suffix = "/" + reqLower + ".playable";
            string folderToken = "/" + reqLower + "/";
            foreach (string ap in playablePaths)
            {
                string al = ap.ToLowerInvariant();
                if (al.EndsWith(suffix, StringComparison.Ordinal) || al.Contains(folderToken))
                {
                    var exact = tlAb.LoadAsset<TimelineAsset>(ap);
                    if (exact != null)
                    {
                        Debug.Log($"[MysekaiViewer] Matched requested timeline by asset path: {ap}");
                        return exact;
                    }
                }
            }
        }

        // 2. Fallback: score every .playable in the bundle, strongly preferring solo CharacterAnimator timelines
        //    and gender/unit matches over 2-character duo (_099_) timelines.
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
            double maxEnd = 0.0;

            foreach (var track in tl.GetOutputTracks())
            {
                if (!(track is AnimationTrack)) continue;
                string tn = track.name ?? "";
                if (tn.IndexOf("Fixture", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                charTrackCount++;
                if (tn.IndexOf("Character", StringComparison.OrdinalIgnoreCase) >= 0)
                    hasGenericCharTrack = true;
                if (tn == unitStr)
                    hasUnitTrack = true;
                foreach (var clip in track.GetClips())
                {
                    if (clip == null) continue;
                    if (clip.end > maxEnd) maxEnd = clip.end;
                    if (clip.asset is AnimationPlayableAsset apa && apa.clip != null && !string.IsNullOrEmpty(apa.clip.name))
                        realClipCount++;
                }
            }

            bool isMultiChar = al.Contains("_099_") || charTrackCount > 1;
            int score = (realClipCount > 0 ? 100 : -500);
            if (hasUnitTrack || al.Contains(unitTag)) score += 160;
            if (!isMultiChar && hasGenericCharTrack) score += 200;
            else if (!isMultiChar) score += 80;
            else score -= 120;

            if (al.Contains(genderTag) || al.EndsWith(genderEnd, StringComparison.Ordinal)) score += 45;
            else if (al.Contains(otherGenderTag) || al.EndsWith(otherGenderEnd, StringComparison.Ordinal)) score -= 35;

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
            Debug.Log($"[MysekaiViewer] Selected best timeline ({bestScore}): {bestPath}");
            return best;
        }

        // Last-resort fallback if bundle has TimelineAssets without .playable container paths
        var allTls = tlAb.LoadAllAssets<TimelineAsset>();
        return allTls.Length > 0 ? allTls[0] : null;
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

    private static Transform FindFixtureStartLoc(GameObject fixtureRoot, string actionCode)
    {
        if (fixtureRoot == null) return null;
        var all = fixtureRoot.GetComponentsInChildren<Transform>(true);
        if (!string.IsNullOrEmpty(actionCode))
        {
            string exact = "loc_start" + actionCode;
            foreach (var t in all)
            {
                if (t != null && string.Equals(t.name, exact, StringComparison.OrdinalIgnoreCase))
                    return t;
            }
            foreach (var t in all)
            {
                if (t != null && t.name.StartsWith(exact, StringComparison.OrdinalIgnoreCase))
                    return t;
            }
        }
        foreach (string pref in new[] { "loc_start013", "loc_start011", "loc_start012", "loc_start014" })
        {
            foreach (var t in all)
            {
                if (t != null && string.Equals(t.name, pref, StringComparison.OrdinalIgnoreCase))
                    return t;
            }
        }
        foreach (var t in all)
        {
            if (t != null && t.name.StartsWith("loc_start", StringComparison.OrdinalIgnoreCase))
                return t;
        }
        return null;
    }

    private float DetectChibiFacingYaw()
    {
        if (_chibiRoot == null) return 180f;
        Vector3 fwd = _chibiAnimator != null ? _chibiAnimator.transform.forward : _chibiRoot.transform.forward;
        if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.forward;
        if (Vector3.Dot(fwd, Vector3.forward) > 0.999f && _chibiAnimator != null)
        {
            var head = _chibiAnimator.GetBoneTransform(HumanBodyBones.Head) ?? _chibiAnimator.GetBoneTransform(HumanBodyBones.Chest);
            if (head != null)
            {
                Vector3 hf = head.forward;
                hf.y = 0f;
                if (hf.sqrMagnitude > 0.01f) fwd = hf.normalized;
            }
        }
        fwd.y = 0f;
        if (fwd.sqrMagnitude < 0.001f) return 180f;
        fwd.Normalize();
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
        _fixtureEyeCues.Clear();
        _fixtureMouthCues.Clear();
        _lastEyeCueIdx = -1;
        _lastMouthCueIdx = -1;
        if (timeline == null) return;

        string unitStr = _currentUnitId.ToString();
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
            if (tn == unitStr) score += 1000;
            else if (!string.IsNullOrEmpty(boundCharTrackName) && tn == boundCharTrackName) score += 600;
            else if (!int.TryParse(tn, out _)) score += 300; // generic single-character track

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
                _fixtureEyeCues.Add(new EyeCue
                {
                    time = clip.start,
                    preset = new EyePreset { openIdx = openIdx, closeIdx = closeIdx, blinkEnabled = blink },
                });
            }
            _fixtureEyeCues.Sort((a, b) => a.time.CompareTo(b.time));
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
                _fixtureMouthCues.Add(new MouthCue
                {
                    time = clip.start,
                    preset = new MouthPreset { closeIdx = closeIdx, openIdx = openIdx },
                });
            }
            _fixtureMouthCues.Sort((a, b) => a.time.CompareTo(b.time));
        }

        if (_fixtureEyeCues.Count > 0 || _fixtureMouthCues.Count > 0)
            Debug.Log($"[MysekaiViewer] Loaded fixture facial cues: eye={_fixtureEyeCues.Count}, mouth={_fixtureMouthCues.Count}");
    }

    private void UpdateFixtureFacialCues(double directorTime)
    {
        if (_fixtureEyeCues.Count > 0)
        {
            int idx = -1;
            for (int i = 0; i < _fixtureEyeCues.Count; i++)
            {
                if (_fixtureEyeCues[i].time <= directorTime + 0.005)
                    idx = i;
                else
                    break;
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
                if (_fixtureMouthCues[i].time <= directorTime + 0.005)
                    idx = i;
                else
                    break;
            }
            if (idx >= 0 && idx != _lastMouthCueIdx)
            {
                _lastMouthCueIdx = idx;
                _activeMouth = _fixtureMouthCues[idx].preset;
                ApplyMouthIndex(_activeMouth.closeIdx);
            }
        }
    }

    private void UpdateFixturePlayback(float dt)
    {
        if (!_fixtureActive || _fixtureDirector == null) return;

        if (_fixtureDirector.time >= _fixtureDuration - 0.02)
        {
            if (_fixtureLooping)
            {
                _lastEyeCueIdx = -1;
                _lastMouthCueIdx = -1;
                _fixtureDirector.time = 0.0;
                _fixtureDirector.Evaluate();
                UpdateFixtureFacialCues(0.0);
                return;
            }
            // Keep furniture intact and hold the final pose until the user clicks Replay, Clear Furniture, or another motion.
            _fixtureDirector.time = _fixtureDuration;
            _fixtureDirector.Evaluate();
        }
        UpdateFixtureFacialCues(_fixtureDirector.time);
    }

    private void ClearActiveFixture(bool returnToIdle)
    {
        bool hadFixture = _fixtureRoot != null || _fixtureActive;
        _fixtureActive = false;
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
        if (_fixtureRoot != null)
        {
            Destroy(_fixtureRoot);
            _fixtureRoot = null;
        }
        foreach (string key in _fixtureBundleKeys)
        {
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
