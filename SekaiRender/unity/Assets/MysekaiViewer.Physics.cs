using System;
using System.Collections.Generic;
using UnityEngine;

public partial class MysekaiViewer
{
    // =========================================================================
    // Real-Time Chibi Skirt / Coat vs. Leg Capsule Solver (Ring-Smoothed)
    // =========================================================================
    // MySEKAI chibi prefabs author skirt/coat collision via MagicaBoneCloth +
    // MagicaCapsuleCollider on LeftUpLeg/RightUpLeg/LeftLeg/RightLeg/Hips.
    // Because MagicaCloth is a dummy stub in ReSekai, this LateUpdate solver
    // projects skirt bone chains cleanly outside thigh/shin/lap capsules with
    // per-segment angle limits and circular ring-neighbor smoothing so the
    // pleated hem curves smoothly without spikes or leg clipping.

    private struct SkirtSegment
    {
        public Transform bone;
        public Transform child;
        public Quaternion restLocalRot;
        public float length;
    }

    private sealed class SkirtChain
    {
        public bool isFrontOrSide;
        public float azimuthRad;
        public List<SkirtSegment> segments = new List<SkirtSegment>(4);
    }

    private struct LegCapsule
    {
        public Vector3 a;
        public Vector3 b;
        public float radiusA;
        public float radiusB;
        public bool isLegOrLap;
    }

    private readonly List<SkirtChain> _skirtChains = new List<SkirtChain>();
    private readonly List<LegCapsule> _activeCapsules = new List<LegCapsule>(8);

    private Transform _hipsBone;
    private Transform _leftUpLeg;
    private Transform _leftLeg;
    private Transform _leftFoot;
    private Transform _rightUpLeg;
    private Transform _rightLeg;
    private Transform _rightFoot;

    private static readonly string[] ClothBoneKeywords =
    {
        "skirt", "apron", "hakama", "onepiece", "dress", "coat"
    };

    private static bool IsClothBoneName(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        string lower = name.ToLowerInvariant();
        if (lower.Contains("mesh") || lower.Contains("shadow") || lower.Contains("collider"))
            return false;
        for (int i = 0; i < ClothBoneKeywords.Length; i++)
        {
            if (lower.Contains(ClothBoneKeywords[i]))
                return true;
        }
        return false;
    }

    private static Transform FindBoneRecursive(Transform root, string exactName)
    {
        if (root == null) return null;
        if (string.Equals(root.name, exactName, StringComparison.OrdinalIgnoreCase))
            return root;
        for (int i = 0; i < root.childCount; i++)
        {
            var found = FindBoneRecursive(root.GetChild(i), exactName);
            if (found != null) return found;
        }
        return null;
    }

    private void ClearSkirtSolver()
    {
        _skirtChains.Clear();
        _hipsBone = null;
        _leftUpLeg = _leftLeg = _leftFoot = null;
        _rightUpLeg = _rightLeg = _rightFoot = null;
    }

