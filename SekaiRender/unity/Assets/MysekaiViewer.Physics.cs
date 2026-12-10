using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

public partial class MysekaiViewer
{
    // =========================================================================
    // Real-Time Chibi Skirt / Coat Solver Driven by Authored Magica Colliders
    // =========================================================================
    // Encapsulated in ChibiSkirtSolver so primary AND multi-character companion
    // chibis each simulate their own Sega-authored MagicaBoneCloth roots,
    // MagicaCapsuleCollider / MagicaSphereCollider shapes, and clothParams.radius
    // simultaneously with zero shared mutable state.

    private readonly ChibiSkirtSolver _primarySkirtSolver = new ChibiSkirtSolver();

    private void ClearSkirtSolver()
    {
        _primarySkirtSolver.Clear();
    }

    private void BuildSkirtSolver(GameObject chibiRoot)
    {
        _primarySkirtSolver.Build(chibiRoot, _chibiAnimator);
    }

    private void UpdateSkirtPhysics()
    {
        _primarySkirtSolver.Update();
        for (int i = 0; i < _companions.Count; i++)
        {
            _companions[i]?.skirtSolver?.Update();
        }
    }

    private sealed class ChibiSkirtSolver
    {
        private struct SkirtSegment
        {
            public Transform bone;
            public Transform child;
            public Quaternion restLocalRot;
            public float length;
            public float particleRadius;
        }

        private sealed class SkirtChain
        {
            public bool isFrontOrSide;
            public float azimuthRad;
            public Vector3 restRootLocalPos;
            public List<SkirtSegment> segments = new List<SkirtSegment>(4);
        }

        private enum ColliderLiftSource
        {
            None,
            LeftThigh,
            RightThigh,
        }

        private struct AuthoredColliderDef
        {
            public Transform transform;
            public bool isSphere;
            public Vector3 center;
            public int axis; // 0=X, 1=Y, 2=Z (MagicaCapsuleCollider.Axis)
            public float length;
            public float startRadius;
            public float endRadius;
            public ColliderLiftSource liftSource;
        }

        private struct LegCapsule
        {
            public Vector3 a;
            public Vector3 b;
            public float radiusA;
            public float radiusB;
            public float liftWeight;
        }

        private GameObject _chibiRoot;
        private readonly List<SkirtChain> _skirtChains = new List<SkirtChain>();
        private readonly List<AuthoredColliderDef> _authoredColliders = new List<AuthoredColliderDef>(12);
        private readonly List<LegCapsule> _activeCapsules = new List<LegCapsule>(12);

        private float _thighRadiusA = 0.046f;
        private float _thighRadiusB = 0.048f;
        private float _shinRadiusA = 0.044f;
        private float _shinRadiusB = 0.036f;
        private float _hipsRadius = 0.052f;
        private float _clothParticleRadiusStart = 0.018f;
        private float _clothParticleRadiusEnd = 0.032f;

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

        private const BindingFlags ReflectFlags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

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

        private static bool IsClothObjectName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string lower = name.ToLowerInvariant();
            for (int i = 0; i < ClothBoneKeywords.Length; i++)
            {
                if (lower.Contains(ClothBoneKeywords[i]))
                    return true;
            }
            return false;
        }

        private static FieldInfo FindFieldRecursive(Type type, string fieldName)
        {
            while (type != null)
            {
                var fi = type.GetField(fieldName, ReflectFlags);
                if (fi != null) return fi;
                type = type.BaseType;
            }
            return null;
        }

        private static object ReadField(object obj, string fieldName)
        {
            if (obj == null) return null;
            var fi = FindFieldRecursive(obj.GetType(), fieldName);
            return fi != null ? fi.GetValue(obj) : null;
        }

        private static float ReadFloat(object obj, string fieldName, float fallback = 0f)
        {
            object v = ReadField(obj, fieldName);
            if (v is float f) return f;
            if (v is double d) return (float)d;
            return fallback;
        }

        private static Vector3 ReadVector3(object obj, string fieldName)
        {
            object v = ReadField(obj, fieldName);
            return v is Vector3 vec ? vec : Vector3.zero;
        }

