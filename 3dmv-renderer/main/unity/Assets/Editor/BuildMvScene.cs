using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

public static class BuildMvScene
{
    private const string ScenePath = "Assets/MvViewer.unity";
    private const string ShaderRegistryPath = "Assets/Resources/SekaiShaderRegistry.asset";

    [MenuItem("Sekai 3DMV/Build MV Viewer Scene")]
    public static void BuildAndSave()
    {
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        var go = new GameObject("MvViewer");
        go.AddComponent<MvViewer>();
        EditorSceneManager.SaveScene(scene, ScenePath);
        Debug.Log($"[BuildMvScene] Saved {ScenePath}");
    }

    [MenuItem("Sekai 3DMV/Launch Live 3DMV")]
    public static void LaunchLive()
    {
        BuildAndSave();
        try
        {
            var gameViewType = Type.GetType("UnityEditor.GameView,UnityEditor");
            if (gameViewType != null)
            {
                var gv = EditorWindow.GetWindow(gameViewType);
                if (gv != null)
                {
                    gv.Focus();
                    gv.maximized = true;
                }
            }
        }
        catch { }
        EditorApplication.isPlaying = true;
    }

    [MenuItem("Sekai 3DMV/Render 3DMV MP4")]
    public static void RenderMp4()
    {
        BuildAndSave();
        EditorApplication.isPlaying = true;
    }

    [MenuItem("Sekai 3DMV/Build Shader Registry")]
    public static void BuildShaderRegistry()
    {
        var byName = new Dictionary<string, Shader>(StringComparer.Ordinal);
        string[] searchDirs = { "Assets/Resources", "Assets/Objects" };
        foreach (string dir in searchDirs)
        {
            if (!AssetDatabase.IsValidFolder(dir)) continue;
            string[] guids = AssetDatabase.FindAssets("t:Shader", new[] { dir });
            foreach (string g in guids)
            {
                string p = AssetDatabase.GUIDToAssetPath(g);
                var sh = AssetDatabase.LoadAssetAtPath<Shader>(p);
                if (sh == null || string.IsNullOrEmpty(sh.name)) continue;
                if (sh.name == "Hidden/InternalErrorShader") continue;
                if (!byName.ContainsKey(sh.name) || (!byName[sh.name].isSupported && sh.isSupported))
                    byName[sh.name] = sh;
            }
        }

        var list = new List<Shader>(byName.Values);
        list.Sort((a, b) => string.CompareOrdinal(a.name, b.name));

        Directory.CreateDirectory(Path.GetDirectoryName(ShaderRegistryPath)!);
        var existing = AssetDatabase.LoadAssetAtPath<SekaiShaderRegistry>(ShaderRegistryPath);
        if (existing != null)
        {
            existing.shaders = list.ToArray();
            EditorUtility.SetDirty(existing);
        }
        else
        {
            var reg = ScriptableObject.CreateInstance<SekaiShaderRegistry>();
            reg.shaders = list.ToArray();
            AssetDatabase.CreateAsset(reg, ShaderRegistryPath);
        }
        AssetDatabase.SaveAssets();
        Debug.Log($"[BuildMvScene] Saved {ShaderRegistryPath} with {list.Count} shaders.");
    }

    [MenuItem("Sekai 3DMV/Build Standalone Player (Win64 OpenGLCore)")]
    public static void BuildStandalonePlayer()
    {
        BuildShaderRegistry();
        BuildAndSave();

        string outExe = Environment.GetEnvironmentVariable("SEKAI_PLAYER_OUT");
        if (string.IsNullOrEmpty(outExe))
        {
            outExe = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "..", "dist", "player", "SekaiMvPlayer.exe"));
        }
        Directory.CreateDirectory(Path.GetDirectoryName(outExe)!);

        PlayerSettings.productName = "Sekai 3DMV Player";
        PlayerSettings.companyName = "Sekai3DMVStudio";
        PlayerSettings.runInBackground = true;
        PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
        PlayerSettings.defaultScreenWidth = 1280;
        PlayerSettings.defaultScreenHeight = 720;
        PlayerSettings.resizableWindow = true;
        PlayerSettings.SetScriptingBackend(BuildTargetGroup.Standalone, ScriptingImplementation.Mono2x);
        PlayerSettings.stripEngineCode = false;
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, new[] { GraphicsDeviceType.OpenGLCore });

        var opts = new BuildPlayerOptions
        {
            scenes = new[] { ScenePath },
            locationPathName = outExe,
            target = BuildTarget.StandaloneWindows64,
            options = BuildOptions.CompressWithLz4,
        };

        Debug.Log($"[BuildMvScene] Building StandaloneWindows64 Player -> {outExe}");
        BuildReport report = BuildPipeline.BuildPlayer(opts);
        BuildSummary summary = report.summary;
        Debug.Log($"[BuildMvScene] Build result={summary.result}, errors={summary.totalErrors}, warnings={summary.totalWarnings}, size={summary.totalSize / (1024.0 * 1024.0):F1} MB, time={summary.totalTime.TotalSeconds:F1}s");

        if (Application.isBatchMode)
        {
            EditorApplication.Exit(summary.result == BuildResult.Succeeded ? 0 : 1);
        }
    }
}
