using System;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class BuildMvScene
{
    private const string ScenePath = "Assets/MvViewer.unity";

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
        // Maximize Game View so it behaves like a clean 3D playback window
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
}
