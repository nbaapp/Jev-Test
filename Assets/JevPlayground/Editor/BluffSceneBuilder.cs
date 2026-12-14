using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace JevPlayground.Editor
{
    /// <summary>Menu: Jev Playground > Build Bluff Scene. Creates and opens Assets/Scenes/JevBluff.unity.</summary>
    public static class BluffSceneBuilder
    {
        const string ScenePath = "Assets/Scenes/JevBluff.unity";

        [MenuItem("Jev Playground/Build Bluff Scene")]
        public static void Build()
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            if (File.Exists(ScenePath) &&
                !EditorUtility.DisplayDialog("Jev Bluff", $"{ScenePath} already exists. Overwrite it?", "Overwrite", "Cancel"))
                return;

            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            // The whole game is IMGUI; the camera only clears the screen.
            var camGo = new GameObject("Main Camera") { tag = "MainCamera" };
            var cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.07f, 0.22f, 0.14f);
            camGo.AddComponent<AudioListener>();

            var go = new GameObject("Bluff");
            var game = go.AddComponent<BluffGame>();
            var brain = go.AddComponent<BluffBrain>();
            var ui = go.AddComponent<BluffUI>();
            game.brain = brain;
            ui.game = game;
            ui.brain = brain;

            EditorSceneManager.SaveScene(scene, ScenePath);
            AssetDatabase.SaveAssets();
            Debug.Log($"[Jev Skull] Built {ScenePath}. Press Play.");
        }
    }
}
