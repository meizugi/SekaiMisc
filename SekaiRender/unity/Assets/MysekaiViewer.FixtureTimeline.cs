using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Timeline;

public partial class MysekaiViewer
{
    // =========================================================================
    // Fixture Timeline Selection, Track Filtering, Anchors & Facial Cues
    // =========================================================================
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

    private static Transform FindChibiHeadBone(GameObject root)
    {
        if (root == null) return null;
        foreach (var t in root.GetComponentsInChildren<Transform>(true))
        {
            if (t == null) continue;
            string n = t.name;
            if (string.Equals(n, "Head", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(n, "J_Head", StringComparison.OrdinalIgnoreCase) ||
                n.EndsWith("_Head", StringComparison.OrdinalIgnoreCase))
                return t;
        }
        return root.transform;
    }

    private void ExtractFixtureFacialCues(TimelineAsset timeline, string boundCharTrackName)
    {
        _lastEyeCueIdx = -1;
        _lastMouthCueIdx = -1;
        _activeMouthAppliedIdx = -1;
        _blinkSuppressed = false;
        _primaryHeadBone = FindChibiHeadBone(_chibiRoot);
        ExtractActorFacialCues(
            timeline, _currentUnitId, boundCharTrackName,
            _fixtureEyeCues, _fixtureMouthCues,
            _fixtureLipSyncWindows, _fixtureBlinkWindows, _fixtureEmoticonCues);
        ExtractFixtureGlobalTracks(timeline);
    }

    private void ExtractFixtureGlobalTracks(TimelineAsset timeline)
    {
        _fixtureSeCues.Clear();
        _fixtureCharEyeCues.Clear();
        _fixtureCharMouthCues.Clear();
        _lastFixtureCharEyeIdx = -1;
        _lastFixtureCharMouthIdx = -1;
        if (timeline == null) return;

        foreach (var track in timeline.GetOutputTracks())
        {
            if (track == null) continue;
            string typeName = track.GetType().Name;
            if (typeName == "SETrack")
            {
                foreach (var clip in track.GetClips())
                {
                    if (clip == null || clip.asset == null) continue;
                    string cueName = GetFieldOrPropValue(clip.asset, "_cueName") as string;
                    if (string.IsNullOrEmpty(cueName)) continue;
                    bool stopOnExit = ConvertToInt(GetFieldOrPropValue(clip.asset, "_stopOnClipExit"), 0) != 0;
                    _fixtureSeCues.Add(new SeCue
                    {
                        start = clip.start,
                        end = clip.end,
                        cueName = cueName.Trim(),
                        stopOnExit = stopOnExit,
                    });
                }
            }
            else if (typeName == "ChangeFixtureCharacterEyeTextureTrack")
            {
                foreach (var clip in track.GetClips())
                {
                    if (clip == null || clip.asset == null) continue;
                    int idx = ConvertToInt(GetFieldOrPropValue(clip.asset, "_textureIndex"), -1);
                    if (idx >= 0)
                        _fixtureCharEyeCues.Add(new IntTextureCue { time = clip.start, texIndex = idx + 1 });
                }
            }
            else if (typeName == "ChangeFixtureCharacterMouthTextureTrack")
            {
                foreach (var clip in track.GetClips())
                {
                    if (clip == null || clip.asset == null) continue;
                    int idx = ConvertToInt(GetFieldOrPropValue(clip.asset, "_textureIndex"), -1);
                    if (idx >= 0)
                        _fixtureCharMouthCues.Add(new IntTextureCue { time = clip.start, texIndex = idx + 1 });
                }
            }
            else if (typeName == "FixtureCharacterEmoticonTrack" && _fixtureEmoticonCues.Count == 0)
            {
                foreach (var clip in track.GetClips())
                {
                    if (clip == null || clip.asset == null) continue;
                    int selIdx = ConvertToInt(GetFieldOrPropValue(clip.asset, "SelectIndex"), -1);
                    var listObj = GetFieldOrPropValue(clip.asset, "EmoticonNameList") as System.Collections.IList;
                    if (listObj != null && selIdx >= 0 && selIdx < listObj.Count && listObj[selIdx] is string ename && !string.IsNullOrEmpty(ename))
                    {
                        _fixtureEmoticonCues.Add(new EmoticonCue { start = clip.start, end = clip.end, emoticonName = ename.Trim() });
                    }
                }
            }
        }
        _fixtureSeCues.Sort((a, b) => a.start.CompareTo(b.start));
        _fixtureCharEyeCues.Sort((a, b) => a.time.CompareTo(b.time));
        _fixtureCharMouthCues.Sort((a, b) => a.time.CompareTo(b.time));
    }

    private void ExtractActorFacialCues(
        TimelineAsset timeline, int unitId, string boundCharTrackName,
        List<EyeCue> eyeCues, List<MouthCue> mouthCues,
        List<TimeWindow> lipWindows, List<TimeWindow> blinkWindows, List<EmoticonCue> emoticonCues)
    {
        eyeCues.Clear();
        mouthCues.Clear();
        lipWindows.Clear();
        blinkWindows.Clear();
        DestroyEmoticonInstances(emoticonCues);
        emoticonCues.Clear();
        if (timeline == null) return;

        string unitStr = unitId.ToString();
        string trackStr = (boundCharTrackName ?? "").Trim();
        TrackAsset bestEyeTrack = null;
        int bestEyeScore = int.MinValue;
        TrackAsset bestMouthTrack = null;
        int bestMouthScore = int.MinValue;
        TrackAsset bestLipStateTrack = null;
        int bestLipStateScore = int.MinValue;
        TrackAsset bestBlinkStateTrack = null;
        int bestBlinkStateScore = int.MinValue;
        TrackAsset bestEmoticonTrack = null;
        int bestEmoticonScore = int.MinValue;

        foreach (var track in timeline.GetOutputTracks())
        {
            if (track == null) continue;
            string typeName = track.GetType().Name;
            bool isEye = typeName == "ChangeEyePresetTrack";
            bool isMouth = typeName == "ChangeLipSyncPresetTrack";
            bool isLipState = typeName == "ChangeLipSyncStateTrack";
            bool isBlinkState = typeName == "ChangeBlinkStateTrack";
            bool isEmoticon = typeName == "EmoticonTrack";
            if (!isEye && !isMouth && !isLipState && !isBlinkState && !isEmoticon) continue;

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

            if (isEye && score > bestEyeScore) { bestEyeScore = score; bestEyeTrack = track; }
            else if (isMouth && score > bestMouthScore) { bestMouthScore = score; bestMouthTrack = track; }
            else if (isLipState && score > bestLipStateScore) { bestLipStateScore = score; bestLipStateTrack = track; }
            else if (isBlinkState && score > bestBlinkStateScore) { bestBlinkStateScore = score; bestBlinkStateTrack = track; }
            else if (isEmoticon && score > bestEmoticonScore) { bestEmoticonScore = score; bestEmoticonTrack = track; }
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
                int midIdx = ConvertToInt(GetFieldOrPropValue(item, "MiddleLipSyncIndex"), -1);
                int openIdx = ConvertToInt(GetFieldOrPropValue(item, "OpenLipSyncIndex"), closeIdx);
                mouthCues.Add(new MouthCue
                {
                    time = clip.start,
                    preset = new MouthPreset { closeIdx = closeIdx, middleIdx = midIdx, openIdx = openIdx },
                });
            }
            mouthCues.Sort((a, b) => a.time.CompareTo(b.time));
        }

        if (bestLipStateTrack != null)
        {
            foreach (var clip in bestLipStateTrack.GetClips())
            {
                if (clip == null) continue;
                lipWindows.Add(new TimeWindow { start = clip.start, end = clip.end });
            }
        }

        if (bestBlinkStateTrack != null)
        {
            foreach (var clip in bestBlinkStateTrack.GetClips())
            {
                if (clip == null) continue;
                blinkWindows.Add(new TimeWindow { start = clip.start, end = clip.end });
            }
        }

        if (bestEmoticonTrack != null)
        {
            foreach (var clip in bestEmoticonTrack.GetClips())
            {
                if (clip == null || clip.asset == null) continue;
                int selIdx = ConvertToInt(GetFieldOrPropValue(clip.asset, "SelectIndex"), -1);
                var listObj = GetFieldOrPropValue(clip.asset, "EmoticonNames") as System.Collections.IList;
                if (listObj == null || selIdx < 0 || selIdx >= listObj.Count) continue;
                string ename = listObj[selIdx] as string;
                if (string.IsNullOrEmpty(ename)) continue;
                emoticonCues.Add(new EmoticonCue { start = clip.start, end = clip.end, emoticonName = ename.Trim() });
            }
            emoticonCues.Sort((a, b) => a.start.CompareTo(b.start));
        }

        if (eyeCues.Count > 0 || mouthCues.Count > 0 || lipWindows.Count > 0 || emoticonCues.Count > 0)
            Debug.Log($"[MysekaiViewer] Loaded fixture facial cues (unit={unitId}, track='{trackStr}'): eye={eyeCues.Count}, mouth={mouthCues.Count}, lipState={lipWindows.Count}, blinkState={blinkWindows.Count}, emoticon={emoticonCues.Count}");
    }

