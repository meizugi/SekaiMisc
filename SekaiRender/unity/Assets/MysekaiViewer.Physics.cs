using System;
using System.Collections.Generic;
using MagicaCloth;
using UnityEngine;

public partial class MysekaiViewer
{
    // =========================================================================
    // Real Magica Cloth v1.12.13 Runtime Lifecycle Manager (Burst Jobs)
    // =========================================================================
    // Drives Sega's authored MagicaBoneCloth, MagicaBoneSpring, and
    // MagicaCapsuleCollider / MagicaSphereCollider components directly via
    // MagicaPhysicsManager — zero custom geometric approximation.

    private static bool _magicaManagerConfigured;
    private readonly ChibiSkirtSolver _primarySkirtSolver = new ChibiSkirtSolver();

    private static void EnsureMagicaPhysicsManager()
    {
        if (_magicaManagerConfigured) return;
        try
        {
            var mgr = MagicaPhysicsManager.Instance;
            if (mgr != null)
            {
                mgr.UpdateMode = UpdateTimeManager.UpdateMode.UnscaledTime;
                mgr.UpdatePerSeccond = UpdateTimeManager.UpdateCount._90_Default;
                _magicaManagerConfigured = true;
                Debug.Log("[MysekaiViewer] MagicaPhysicsManager v1.12.13 active (UpdateMode=UnscaledTime, 90Hz).");
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[MysekaiViewer] MagicaPhysicsManager init warning: {ex.Message}");
        }
    }

    private void ClearSkirtSolver()
    {
        _primarySkirtSolver.Clear();
    }

    private void BuildSkirtSolver(GameObject chibiRoot)
    {
        EnsureMagicaPhysicsManager();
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

    private void ResetAllChibiCloth()
    {
        _primarySkirtSolver.Reset();
        for (int i = 0; i < _companions.Count; i++)
        {
            _companions[i]?.skirtSolver?.Reset();
        }
    }

    private sealed class ChibiSkirtSolver
    {
        private readonly List<BaseCloth> _cloths = new List<BaseCloth>(8);
        private readonly List<bool> _configured = new List<bool>(8);
        private bool _pendingReset;

        public void Clear()
        {
            _cloths.Clear();
            _configured.Clear();
            _pendingReset = false;
        }

        public void Build(GameObject chibiRoot, Animator animator)
        {
            Clear();
            if (chibiRoot == null) return;
            EnsureMagicaPhysicsManager();

            int colliderCount = 0;
            foreach (var col in chibiRoot.GetComponentsInChildren<ColliderComponent>(true))
            {
                if (col == null) continue;
                col.enabled = true;
                colliderCount++;
            }

            int verifyOk = 0;
            foreach (var cloth in chibiRoot.GetComponentsInChildren<BaseCloth>(true))
            {
                if (cloth == null) continue;
                cloth.enabled = true;
                try
                {
                    if (cloth.VerifyData() == Define.Error.None)
                        verifyOk++;
                }
                catch { }
                _cloths.Add(cloth);
                _configured.Add(false);
            }

            _pendingReset = _cloths.Count > 0;
            ApplySettingsIfReady();

            Debug.Log($"[MysekaiViewer] MagicaCloth v1.12.13 bound on '{chibiRoot.name}': cloths={_cloths.Count} (verifyOk={verifyOk}), colliders={colliderCount}");
        }

        public void Reset()
        {
            if (_cloths.Count == 0) return;
            _pendingReset = true;
            ApplySettingsIfReady();
        }

        public void Update()
        {
            if (_cloths.Count == 0) return;
            ApplySettingsIfReady();
        }

        private void ApplySettingsIfReady()
        {
            bool allReady = true;
            for (int i = 0; i < _cloths.Count; i++)
            {
                var cloth = _cloths[i];
                if (cloth == null) continue;
                if (!cloth.Status.IsInitSuccess)
                {
                    allReady = false;
                    continue;
                }
                if (!_configured[i])
                {
                    try
                    {
                        cloth.SetCullingMode(PhysicsTeam.TeamCullingMode.Off);
                        cloth.DistanceDisable_Active = false;
                        _configured[i] = true;
                    }
                    catch { }
                }
                if (_pendingReset)
                {
                    try
                    {
                        cloth.ResetCloth(ClothParams.TeleportMode.Reset, 0.08f);
                    }
                    catch { }
                }
            }
            if (allReady && _pendingReset)
                _pendingReset = false;
        }
    }
}
