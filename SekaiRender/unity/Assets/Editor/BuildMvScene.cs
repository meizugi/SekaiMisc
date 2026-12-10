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

        // Also register key Unity built-in and URP shaders so Unity never strips them
        // from standalone builds when newer 3DMV/VL props reference e.g. Unlit/Texture or Unlit/Transparent Cutout.
        string[] builtinShaders =
        {
            "Unlit/Texture",
            "Unlit/Transparent",
            "Unlit/Transparent Cutout",
            "Unlit/Color",
            "Sprites/Default",
            "UI/Default",
            "Universal Render Pipeline/Unlit",
            "Universal Render Pipeline/Lit",
            "Universal Render Pipeline/Simple Lit",
            "Universal Render Pipeline/Particles/Unlit",
            "Universal Render Pipeline/Particles/Simple Lit",
            "Particles/Standard Unlit",
            "Standard",
        };
        foreach (string bName in builtinShaders)
        {
            if (byName.ContainsKey(bName)) continue;
            var sh = Shader.Find(bName);
            if (sh != null && sh.isSupported && sh.name != "Hidden/InternalErrorShader")
                byName[bName] = sh;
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

        PlayerSettings.productName = "SekaiRender Player";
        PlayerSettings.companyName = "SekaiRender";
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

    [MenuItem("Sekai 3DMV/Verify Story Reader Prereqs")]
    public static void VerifyStoryPrereqs()
    {
        bool ok = true;
        try
        {
            uint ver = Live2D.Cubism.Core.Unmanaged.CubismCoreDll.GetVersion();
            uint mocVer = Live2D.Cubism.Core.Unmanaged.CubismCoreDll.GetLatestMocVersion();
            Debug.Log($"[StoryPrereqs] Live2DCubismCore OK: version=0x{ver:X8} ({(ver >> 24) & 0xFF}.{(ver >> 16) & 0xFF}.{ver & 0xFFFF}), latestMocVersion={mocVer}");
        }
        catch (Exception ex)
        {
            Debug.LogError($"[StoryPrereqs] Live2DCubismCore FAILED: {ex}");
            ok = false;
        }

        var fontDb = Resources.Load<Font>("font/fot-rodinntlgpro-db");
        var fontEb = Resources.Load<Font>("font/fot-rodinntlgpro-eb");
        Debug.Log($"[StoryPrereqs] Fonts: db={(fontDb != null ? fontDb.name : "NULL")}, eb={(fontEb != null ? fontEb.name : "NULL")}");
        if (fontDb == null || fontEb == null) ok = false;

        string probeDir = Environment.GetEnvironmentVariable("SEKAI_STORY_PROBE_DIR");
        if (!string.IsNullOrEmpty(probeDir) && Directory.Exists(probeDir))
        {
            string scenPath = Path.Combine(probeDir, "event_story", "event_addcolor_2026", "scenario");
            if (File.Exists(scenPath))
            {
                var ab = AssetBundle.LoadFromFile(scenPath);
                try
                {
                    var scenes = ab != null ? ab.LoadAllAssets<Sekai.ScenarioSceneData>() : Array.Empty<Sekai.ScenarioSceneData>();
                    int firstSnips = (scenes.Length > 0 && scenes[0].Snippets != null) ? scenes[0].Snippets.Length : 0;
                    int firstTalks = (scenes.Length > 0 && scenes[0].TalkData != null) ? scenes[0].TalkData.Length : 0;
                    Debug.Log($"[StoryPrereqs] ScenarioSceneData bundle OK: episodes={scenes.Length}, first={((scenes.Length > 0) ? scenes[0].ScenarioId : "none")}, snippets={firstSnips}, talks={firstTalks}");
                    if (scenes.Length == 0 || firstSnips == 0) ok = false;
                }
                finally { if (ab != null) ab.Unload(true); }
            }

            string l2dPath = Path.Combine(probeDir, "live2d", "model", "v2_18mafuyu_casual");
            if (File.Exists(l2dPath))
            {
                var ab = AssetBundle.LoadFromFile(l2dPath);
                try
                {
                    var buildData = ab != null ? ab.LoadAllAssets<Sekai.Live2D.Live2DBuildModelData>() : Array.Empty<Sekai.Live2D.Live2DBuildModelData>();
                    var texts = ab != null ? ab.LoadAllAssets<TextAsset>() : Array.Empty<TextAsset>();
                    var texs = ab != null ? ab.LoadAllAssets<Texture2D>() : Array.Empty<Texture2D>();
                    TextAsset mocAsset = null;
                    foreach (var ta in texts)
                    {
                        if (ta.name.EndsWith(".moc3", StringComparison.OrdinalIgnoreCase) || (ta.bytes != null && ta.bytes.Length > 4 && ta.bytes[0] == 'M' && ta.bytes[1] == 'O' && ta.bytes[2] == 'C' && ta.bytes[3] == '3'))
                        {
                            mocAsset = ta;
                            break;
                        }
                    }
                    int paramCount = -1, partCount = -1, drawCount = -1;
                    if (mocAsset != null)
                    {
                        var moc = Live2D.Cubism.Core.CubismMoc.CreateFrom(mocAsset.bytes);
                        if (moc != null)
                        {
                            var unMoc = moc.AcquireUnmanagedMoc();
                            if (unMoc != null)
                            {
                                var unModel = Live2D.Cubism.Core.Unmanaged.CubismUnmanagedModel.FromMoc(unMoc);
                                if (unModel != null)
                                {
                                    paramCount = unModel.Parameters.Count;
                                    partCount = unModel.Parts.Count;
                                    drawCount = unModel.Drawables.Count;
                                    unModel.Release();
                                }
                                moc.ReleaseUnmanagedMoc();
                            }
                            UnityEngine.Object.DestroyImmediate(moc);
                        }
                    }
                    Debug.Log($"[StoryPrereqs] Live2D bundle OK: buildData={buildData.Length}, texs={texs.Length}, mocAsset={(mocAsset != null ? mocAsset.name : "NULL")}, instantiated params={paramCount}, parts={partCount}, drawables={drawCount}");
                    if (buildData.Length == 0 || paramCount <= 0 || drawCount <= 0) ok = false;
                }
                finally { if (ab != null) ab.Unload(true); }
            }
        }

        Debug.Log($"[StoryPrereqs] RESULT: {(ok ? "PASS" : "FAIL")}");
        if (Application.isBatchMode)
        {
            EditorApplication.Exit(ok ? 0 : 1);
        }
    }
}