    private static bool IsTimeInWindows(double t, List<TimeWindow> windows)
    {
        for (int i = 0; i < windows.Count; i++)
        {
            if (t >= windows[i].start - 0.005 && t <= windows[i].end + 0.005)
                return true;
        }
        return false;
    }

    private static int EvaluateLipSyncMouthIndex(MouthPreset preset, bool lipActive, double t)
    {
        if (!lipActive || preset.openIdx <= 0 || preset.openIdx == preset.closeIdx)
            return preset.closeIdx;
        // Authentic 7.5 Hz speech mouth cycle across Close -> Middle (optional) -> Open
        int phase = (int)Math.Floor(t * 7.5) % (preset.middleIdx > 0 ? 4 : 2);
        if (preset.middleIdx > 0)
        {
            if (phase == 1 || phase == 3) return preset.middleIdx;
            return phase == 2 ? preset.openIdx : preset.closeIdx;
        }
        return phase == 1 ? preset.openIdx : preset.closeIdx;
    }

    private void UpdateActorEmoticons(double directorTime, List<EmoticonCue> cues, Transform headBone, GameObject fallbackRoot)
    {
        if (cues == null || cues.Count == 0) return;
        for (int i = 0; i < cues.Count; i++)
        {
            var cue = cues[i];
            bool active = directorTime >= cue.start - 0.01 && directorTime <= cue.end + 0.01;
            if (active)
            {
                if (cue.instance == null && _emoticonPrefabs.TryGetValue(cue.emoticonName, out var prefab) && prefab != null)
                {
                    cue.instance = Instantiate(prefab, _stageRoot);
                    cue.instance.name = "Emote_" + cue.emoticonName;
                    Shader spriteSh = FindDesktopShader("Sprites/Default", "Universal Render Pipeline/Unlit", "Unlit/Transparent");
                    foreach (var sr in cue.instance.GetComponentsInChildren<SpriteRenderer>(true))
                    {
                        if (sr != null && sr.sharedMaterial != null)
                        {
                            var m = new Material(spriteSh);
                            if (sr.sprite != null && sr.sprite.texture != null) m.mainTexture = sr.sprite.texture;
                            m.color = sr.color;
                            sr.sharedMaterial = m;
                            sr.sortingOrder = 50;
                            _fixtureClonedMaterials.Add(m);
                        }
                    }
                    cues[i] = cue;
                }
                if (cue.instance != null)
                {
                    if (!cue.instance.activeSelf) cue.instance.SetActive(true);
                    Vector3 anchor = headBone != null
                        ? headBone.position + new Vector3(0f, 0.34f, 0f)
                        : (fallbackRoot != null ? fallbackRoot.transform.position + new Vector3(0f, 0.88f, 0f) : new Vector3(0f, 0.9f, 0f));
                    cue.instance.transform.position = anchor;
                    if (_cam != null)
                        cue.instance.transform.rotation = _cam.transform.rotation;
                    cue.instance.transform.localScale = Vector3.one * 0.45f;
                }
            }
            else if (cue.instance != null && cue.instance.activeSelf)
            {
                cue.instance.SetActive(false);
            }
        }
    }

