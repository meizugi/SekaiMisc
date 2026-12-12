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
}
