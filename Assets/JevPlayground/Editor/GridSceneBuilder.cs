using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace JevPlayground.Editor
{
    /// <summary>Menu: Jev Playground > Build Grid Scene. Creates and opens Assets/Scenes/JevGrid.unity.</summary>
    public static class GridSceneBuilder
    {
        const string ScenePath = "Assets/Scenes/JevGrid.unity";
        const string MaterialDir = "Assets/JevPlayground/Materials";

        [MenuItem("Jev Playground/Build Grid Scene")]
        public static void Build()
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            if (File.Exists(ScenePath) &&
                !EditorUtility.DisplayDialog("Jev Grid", $"{ScenePath} already exists. Overwrite it?", "Overwrite", "Cancel"))
                return;

            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            // Camera (GridUI frames it to the grid at runtime)
            var camGo = new GameObject("Main Camera") { tag = "MainCamera" };
            var cam = camGo.AddComponent<Camera>();
            cam.orthographic = true;
            cam.orthographicSize = 10f;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.05f, 0.055f, 0.07f);
            camGo.transform.position = new Vector3(0f, 0f, -10f);
            camGo.AddComponent<AudioListener>();

            // Grid
            var gridGo = new GameObject("Grid");
            gridGo.AddComponent<SpriteRenderer>();
            var world = gridGo.AddComponent<GridWorld>();
            world.cellMaterial = SpriteMaterial();

            // Jev
            var jev = new GameObject("Jev");
            var brain = jev.AddComponent<GridBrain>();
            brain.world = world;
            var ui = jev.AddComponent<GridUI>();
            ui.world = world;
            ui.brain = brain;
            ui.cam = cam;

            EditorSceneManager.SaveScene(scene, ScenePath);
            AssetDatabase.SaveAssets();
            Debug.Log($"[Jev Grid] Built {ScenePath}. Press Play.");
        }

        /// <summary>An unlit sprite material, so cell colors show exactly as set regardless of lighting.</summary>
        static Material SpriteMaterial()
        {
            if (!AssetDatabase.IsValidFolder(MaterialDir))
            {
                Directory.CreateDirectory(MaterialDir);
                AssetDatabase.Refresh();
            }
            string path = $"{MaterialDir}/GridCells.mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat != null) return mat;

            var shader = Shader.Find("Universal Render Pipeline/2D/Sprite-Unlit-Default") ?? Shader.Find("Sprites/Default");
            mat = new Material(shader);
            AssetDatabase.CreateAsset(mat, path);
            return mat;
        }
    }
}