    private static void DestroyEmoticonInstances(List<EmoticonCue> cues)
    {
        if (cues == null) return;
        for (int i = 0; i < cues.Count; i++)
        {
            if (cues[i].instance != null)
            {
                Destroy(cues[i].instance);
                var c = cues[i];
                c.instance = null;
                cues[i] = c;
            }
        }
    }

    private void UpdateFixtureSeCues(double directorTime)
    {
        if (_seAudioSource == null || _fixtureSeCues.Count == 0) return;
        for (int i = 0; i < _fixtureSeCues.Count; i++)
        {
            var se = _fixtureSeCues[i];
            if (!se.triggered && directorTime >= se.start - 0.02 && directorTime <= se.end + 0.05)
            {
                se.triggered = true;
                _fixtureSeCues[i] = se;
                if (_seAudioClips.TryGetValue(se.cueName, out var clip) && clip != null)
                    _seAudioSource.PlayOneShot(clip, 0.85f);
            }
            else if (se.triggered && !se.stopped && se.stopOnExit && directorTime > se.end + 0.02)
            {
                se.stopped = true;
                _fixtureSeCues[i] = se;
                _seAudioSource.Stop();
            }
        }
    }

    private void ResetFixtureSeTriggers()
    {
        if (_seAudioSource != null) _seAudioSource.Stop();
        for (int i = 0; i < _fixtureSeCues.Count; i++)
        {
            var se = _fixtureSeCues[i];
            se.triggered = false;
            se.stopped = false;
            _fixtureSeCues[i] = se;
        }
    }

