using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

public static class BuildGachaStandalonePlayer
{
    private const string ScenePath = "Assets/GachaStandalone.unity";
    private const string ShaderRegistryPath = "Assets/Resources/SekaiShaderRegistry.asset";

    [MenuItem("Sekai Gacha/Build Shader Registry")]
    public static void BuildShaderRegistry()
    {
        var byName = new Dictionary<string, Shader>(StringComparer.Ordinal);
        foreach (string dir in new[] { "Assets/Resources", "Assets/Objects" })
        {
            if (!AssetDatabase.IsValidFolder(dir)) continue;
            foreach (string g in AssetDatabase.FindAssets("t:Shader", new[] { dir }))
            {
                var sh = AssetDatabase.LoadAssetAtPath<Shader>(AssetDatabase.GUIDToAssetPath(g));
                if (sh == null || string.IsNullOrEmpty(sh.name) || sh.name == "Hidden/InternalErrorShader") continue;
                if (!byName.ContainsKey(sh.name) || (!byName[sh.name].isSupported && sh.isSupported))
                    byName[sh.name] = sh;
            }
        }
        var list = new List<Shader>(byName.Values);
        list.Sort((a, b) => string.CompareOrdinal(a.name, b.name));
        Directory.CreateDirectory(Path.GetDirectoryName(ShaderRegistryPath)!);
        var existing = AssetDatabase.LoadAssetAtPath<SekaiShaderRegistry>(ShaderRegistryPath);
        if (existing != null) { existing.shaders = list.ToArray(); EditorUtility.SetDirty(existing); }
        else
        {
            var reg = ScriptableObject.CreateInstance<SekaiShaderRegistry>();
            reg.shaders = list.ToArray();
            AssetDatabase.CreateAsset(reg, ShaderRegistryPath);
        }
        AssetDatabase.SaveAssets();
        Debug.Log($"[BuildGachaStandalonePlayer] Saved {ShaderRegistryPath} ({list.Count} shaders).");
    }

    [MenuItem("Sekai Gacha/Build Standalone Player (Win64 OpenGLCore)")]
    public static void BuildPlayer()
    {
        BuildShaderRegistry();
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        new GameObject("GachaViewer").AddComponent<GachaViewer>();
        EditorSceneManager.SaveScene(scene, ScenePath);

        string outExe = Environment.GetEnvironmentVariable("SEKAI_PLAYER_OUT");
        if (string.IsNullOrEmpty(outExe))
            outExe = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "dist", "player", "SekaiGachaPlayer.exe"));
        Directory.CreateDirectory(Path.GetDirectoryName(outExe)!);

        PlayerSettings.productName = "Sekai Gacha Player";
        PlayerSettings.companyName = "SekaiMisc";
        PlayerSettings.runInBackground = true;
        PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
        PlayerSettings.defaultScreenWidth = 1280;
        PlayerSettings.defaultScreenHeight = 720;
        PlayerSettings.resizableWindow = true;
        PlayerSettings.SetScriptingBackend(BuildTargetGroup.Standalone, ScriptingImplementation.Mono2x);
        PlayerSettings.stripEngineCode = false;
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, new[] { GraphicsDeviceType.OpenGLCore });

        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = new[] { ScenePath },
            locationPathName = outExe,
            target = BuildTarget.StandaloneWindows64,
            options = BuildOptions.CompressWithLz4,
        });
        Debug.Log($"[BuildGachaStandalonePlayer] result={report.summary.result}, size={report.summary.totalSize / (1024.0 * 1024.0):F1} MB");
        if (Application.isBatchMode)
            EditorApplication.Exit(report.summary.result == BuildResult.Succeeded ? 0 : 1);
    }
}