        private static int ReadEnumInt(object obj, string fieldName)
        {
            object v = ReadField(obj, fieldName);
            if (v == null) return 0;
            try { return Convert.ToInt32(v); } catch { return 0; }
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

        public void Clear()
        {
            _chibiRoot = null;
            _skirtChains.Clear();
            _authoredColliders.Clear();
            _activeCapsules.Clear();
            _hipsBone = null;
            _leftUpLeg = _leftLeg = _leftFoot = null;
            _rightUpLeg = _rightLeg = _rightFoot = null;
        }

        private ColliderLiftSource ClassifyColliderLiftSource(Transform colT)
        {
            if (colT == null) return ColliderLiftSource.None;
            if (colT == _leftUpLeg) return ColliderLiftSource.LeftThigh;
            if (colT == _rightUpLeg) return ColliderLiftSource.RightThigh;
            if (colT == _leftLeg || colT == _rightLeg || colT == _hipsBone) return ColliderLiftSource.None;
            if (colT.parent == _leftUpLeg) return ColliderLiftSource.LeftThigh;
            if (colT.parent == _rightUpLeg) return ColliderLiftSource.RightThigh;
            return ColliderLiftSource.None;
        }

        private bool TryExtractMagicaCollider(Component comp, HashSet<Component> seen)
        {
            if (comp == null || !seen.Add(comp)) return false;
            string typeName = comp.GetType().Name;
            Transform t = comp.transform;
            if (t == null) return false;

            if (typeName == "MagicaCapsuleCollider")
            {
                float r0 = ReadFloat(comp, "startRadius", 0f);
                float r1 = ReadFloat(comp, "endRadius", 0f);
                float len = ReadFloat(comp, "length", 0f);
                if (r0 <= 0.001f && r1 <= 0.001f) return false;
                _authoredColliders.Add(new AuthoredColliderDef
                {
                    transform = t,
                    isSphere = false,
                    center = ReadVector3(comp, "center"),
                    axis = ReadEnumInt(comp, "axis"),
                    length = len,
                    startRadius = r0,
                    endRadius = r1,
                    liftSource = ClassifyColliderLiftSource(t),
                });
                return true;
            }

            if (typeName == "MagicaSphereCollider")
            {
                float r = ReadFloat(comp, "radius", 0f);
                if (r <= 0.001f) return false;
                _authoredColliders.Add(new AuthoredColliderDef
                {
                    transform = t,
                    isSphere = true,
                    center = ReadVector3(comp, "center"),
                    axis = 0,
                    length = 0f,
                    startRadius = r,
                    endRadius = r,
                    liftSource = ClassifyColliderLiftSource(t),
                });
                return true;
            }

            return false;
        }

        private void AddChainFromRoot(Transform t, Vector3 restRight, Vector3 restFwd, HashSet<Transform> seenRoots)
        {
            if (t == null || t.childCount == 0 || !seenRoots.Add(t)) return;

            var chain = new SkirtChain();
            chain.restRootLocalPos = t.localPosition;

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

        public void Build(GameObject chibiRoot, Animator chibiAnimator)
        {
            Clear();
            if (chibiRoot == null) return;
            _chibiRoot = chibiRoot;

            Transform rootT = chibiRoot.transform;
            if (chibiAnimator != null && chibiAnimator.isHuman)
            {
                _hipsBone = chibiAnimator.GetBoneTransform(HumanBodyBones.Hips);
                _leftUpLeg = chibiAnimator.GetBoneTransform(HumanBodyBones.LeftUpperLeg);
                _leftLeg = chibiAnimator.GetBoneTransform(HumanBodyBones.LeftLowerLeg);
                _leftFoot = chibiAnimator.GetBoneTransform(HumanBodyBones.LeftFoot);
                _rightUpLeg = chibiAnimator.GetBoneTransform(HumanBodyBones.RightUpperLeg);
                _rightLeg = chibiAnimator.GetBoneTransform(HumanBodyBones.RightLowerLeg);
                _rightFoot = chibiAnimator.GetBoneTransform(HumanBodyBones.RightFoot);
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

            var seenRoots = new HashSet<Transform>();
            var seenColliders = new HashSet<Component>();

            var allComps = chibiRoot.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < allComps.Length; i++)
            {
                Component comp = allComps[i];
                if (comp == null || comp.GetType().Name != "MagicaBoneCloth") continue;

                object clothTarget = ReadField(comp, "clothTarget");
                IList rootList = ReadField(clothTarget, "rootList") as IList;

                bool isSkirtCloth = IsClothObjectName(comp.gameObject.name);
                if (!isSkirtCloth && rootList != null)
                {
                    for (int r = 0; r < rootList.Count; r++)
                    {
                        if (rootList[r] is Transform rt && IsClothBoneName(rt.name))
                        {
                            isSkirtCloth = true;
                            break;
                        }
                    }
                }
                if (!isSkirtCloth) continue;

                if (rootList != null)
                {
                    for (int r = 0; r < rootList.Count; r++)
                    {
                        if (rootList[r] is Transform rt)
                        {
                            Transform chainRoot = (rt.parent != null && IsClothBoneName(rt.parent.name)) ? rt.parent : rt;
                            AddChainFromRoot(chainRoot, restRight, restFwd, seenRoots);
                        }
                    }
                }

                object teamData = ReadField(comp, "teamData");
                IList colList = ReadField(teamData, "colliderList") as IList;
                if (colList != null)
                {
                    for (int c = 0; c < colList.Count; c++)
                    {
                        if (colList[c] is Component colComp)
                            TryExtractMagicaCollider(colComp, seenColliders);
                    }
                }

                object clothParams = ReadField(comp, "clothParams");
                object radiusCurve = ReadField(clothParams, "radius");
                if (radiusCurve != null)
                {
                    float rs = ReadFloat(radiusCurve, "startValue", 0f);
                    float re = ReadFloat(radiusCurve, "endValue", rs);
                    if (rs > 0.001f || re > 0.001f)
                    {
                        _clothParticleRadiusStart = Mathf.Clamp(rs, 0.004f, 0.045f);
                        _clothParticleRadiusEnd = Mathf.Clamp(re > 0.001f ? re : rs, 0.004f, 0.050f);
                    }
                }
            }

            var allTransforms = chibiRoot.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < allTransforms.Length; i++)
            {
                Transform t = allTransforms[i];
                if (t == null || t.childCount == 0) continue;
                if (!IsClothBoneName(t.name)) continue;
                if (t.parent != null && IsClothBoneName(t.parent.name)) continue;
                AddChainFromRoot(t, restRight, restFwd, seenRoots);
            }

            if (_authoredColliders.Count == 0)
            {
                for (int i = 0; i < allComps.Length; i++)
                {
                    Component comp = allComps[i];
                    if (comp == null) continue;
                    string tn = comp.GetType().Name;
                    if (tn != "MagicaCapsuleCollider" && tn != "MagicaSphereCollider") continue;
                    Transform ct = comp.transform;
                    if (ct == _leftUpLeg || ct == _rightUpLeg || ct == _leftLeg || ct == _rightLeg ||
                        ct == _hipsBone || ct.name.IndexOf("loc_collider", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        TryExtractMagicaCollider(comp, seenColliders);
                    }
                }
            }

            _skirtChains.Sort((a, b) => a.azimuthRad.CompareTo(b.azimuthRad));
            CalibrateRestCapsuleRadii();
            CalibrateSegmentParticleRadii();

            if (_skirtChains.Count > 0)
            {
                Debug.Log(
                    $"[MysekaiViewer] Built skirt physics solver ({chibiRoot.name}) with {_skirtChains.Count} cloth chain(s), " +
                    $"authoredMagicaColliders={_authoredColliders.Count}, " +
                    $"clothRadius={_clothParticleRadiusStart:F3}->{_clothParticleRadiusEnd:F3}."
                );
            }
        }

        private void CalibrateRestCapsuleRadii()
        {
            _thighRadiusA = 0.046f;
            _thighRadiusB = 0.048f;
            _shinRadiusA = 0.044f;
            _shinRadiusB = 0.036f;
            _hipsRadius = 0.052f;

            if (_skirtChains.Count == 0 || _hipsBone == null || _leftUpLeg == null || _rightUpLeg == null)
                return;

            float minThighDist = float.MaxValue;
            float minShinDist = float.MaxValue;
            float minHipsDist = float.MaxValue;

            for (int c = 0; c < _skirtChains.Count; c++)
            {
                var chain = _skirtChains[c];
                for (int s = 0; s < chain.segments.Count; s++)
                {
                    var seg = chain.segments[s];
                    if (seg.bone == null || seg.child == null) continue;
                    for (int sample = 0; sample < 3; sample++)
                    {
                        float st = sample == 0 ? 1.0f : (sample == 1 ? 0.65f : 0.35f);
                        Vector3 pt = Vector3.Lerp(seg.bone.position, seg.child.position, st);

                        float dHips = Vector3.Distance(pt, _hipsBone.position);
                        if (dHips < minHipsDist) minHipsDist = dHips;

                        if (_leftLeg != null)
                        {
                            float dL = DistanceToSegment(pt, _leftUpLeg.position, _leftLeg.position);
                            if (dL < minThighDist) minThighDist = dL;
                            if (_leftFoot != null)
                            {
                                float dLs = DistanceToSegment(pt, _leftLeg.position, _leftFoot.position);
                                if (dLs < minShinDist) minShinDist = dLs;
                            }
                        }
                        if (_rightLeg != null)
                        {
                            float dR = DistanceToSegment(pt, _rightUpLeg.position, _rightLeg.position);
                            if (dR < minThighDist) minThighDist = dR;
                            if (_rightFoot != null)
                            {
                                float dRs = DistanceToSegment(pt, _rightLeg.position, _rightFoot.position);
                                if (dRs < minShinDist) minShinDist = dRs;
                            }
                        }
                    }
                }
            }

            if (minThighDist < float.MaxValue)
            {
                float cap = Mathf.Clamp(minThighDist * 0.96f, 0.036f, 0.048f);
                _thighRadiusA = Mathf.Min(_thighRadiusA, cap);
                _thighRadiusB = Mathf.Min(_thighRadiusB, cap);
            }
            if (minShinDist < float.MaxValue)
            {
                float cap = Mathf.Clamp(minShinDist * 0.96f, 0.032f, 0.044f);
                _shinRadiusA = Mathf.Min(_shinRadiusA, cap);
                _shinRadiusB = Mathf.Min(_shinRadiusB, cap);
            }
            if (minHipsDist < float.MaxValue)
            {
                _hipsRadius = Mathf.Min(_hipsRadius, Mathf.Clamp(minHipsDist * 0.96f, 0.042f, 0.052f));
            }
        }

        private void CalibrateSegmentParticleRadii()
        {
            if (_skirtChains.Count == 0) return;

            var restCaps = new List<LegCapsule>(_authoredColliders.Count);
            for (int i = 0; i < _authoredColliders.Count; i++)
            {
                AuthoredColliderDef def = _authoredColliders[i];
                if (def.transform == null) continue;
                float scale = Mathf.Abs(def.transform.lossyScale.x);
                if (scale < 1e-4f) scale = 1f;
                if (def.isSphere)
                {
                    Vector3 wp = def.transform.TransformPoint(def.center);
                    restCaps.Add(new LegCapsule { a = wp, b = wp, radiusA = def.startRadius * scale, radiusB = def.startRadius * scale });
                }
                else
                {
                    Vector3 localAxis = def.axis == 0 ? Vector3.right : (def.axis == 1 ? Vector3.up : Vector3.forward);
                    restCaps.Add(new LegCapsule
                    {
                        a = def.transform.TransformPoint(def.center - localAxis * def.length),
                        b = def.transform.TransformPoint(def.center + localAxis * def.length),
                        radiusA = def.startRadius * scale,
                        radiusB = def.endRadius * scale,
                    });
                }
            }

            for (int c = 0; c < _skirtChains.Count; c++)
            {
                var segs = _skirtChains[c].segments;
                int count = segs.Count;
                for (int s = 0; s < count; s++)
                {
                    var seg = segs[s];
                    float depthT = count > 1 ? (float)s / (count - 1) : 1f;
                    float authoredPR = Mathf.Lerp(_clothParticleRadiusStart, _clothParticleRadiusEnd, depthT);

                    if (restCaps.Count == 0 || seg.bone == null || seg.child == null)
                    {
                        seg.particleRadius = 0f;
                        segs[s] = seg;
                        continue;
                    }

                    float minGap = float.MaxValue;
                    for (int k = 0; k < restCaps.Count; k++)
                    {
                        for (int sample = 0; sample < 3; sample++)
                        {
                            float st = sample == 0 ? 1.0f : (sample == 1 ? 0.65f : 0.35f);
                            Vector3 pt = Vector3.Lerp(seg.bone.position, seg.child.position, st);
                            ClosestPointOnCapsule(pt, restCaps[k], out Vector3 closest, out float colR);
                            float gap = Vector3.Distance(pt, closest) - colR;
                            if (gap < minGap) minGap = gap;
                        }
                    }

                    float safePR = minGap < float.MaxValue
                        ? Mathf.Min(authoredPR, Mathf.Max(0.004f, minGap * 0.92f))
                        : authoredPR;
                    seg.particleRadius = Mathf.Clamp(safePR, 0.004f, 0.045f);
                    segs[s] = seg;
                }
            }
        }

        private static float DistanceToSegment(Vector3 pt, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float abSqr = ab.sqrMagnitude;
            if (abSqr < 1e-7f) return Vector3.Distance(pt, a);
            float t = Mathf.Clamp01(Vector3.Dot(pt - a, ab) / abSqr);
            return Vector3.Distance(pt, a + ab * t);
        }

        public void Update()
        {
            if (_skirtChains.Count == 0 || _hipsBone == null || _leftUpLeg == null || _rightUpLeg == null)
                return;

            for (int c = 0; c < _skirtChains.Count; c++)
            {
                var chain = _skirtChains[c];
                var segs = chain.segments;
                if (segs.Count > 0 && segs[0].bone != null)
                    segs[0].bone.localPosition = chain.restRootLocalPos;
                for (int s = 0; s < segs.Count; s++)
                {
                    if (segs[s].bone != null)
                        segs[s].bone.localRotation = segs[s].restLocalRot;
                }
            }

            Vector3 hipsUp = Vector3.up;
            Vector3 rightVec = _rightUpLeg.position - _leftUpLeg.position;
            rightVec.y = 0f;
            Vector3 hipsFwd = rightVec.sqrMagnitude > 1e-6f
                ? Vector3.Cross(rightVec.normalized, hipsUp).normalized
                : (_chibiRoot != null ? _chibiRoot.transform.forward : Vector3.forward);

            float lDot = _leftLeg != null ? Vector3.Dot((_leftLeg.position - _leftUpLeg.position).normalized, hipsFwd) : 0f;
            float rDot = _rightLeg != null ? Vector3.Dot((_rightLeg.position - _rightUpLeg.position).normalized, hipsFwd) : 0f;
            float lLift = Mathf.InverseLerp(0.32f, 0.72f, lDot);
            float rLift = Mathf.InverseLerp(0.32f, 0.72f, rDot);

            _activeCapsules.Clear();

            if (_authoredColliders.Count > 0)
            {
                for (int i = 0; i < _authoredColliders.Count; i++)
                {
                    AuthoredColliderDef def = _authoredColliders[i];
                    if (def.transform == null) continue;
                    float scale = Mathf.Abs(def.transform.lossyScale.x);
                    if (scale < 1e-4f) scale = 1f;

                    float lw = def.liftSource == ColliderLiftSource.LeftThigh
                        ? lLift
                        : (def.liftSource == ColliderLiftSource.RightThigh ? rLift : 0f);

                    if (def.isSphere)
                    {
                        Vector3 wp = def.transform.TransformPoint(def.center);
                        _activeCapsules.Add(new LegCapsule
                        {
                            a = wp,
                            b = wp,
                            radiusA = def.startRadius * scale,
                            radiusB = def.startRadius * scale,
                            liftWeight = lw,
                        });
                    }
                    else
                    {
                        Vector3 localAxis = def.axis == 0 ? Vector3.right : (def.axis == 1 ? Vector3.up : Vector3.forward);
                        Vector3 a = def.transform.TransformPoint(def.center - localAxis * def.length);
                        Vector3 b = def.transform.TransformPoint(def.center + localAxis * def.length);
                        _activeCapsules.Add(new LegCapsule
                        {
                            a = a,
                            b = b,
                            radiusA = def.startRadius * scale,
                            radiusB = def.endRadius * scale,
                            liftWeight = lw,
                        });
                    }
                }
            }
            else
            {
                if (_leftLeg != null)
                {
                    float thighBoostL = Mathf.Lerp(0f, 0.012f, lLift);
                    _activeCapsules.Add(new LegCapsule
                    {
                        a = _leftUpLeg.position,
                        b = _leftLeg.position,
                        radiusA = _thighRadiusA + thighBoostL * 0.75f,
                        radiusB = _thighRadiusB + thighBoostL,
                        liftWeight = lLift,
                    });
                    if (_leftFoot != null)
                    {
                        _activeCapsules.Add(new LegCapsule
                        {
                            a = _leftLeg.position,
                            b = _leftFoot.position,
                            radiusA = _shinRadiusA,
                            radiusB = _shinRadiusB,
                            liftWeight = 0f,
                        });
                    }
                }
                if (_rightLeg != null)
                {
                    float thighBoostR = Mathf.Lerp(0f, 0.012f, rLift);
                    _activeCapsules.Add(new LegCapsule
                    {
                        a = _rightUpLeg.position,
                        b = _rightLeg.position,
                        radiusA = _thighRadiusA + thighBoostR * 0.75f,
                        radiusB = _thighRadiusB + thighBoostR,
                        liftWeight = rLift,
                    });
                    if (_rightFoot != null)
                    {
                        _activeCapsules.Add(new LegCapsule
                        {
                            a = _rightLeg.position,
                            b = _rightFoot.position,
                            radiusA = _shinRadiusA,
                            radiusB = _shinRadiusB,
                            liftWeight = 0f,
                        });
                    }
                }
                _activeCapsules.Add(new LegCapsule
                {
                    a = _hipsBone.position,
                    b = _hipsBone.position,
                    radiusA = _hipsRadius,
                    radiusB = _hipsRadius,
                    liftWeight = 0f,
                });
            }

            bool isSitting = lDot > 0.42f && rDot > 0.42f;
            if (isSitting && _leftLeg != null && _rightLeg != null)
            {
                float sitLift = Mathf.Min(lLift, rLift);
                _activeCapsules.Add(new LegCapsule
                {
                    a = Vector3.Lerp(_leftUpLeg.position, _leftLeg.position, 0.50f),
                    b = Vector3.Lerp(_rightUpLeg.position, _rightLeg.position, 0.50f),
                    radiusA = 0.047f,
                    radiusB = 0.047f,
                    liftWeight = sitLift,
                });
                _activeCapsules.Add(new LegCapsule
                {
                    a = _leftLeg.position,
                    b = _rightLeg.position,
                    radiusA = 0.048f,
                    radiusB = 0.048f,
                    liftWeight = sitLift,
                });
            }

            ResolveRootPivotPenetration(hipsUp, hipsFwd);

            SolveSkirtCollisionPass(hipsUp, hipsFwd, maxAngleScale: 1.0f, applyGravityDrape: true);
            if (_skirtChains.Count >= 4)
            {
                SmoothSkirtRingNeighbors(blendWeight: 0.40f);
                SmoothSkirtRingNeighbors(blendWeight: 0.25f);
                SolveSkirtCollisionPass(hipsUp, hipsFwd, maxAngleScale: 1.0f, applyGravityDrape: false);
            }
        }

        private void ResolveRootPivotPenetration(Vector3 hipsUp, Vector3 hipsFwd)
        {
            for (int c = 0; c < _skirtChains.Count; c++)
            {
                SkirtChain chain = _skirtChains[c];
                if (chain.segments.Count == 0 || chain.segments[0].bone == null) continue;
                Transform rootBone = chain.segments[0].bone;
                Vector3 origPos = rootBone.position;
                Vector3 p = origPos;
                bool moved = false;

                for (int k = 0; k < _activeCapsules.Count; k++)
                {
                    LegCapsule cap = _activeCapsules[k];
                    if (cap.liftWeight <= 0.05f) continue;
                    ClosestPointOnCapsule(p, cap, out Vector3 closest, out float rad);
                    Vector3 diff = p - closest;
                    float dist = diff.magnitude;
                    if (dist < rad)
                    {
                        Vector3 normal = dist > 1e-5f ? diff / dist : hipsFwd;
                        if (chain.isFrontOrSide && Vector3.Dot(normal, hipsUp) < 0.20f)
                        {
                            Vector3 lifted = (normal * 0.55f + hipsUp * 0.35f + hipsFwd * 0.75f).normalized;
                            normal = Vector3.Slerp(normal, lifted, cap.liftWeight).normalized;
                        }
                        p += normal * (rad - dist);
                        moved = true;
                    }
                }

                if (moved)
                {
                    Vector3 delta = Vector3.ClampMagnitude(p - origPos, 0.022f);
                    rootBone.position = origPos + delta;
                }
            }
        }

        private void SolveSkirtCollisionPass(Vector3 hipsUp, Vector3 hipsFwd, float maxAngleScale, bool applyGravityDrape)
        {
            for (int c = 0; c < _skirtChains.Count; c++)
            {
                SkirtChain chain = _skirtChains[c];
                float cumLen = 0f;

                for (int s = 0; s < chain.segments.Count; s++)
                {
                    SkirtSegment seg = chain.segments[s];
                    if (seg.bone == null || seg.child == null)
                    {
                        cumLen += seg.length;
                        continue;
                    }

                    float maxDeg = (cumLen < 0.035f ? 62f : (cumLen < 0.095f ? 46f : 34f)) * maxAngleScale;

                    if (applyGravityDrape && s >= 1 && cumLen >= 0.045f)
                    {
                        Vector3 preVec = seg.child.position - seg.bone.position;
                        float preLen = preVec.magnitude;
                        if (preLen > 1e-4f)
                        {
                            Vector3 preDir = preVec / preLen;
                            if (preDir.y > -0.88f)
                            {
                                float drapeT = cumLen >= 0.10f ? 0.52f : 0.36f;
                                Vector3 drapedDir = Vector3.Slerp(preDir, Vector3.down, drapeT).normalized;
                                Quaternion drapeDelta = Quaternion.FromToRotation(preDir, drapedDir);
                                seg.bone.rotation = drapeDelta * seg.bone.rotation;

                                float drapeAng = Quaternion.Angle(seg.restLocalRot, seg.bone.localRotation);
                                if (drapeAng > maxDeg && drapeAng > 0.01f)
                                {
                                    seg.bone.localRotation = Quaternion.Slerp(seg.restLocalRot, seg.bone.localRotation, maxDeg / drapeAng);
                                }
                            }
                        }
                    }

                    Vector3 p = seg.bone.position;
                    bool useShortRootLever = (s == 0 && seg.length < 0.035f && chain.segments.Count >= 2 && chain.segments[1].child != null);
                    Vector3 childPos = useShortRootLever ? chain.segments[1].child.position : seg.child.position;
                    Vector3 curVec = childPos - p;
                    float segLen = curVec.magnitude;
                    if (segLen < 1e-4f)
                    {
                        cumLen += seg.length;
                        continue;
                    }

                    Vector3 targetPos = childPos;
                    bool pushed = false;

                    for (int k = 0; k < _activeCapsules.Count; k++)
                    {
                        LegCapsule cap = _activeCapsules[k];
                        float capLift = chain.isFrontOrSide ? cap.liftWeight : 0f;
                        int sampleCount = useShortRootLever ? 4 : 3;
                        for (int sample = 0; sample < sampleCount; sample++)
                        {
                            float st = useShortRootLever
                                ? (sample == 0 ? 1.0f : (sample == 1 ? 0.75f : (sample == 2 ? 0.50f : 0.25f)))
                                : (sample == 0 ? 1.0f : (sample == 1 ? 0.65f : 0.35f));
                            Vector3 pt = Vector3.Lerp(p, targetPos, st);
                            ClosestPointOnCapsule(pt, cap, out Vector3 closest, out float rad);
                            rad += seg.particleRadius;

                            Vector3 diff = pt - closest;
                            float dist = diff.magnitude;
                            if (dist < rad)
                            {
                                Vector3 normal = dist > 1e-5f
                                    ? diff / dist
                                    : (capLift > 0.01f ? (hipsUp * 0.55f + hipsFwd * 0.85f).normalized : hipsFwd);

                                if (capLift > 0.01f && Vector3.Dot(normal, hipsUp) < 0.25f)
                                {
                                    Vector3 lifted = (normal * 0.40f + hipsUp * 0.55f + hipsFwd * 0.70f).normalized;
                                    normal = Vector3.Slerp(normal, lifted, capLift).normalized;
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
                            if (useShortRootLever)
                                delta = Quaternion.Slerp(Quaternion.identity, delta, 0.75f);
                            seg.bone.rotation = delta * seg.bone.rotation;

                            float ang = Quaternion.Angle(seg.restLocalRot, seg.bone.localRotation);
                            if (ang > maxDeg && ang > 0.01f)
                            {
                                seg.bone.localRotation = Quaternion.Slerp(seg.restLocalRot, seg.bone.localRotation, maxDeg / ang);
                            }
                        }
                    }

                    cumLen += seg.length;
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
}