    private void UpdateFixtureFacialCues(double directorTime)
    {
        _blinkSuppressed = IsTimeInWindows(directorTime, _fixtureBlinkWindows);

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
                _activeMouthAppliedIdx = -1;
            }
        }

        bool primaryLip = IsTimeInWindows(directorTime, _fixtureLipSyncWindows);
        int desiredPrimaryMouth = EvaluateLipSyncMouthIndex(_activeMouth, primaryLip, directorTime);
        if (desiredPrimaryMouth != _activeMouthAppliedIdx && (_fixtureMouthCues.Count > 0 || primaryLip))
        {
            _activeMouthAppliedIdx = desiredPrimaryMouth;
            ApplyMouthIndex(desiredPrimaryMouth);
        }

        UpdateActorEmoticons(directorTime, _fixtureEmoticonCues, _primaryHeadBone, _chibiRoot);

        // Fixture pet character eye/mouth tracks (e.g. Tamagotchi egg1..4)
        if (_fixtureCharEyeCues.Count > 0 && _fixtureCharEyeMats.Count > 0)
        {
            int idx = -1;
            for (int i = 0; i < _fixtureCharEyeCues.Count; i++)
            {
                if (_fixtureCharEyeCues[i].time <= directorTime + 0.005) idx = i;
                else break;
            }
            if (idx >= 0 && idx != _lastFixtureCharEyeIdx)
            {
                _lastFixtureCharEyeIdx = idx;
                ApplyEyeIndexToList(_fixtureCharEyeMats, _fixtureCharEyeCues[idx].texIndex);
            }
        }
        if (_fixtureCharMouthCues.Count > 0 && _fixtureCharMouthMats.Count > 0)
        {
            int idx = -1;
            for (int i = 0; i < _fixtureCharMouthCues.Count; i++)
            {
                if (_fixtureCharMouthCues[i].time <= directorTime + 0.005) idx = i;
                else break;
            }
            if (idx >= 0 && idx != _lastFixtureCharMouthIdx)
            {
                _lastFixtureCharMouthIdx = idx;
                ApplyMouthIndexToList(_fixtureCharMouthMats, _fixtureCharMouthCues[idx].texIndex);
            }
        }

        UpdateFixtureSeCues(directorTime);

        for (int c = 0; c < _companions.Count; c++)
        {
            var comp = _companions[c];
            if (comp == null) continue;
            comp.blinkSuppressed = IsTimeInWindows(directorTime, comp.blinkWindows);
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
                    comp.activeMouthAppliedIdx = -1;
                }
            }
            bool compLip = IsTimeInWindows(directorTime, comp.lipSyncWindows);
            int desiredCompMouth = EvaluateLipSyncMouthIndex(comp.activeMouth, compLip, directorTime);
            if (desiredCompMouth != comp.activeMouthAppliedIdx && (comp.mouthCues.Count > 0 || compLip))
            {
                comp.activeMouthAppliedIdx = desiredCompMouth;
                ApplyMouthIndexToList(comp.mouthMats, desiredCompMouth);
            }
            UpdateActorEmoticons(directorTime, comp.emoticonCues, comp.headBone, comp.root);
        }
    }
}