    private void BuildSkirtSolver(GameObject chibiRoot)
    {
        ClearSkirtSolver();
        if (chibiRoot == null) return;

        Transform rootT = chibiRoot.transform;
        if (_chibiAnimator != null && _chibiAnimator.isHuman)
        {
            _hipsBone = _chibiAnimator.GetBoneTransform(HumanBodyBones.Hips);
            _leftUpLeg = _chibiAnimator.GetBoneTransform(HumanBodyBones.LeftUpperLeg);
            _leftLeg = _chibiAnimator.GetBoneTransform(HumanBodyBones.LeftLowerLeg);
            _leftFoot = _chibiAnimator.GetBoneTransform(HumanBodyBones.LeftFoot);
            _rightUpLeg = _chibiAnimator.GetBoneTransform(HumanBodyBones.RightUpperLeg);
            _rightLeg = _chibiAnimator.GetBoneTransform(HumanBodyBones.RightLowerLeg);
            _rightFoot = _chibiAnimator.GetBoneTransform(HumanBodyBones.RightFoot);
        }

        _hipsBone = _hipsBone ?? FindBoneRecursive(rootT, "Hips");
        _leftUpLeg = _leftUpLeg ?? FindBoneRecursive(rootT, "LeftUpLeg");
        _leftLeg = _leftLeg ?? FindBoneRecursive(rootT, "LeftLeg");
        _leftFoot = _leftFoot ?? FindBoneRecursive(rootT, "LeftFoot");
        _rightUpLeg = _rightUpLeg ?? FindBoneRecursive(rootT, "RightUpLeg");
        _rightLeg = _rightLeg ?? FindBoneRecursive(rootT, "RightLeg");
        _rightFoot = _rightFoot ?? FindBoneRecursive(rootT, "RightFoot");

        if (_hipsBone == null || _leftUpLeg == null || _rightUpLeg == null)
            return;

        Vector3 restRight = _rightUpLeg.position - _leftUpLeg.position;
        restRight.y = 0f;
        restRight = restRight.sqrMagnitude > 1e-6f ? restRight.normalized : Vector3.right;
        Vector3 restFwd = Vector3.Cross(restRight, Vector3.up).normalized;

        var allTransforms = chibiRoot.GetComponentsInChildren<Transform>(true);
        for (int i = 0; i < allTransforms.Length; i++)
        {
            Transform t = allTransforms[i];
            if (t == null || t.childCount == 0) continue;
            if (!IsClothBoneName(t.name)) continue;
            if (t.parent != null && IsClothBoneName(t.parent.name)) continue;

            var chain = new SkirtChain();
            string upperName = t.name.ToUpperInvariant();
            bool explicitBack = upperName.StartsWith("B_") || upperName.StartsWith("BS_") ||
                                upperName.Contains("_B_") || upperName.Contains("_BS_");
            bool explicitFront = upperName.StartsWith("C_") || upperName.StartsWith("CS_") ||
                                 upperName.StartsWith("F_") || upperName.Contains("_C_") || upperName.Contains("_CS_");

            Vector3 rel = t.position - _hipsBone.position;
            float rx = Vector3.Dot(rel, restRight);
            float rz = Vector3.Dot(rel, restFwd);
            chain.azimuthRad = Mathf.Atan2(rx, rz);
            chain.isFrontOrSide = !explicitBack && (explicitFront || rz >= -0.025f);

            Transform cur = t;
            int guard = 0;
            while (cur != null && cur.childCount > 0 && guard++ < 8)
            {
                Transform next = null;
                for (int c = 0; c < cur.childCount; c++)
                {
                    Transform ch = cur.GetChild(c);
                    if (ch != null && IsClothBoneName(ch.name))
                    {
                        next = ch;
                        break;
                    }
                }
                if (next == null) next = cur.GetChild(0);
                if (next == null) break;

                float len = Vector3.Distance(cur.position, next.position);
                if (len > 0.002f)
                {
                    chain.segments.Add(new SkirtSegment
                    {
                        bone = cur,
                        child = next,
                        restLocalRot = cur.localRotation,
                        length = len,
                    });
                }
                cur = next;
            }

            if (chain.segments.Count > 0)
                _skirtChains.Add(chain);
        }

        // Order chains circularly around the waist so ring-neighbor smoothing keeps the pleated hem smooth
        _skirtChains.Sort((a, b) => a.azimuthRad.CompareTo(b.azimuthRad));

        if (_skirtChains.Count > 0)
            Debug.Log($"[MysekaiViewer] Built skirt physics solver with {_skirtChains.Count} cloth chain(s).");
    }

