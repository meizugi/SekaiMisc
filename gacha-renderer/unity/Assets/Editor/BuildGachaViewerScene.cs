using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class BuildGachaViewerScene
{
    private const string GachaRoot = "Assets/Sekai/assetbundle/resources/ondemand/live_pv/sp/gacha/";

    [MenuItem("ReSekai/Build Gacha Viewer Scene")]
    public static void BuildAndSave()
    {
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        var go = new GameObject("GachaViewer");
        var viewer = go.AddComponent<GachaViewer>();

        viewer.mainTimelinePrefab = Load<GameObject>(GachaRoot + "main/maintimeline.prefab");
        viewer.orbR2Prefab = Load<GameObject>(GachaRoot + "effect/prefabs/eff_9200_gatya_r02.prefab");
        viewer.orbR3Prefab = Load<GameObject>(GachaRoot + "effect/prefabs/eff_9200_gatya_r03.prefab");
        viewer.orbR4Prefab = Load<GameObject>(GachaRoot + "effect/prefabs/eff_9200_gatya_r04.prefab");

        viewer.hansyaR2Prefab = Load<GameObject>(GachaRoot + "effect/prefabs/eff_9200_hansya_gosen_r02.prefab");
        viewer.hansyaR3Prefab = Load<GameObject>(GachaRoot + "effect/prefabs/eff_9200_hansya_gosen_r03.prefab");
        viewer.hansyaR4Prefab = Load<GameObject>(GachaRoot + "effect/prefabs/eff_9200_hansya_gosen_r04.prefab");
        viewer.hansyaR3ToR4Prefab = Load<GameObject>(GachaRoot + "effect/prefabs/eff_9200_hansya_gosen_r03_r04.prefab");

        viewer.lightR2Clip = Load<AnimationClip>(GachaRoot + "timeline/light/gatya_light_9100.anim");
        viewer.lightR3Clip = Load<AnimationClip>(GachaRoot + "timeline/light/gatya_light_9100_g.anim");
        viewer.lightR4Clip = Load<AnimationClip>(GachaRoot + "timeline/light/gatya_light_9100_p.anim");
        viewer.lightR3ToR4Clip = Load<AnimationClip>(GachaRoot + "timeline/light/gatya_light_9100_g_p.anim");

        viewer.stageTex01 = Load<Texture>(GachaRoot + "model/stage/sourceimages/stage_tex_01.png");
        viewer.stageTex02 = Load<Texture>(GachaRoot + "model/stage/sourceimages/stage_tex_02.png");

        const string scenePath = "Assets/GachaViewer.unity";
        EditorSceneManager.SaveScene(scene, scenePath);
        Debug.Log($"[BuildGachaViewerScene] Saved {scenePath} (mainTimeline={(viewer.mainTimelinePrefab != null ? "OK" : "MISSING")})");
    }

    [MenuItem("ReSekai/Render Gacha Video (MP4)")]
    public static void RenderVideoBatch()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SEKAI_RENDER_OUT")))
        {
            string defaultOut = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "gacha_render.mp4"));
            Environment.SetEnvironmentVariable("SEKAI_RENDER_OUT", defaultOut);
        }
        BuildAndSave();
        EditorApplication.isPlaying = true;
    }

    private static T Load<T>(string path) where T : UnityEngine.Object
    {
        var asset = AssetDatabase.LoadAssetAtPath<T>(path);
        if (asset == null)
            Debug.LogError($"[BuildGachaViewerScene] Missing asset: {path}");
        return asset;
    }
}