    private void UpdateSkirtPhysics()
    {
        if (_skirtChains.Count == 0 || _hipsBone == null || _leftUpLeg == null || _rightUpLeg == null)
            return;

        // 1. Reset every skirt bone to bind-pose local rotation
        for (int c = 0; c < _skirtChains.Count; c++)
        {
            var segs = _skirtChains[c].segments;
            for (int s = 0; s < segs.Count; s++)
            {
                if (segs[s].bone != null)
                    segs[s].bone.localRotation = segs[s].restLocalRot;
            }
        }

        // 2. Compute character horizontal forward vector from hip-to-hip line
        Vector3 hipsUp = Vector3.up;
        Vector3 rightVec = _rightUpLeg.position - _leftUpLeg.position;
        rightVec.y = 0f;
        Vector3 hipsFwd = rightVec.sqrMagnitude > 1e-6f
            ? Vector3.Cross(rightVec.normalized, hipsUp).normalized
            : (_chibiRoot != null ? _chibiRoot.transform.forward : Vector3.forward);

        bool leftRaised = false;
        bool rightRaised = false;

        _activeCapsules.Clear();

        if (_leftLeg != null)
        {
            Vector3 lDir = (_leftLeg.position - _leftUpLeg.position).normalized;
            leftRaised = Vector3.Dot(lDir, hipsFwd) > 0.14f;
            _activeCapsules.Add(new LegCapsule
            {
                a = _leftUpLeg.position,
                b = _leftLeg.position,
                radiusA = 0.052f,
                radiusB = 0.060f,
                isLegOrLap = true,
            });
            if (_leftFoot != null)
            {
                _activeCapsules.Add(new LegCapsule
                {
                    a = _leftLeg.position,
                    b = _leftFoot.position,
                    radiusA = 0.052f,
                    radiusB = 0.044f,
                    isLegOrLap = true,
                });
            }
        }

        if (_rightLeg != null)
        {
            Vector3 rDir = (_rightLeg.position - _rightUpLeg.position).normalized;
            rightRaised = Vector3.Dot(rDir, hipsFwd) > 0.14f;
            _activeCapsules.Add(new LegCapsule
            {
                a = _rightUpLeg.position,
                b = _rightLeg.position,
                radiusA = 0.052f,
                radiusB = 0.060f,
                isLegOrLap = true,
            });
            if (_rightFoot != null)
            {
                _activeCapsules.Add(new LegCapsule
                {
                    a = _rightLeg.position,
                    b = _rightFoot.position,
                    radiusA = 0.052f,
                    radiusB = 0.044f,
                    isLegOrLap = true,
                });
            }
        }

        bool isSitting = leftRaised && rightRaised;

        // Smooth lap bridge across both thighs & knees when sitting so center panels drape evenly
        if (isSitting && _leftLeg != null && _rightLeg != null)
        {
            _activeCapsules.Add(new LegCapsule
            {
                a = Vector3.Lerp(_leftUpLeg.position, _leftLeg.position, 0.50f),
                b = Vector3.Lerp(_rightUpLeg.position, _rightLeg.position, 0.50f),
                radiusA = 0.049f,
                radiusB = 0.049f,
                isLegOrLap = true,
            });
            _activeCapsules.Add(new LegCapsule
            {
                a = _leftLeg.position,
                b = _rightLeg.position,
                radiusA = 0.050f,
                radiusB = 0.050f,
                isLegOrLap = true,
            });
        }

        // Core hips sphere
        _activeCapsules.Add(new LegCapsule
        {
            a = _hipsBone.position,
            b = _hipsBone.position,
            radiusA = 0.060f,
            radiusB = 0.060f,
            isLegOrLap = false,
        });

        bool anyLegRaised = leftRaised || rightRaised;
        // 3. Solve collisions, smooth ring neighbors (only lifting under-deflected neighbors / evening out spikes),
        //    then ALWAYS finish with a final collision projection pass so a single lifted running knee never pokes through!
        SolveSkirtCollisionPass(anyLegRaised, hipsUp, hipsFwd, maxAngleScale: 1.0f);
        if (_skirtChains.Count >= 4)
        {
            SmoothSkirtRingNeighbors(blendWeight: 0.40f);
            SmoothSkirtRingNeighbors(blendWeight: 0.25f);
            SolveSkirtCollisionPass(anyLegRaised, hipsUp, hipsFwd, maxAngleScale: 1.0f);
        }
    }

    private void SolveSkirtCollisionPass(bool isSitting, Vector3 hipsUp, Vector3 hipsFwd, float maxAngleScale)
    {
        for (int c = 0; c < _skirtChains.Count; c++)
        {
            SkirtChain chain = _skirtChains[c];
            bool liftOverLap = isSitting && chain.isFrontOrSide;

            for (int s = 0; s < chain.segments.Count; s++)
            {
                SkirtSegment seg = chain.segments[s];
                if (seg.bone == null || seg.child == null) continue;

                Vector3 p = seg.bone.position;
                Vector3 childPos = seg.child.position;
                Vector3 curVec = childPos - p;
                float segLen = curVec.magnitude;
                if (segLen < 1e-4f) continue;

                Vector3 targetPos = childPos;
                bool pushed = false;

                for (int k = 0; k < _activeCapsules.Count; k++)
                {
                    LegCapsule cap = _activeCapsules[k];
                    for (int sample = 0; sample < 3; sample++)
                    {
                        float st = sample == 0 ? 1.0f : (sample == 1 ? 0.65f : 0.35f);
                        Vector3 pt = Vector3.Lerp(p, targetPos, st);
                        ClosestPointOnCapsule(pt, cap, out Vector3 closest, out float rad);

                        Vector3 diff = pt - closest;
                        float dist = diff.magnitude;
                        if (dist < rad)
                        {
                            Vector3 normal = dist > 1e-5f
                                ? diff / dist
                                : (liftOverLap ? (hipsUp * 0.55f + hipsFwd * 0.85f).normalized : hipsFwd);

                            // Keep front skirt panels draping OVER raised thighs rather than folding underneath
                            if (liftOverLap && cap.isLegOrLap && Vector3.Dot(normal, hipsUp) < 0.22f)
                            {
                                normal = (normal * 0.45f + hipsUp * 0.55f + hipsFwd * 0.70f).normalized;
                            }

                            float pen = rad - dist;
                            targetPos += normal * (pen / st);
                            pushed = true;
                        }
                    }
                }

                if (pushed)
                {
                    Vector3 curDir = curVec / segLen;
                    Vector3 newVec = targetPos - p;
                    if (newVec.sqrMagnitude > 1e-7f)
                    {
                        Vector3 newDir = newVec.normalized;
                        Quaternion delta = Quaternion.FromToRotation(curDir, newDir);
                        seg.bone.rotation = delta * seg.bone.rotation;

                        // Clamp angular deflection from bind-pose restLocalRot so a panel can never spike upward into the waist
                        float maxDeg = (s == 0 ? 60f : (s == 1 ? 38f : 26f)) * maxAngleScale;
                        float ang = Quaternion.Angle(seg.restLocalRot, seg.bone.localRotation);
                        if (ang > maxDeg && ang > 0.01f)
                        {
                            seg.bone.localRotation = Quaternion.Slerp(seg.restLocalRot, seg.bone.localRotation, maxDeg / ang);
                        }
                    }
                }
            }
        }
    }

    private void SmoothSkirtRingNeighbors(float blendWeight)
    {
        int n = _skirtChains.Count;
        if (n < 3) return;

        int maxSegs = 0;
        for (int c = 0; c < n; c++)
            if (_skirtChains[c].segments.Count > maxSegs)
                maxSegs = _skirtChains[c].segments.Count;

        // For each depth tier (s = 0, 1, 2...), compute each chain's outward deflection angle from rest,
        // smooth it slightly with its immediate ring neighbors, and gently pull under-lifted neighbors up
        // or over-spiked panels down so the pleated skirt hem forms a smooth continuous curve.
        float[] curAngles = new float[n];
        Quaternion[] targetLocalRots = new Quaternion[n];

        for (int s = 0; s < maxSegs; s++)
        {
            for (int c = 0; c < n; c++)
            {
                var chain = _skirtChains[c];
                if (s >= chain.segments.Count || chain.segments[s].bone == null)
                {
                    curAngles[c] = 0f;
                    continue;
                }
                curAngles[c] = Quaternion.Angle(chain.segments[s].restLocalRot, chain.segments[s].bone.localRotation);
            }

            for (int c = 0; c < n; c++)
            {
                var chain = _skirtChains[c];
                if (s >= chain.segments.Count || chain.segments[s].bone == null) continue;

                int prev = (c - 1 + n) % n;
                int next = (c + 1) % n;
                float neighborAvg = 0.5f * (curAngles[prev] + curAngles[next]);
                float selfAng = curAngles[c];
                if (selfAng < 0.5f && neighborAvg < 0.5f)
                {
                    targetLocalRots[c] = chain.segments[s].bone.localRotation;
                    continue;
                }

                float desiredAng = Mathf.Lerp(selfAng, neighborAvg, blendWeight);
                if (selfAng > 0.5f)
                {
                    float ratio = Mathf.Clamp(desiredAng / selfAng, 0.35f, 1.35f);
                    targetLocalRots[c] = Quaternion.SlerpUnclamped(
                        chain.segments[s].restLocalRot,
                        chain.segments[s].bone.localRotation,
                        ratio
                    );
                }
                else
                {
                    targetLocalRots[c] = chain.segments[s].bone.localRotation;
                }
            }

            for (int c = 0; c < n; c++)
            {
                var chain = _skirtChains[c];
                if (s >= chain.segments.Count || chain.segments[s].bone == null) continue;
                chain.segments[s].bone.localRotation = targetLocalRots[c];
            }
        }
    }

    private static void ClosestPointOnCapsule(Vector3 pt, LegCapsule cap, out Vector3 closest, out float radius)
    {
        Vector3 ab = cap.b - cap.a;
        float abSqr = ab.sqrMagnitude;
        if (abSqr < 1e-7f)
        {
            closest = cap.a;
            radius = cap.radiusA;
            return;
        }
        float t = Mathf.Clamp01(Vector3.Dot(pt - cap.a, ab) / abSqr);
        closest = cap.a + ab * t;
        radius = Mathf.Lerp(cap.radiusA, cap.radiusB, t);
    }
}
