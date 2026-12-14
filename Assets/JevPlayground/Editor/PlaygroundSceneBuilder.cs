using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace JevPlayground.Editor
{
    /// <summary>Menu: Jev Playground > Build Playground Scene. Creates and opens Assets/Scenes/JevPlayground.unity.</summary>
    public static class PlaygroundSceneBuilder
    {
        const string ScenePath = "Assets/Scenes/JevPlayground.unity";
        const string MaterialDir = "Assets/JevPlayground/Materials";
        const float HalfSize = 20f;

        [MenuItem("Jev Playground/Build Playground Scene")]
        public static void Build()
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            if (File.Exists(ScenePath) &&
                !EditorUtility.DisplayDialog("Jev Playground", $"{ScenePath} already exists. Overwrite it?", "Overwrite", "Cancel"))
                return;

            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            // Lighting
            var sun = new GameObject("Sun").AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.intensity = 1.2f;
            sun.shadows = LightShadows.Soft;
            sun.transform.rotation = Quaternion.Euler(50f, -30f, 0f);
            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.45f, 0.47f, 0.52f);

            // Arena
            var arena = new GameObject("Arena").transform;
            var floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
            floor.name = "Floor";
            floor.transform.SetParent(arena);
            floor.transform.localScale = new Vector3(HalfSize * 2f, 1f, HalfSize * 2f);
            floor.transform.position = new Vector3(0f, -0.5f, 0f);
            SetColor(floor, "Floor", new Color(0.62f, 0.64f, 0.66f));

            var wallMat = Mat("Wall", new Color(0.35f, 0.38f, 0.45f));
            Wall(arena, "Wall North", new Vector3(0, 1.5f, HalfSize + 0.5f), new Vector3(HalfSize * 2f + 2f, 3f, 1f), wallMat);
            Wall(arena, "Wall South", new Vector3(0, 1.5f, -HalfSize - 0.5f), new Vector3(HalfSize * 2f + 2f, 3f, 1f), wallMat);
            Wall(arena, "Wall East", new Vector3(HalfSize + 0.5f, 1.5f, 0), new Vector3(1f, 3f, HalfSize * 2f), wallMat);
            Wall(arena, "Wall West", new Vector3(-HalfSize - 0.5f, 1.5f, 0), new Vector3(1f, 3f, HalfSize * 2f), wallMat);

            // Landmarks so tasks have something to refer to
            var landmarks = new GameObject("Landmarks").transform;
            Pad(landmarks, "red pad", new Vector3(12f, 0f, 12f), new Color(0.9f, 0.2f, 0.2f));
            Pad(landmarks, "green pad", new Vector3(-12f, 0f, 12f), new Color(0.2f, 0.8f, 0.3f));
            Pad(landmarks, "blue pad", new Vector3(-12f, 0f, -12f), new Color(0.2f, 0.4f, 0.95f));
            Crate(landmarks, new Vector3(10f, 0f, -10f));

            // Towers
            var director = new GameObject("Towers").AddComponent<TowerDirector>();
            director.projectileMaterial = Mat("Projectile", new Color(1f, 0.3f, 0.9f));
            var towerMat = Mat("Tower", new Color(0.25f, 0.2f, 0.3f));
            Tower(director, "west tower", new Vector3(-16f, 0f, -4f), towerMat);
            Tower(director, "east tower", new Vector3(16f, 0f, 4f), towerMat);

            // Player
            var player = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            player.name = "Player";
            Object.DestroyImmediate(player.GetComponent<CapsuleCollider>());
            player.transform.position = new Vector3(0f, 1.05f, 0f);
            SetColor(player, "Player", new Color(1f, 0.75f, 0.2f));
            var cc = player.AddComponent<CharacterController>();
            cc.height = 2f;
            cc.radius = 0.5f;
            cc.center = Vector3.zero;
            var motor = player.AddComponent<PlayerMotor>();
            director.player = motor;

            var nose = GameObject.CreatePrimitive(PrimitiveType.Cube);
            nose.name = "Facing";
            Object.DestroyImmediate(nose.GetComponent<BoxCollider>());
            nose.transform.SetParent(player.transform, false);
            nose.transform.localPosition = new Vector3(0f, 0.5f, 0.45f);
            nose.transform.localScale = new Vector3(0.3f, 0.2f, 0.3f);
            SetColor(nose, "PlayerFacing", new Color(0.15f, 0.15f, 0.15f));

            // Camera
            var camGo = new GameObject("Main Camera") { tag = "MainCamera" };
            var cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.55f, 0.7f, 0.85f);
            camGo.AddComponent<AudioListener>();
            var follow = camGo.AddComponent<FollowCamera>();
            follow.target = player.transform;
            camGo.transform.position = player.transform.position + follow.offset;
            camGo.transform.rotation = Quaternion.LookRotation(-follow.offset, Vector3.up);

            // Jev
            var jev = new GameObject("Jev");
            var pilot = jev.AddComponent<JevPilot>();
            pilot.player = motor;
            pilot.arenaHalfSize = HalfSize;
            var ui = jev.AddComponent<PlaygroundUI>();
            ui.pilot = pilot;
            ui.towers = director;

            EditorSceneManager.SaveScene(scene, ScenePath);
            AssetDatabase.SaveAssets();
            Debug.Log($"[Jev Playground] Built {ScenePath}. Press Play.");
        }

        static void Tower(TowerDirector director, string name, Vector3 pos, Material mat)
        {
            var body = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            body.name = name;
            body.transform.SetParent(director.transform);
            body.transform.position = pos + Vector3.up * 1.5f;
            body.transform.localScale = new Vector3(1.6f, 1.5f, 1.6f); // 3 m tall
            body.GetComponent<Renderer>().sharedMaterial = mat;

            var head = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            head.name = "Head";
            Object.DestroyImmediate(head.GetComponent<Collider>());
            head.transform.SetParent(body.transform, false);
            head.transform.localPosition = new Vector3(0f, 1.1f, 0f);
            head.transform.localScale = new Vector3(0.8f, 0.8f, 0.8f);
            head.GetComponent<Renderer>().sharedMaterial = director.projectileMaterial;

            // Muzzle sits above the collider so shots don't start inside the tower.
            var muzzle = new GameObject("Muzzle").transform;
            muzzle.SetParent(body.transform, false);
            muzzle.position = pos + Vector3.up * 3.6f;

            var tower = body.AddComponent<JevPlayground.Tower>();
            tower.displayName = name;
            tower.director = director;
            tower.muzzle = muzzle;
        }

        static void Wall(Transform parent, string name, Vector3 pos, Vector3 scale, Material mat)
        {
            var w = GameObject.CreatePrimitive(PrimitiveType.Cube);
            w.name = name;
            w.transform.SetParent(parent);
            w.transform.position = pos;
            w.transform.localScale = scale;
            w.GetComponent<Renderer>().sharedMaterial = mat;
        }

        static void Pad(Transform parent, string name, Vector3 pos, Color color)
        {
            var pad = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            pad.name = name;
            Object.DestroyImmediate(pad.GetComponent<CapsuleCollider>());
            pad.transform.SetParent(parent);
            pad.transform.position = pos + Vector3.up * 0.02f;
            pad.transform.localScale = new Vector3(3f, 0.02f, 3f);
            SetColor(pad, name, color);
            var lm = pad.AddComponent<Landmark>();
            lm.displayName = name;
            lm.description = "A flat colored circle on the floor, 3 m wide. Standing on it counts as being at it.";
            lm.reachRadius = 1.5f;
        }

        static void Crate(Transform parent, Vector3 pos)
        {
            var crate = GameObject.CreatePrimitive(PrimitiveType.Cube);
            crate.name = "yellow crate";
            crate.transform.SetParent(parent);
            crate.transform.position = pos + Vector3.up * 0.5f;
            crate.transform.localScale = new Vector3(2f, 1f, 2f);
            SetColor(crate, "Crate", new Color(0.95f, 0.85f, 0.2f));
            var lm = crate.AddComponent<Landmark>();
            lm.displayName = "yellow crate";
            lm.description = "A 2 m wide, 1 m tall box. Too tall to walk onto; the character must jump while next to it to get on top.";
            lm.reachRadius = 1.5f;
        }

        static void SetColor(GameObject go, string matName, Color color) =>
            go.GetComponent<Renderer>().sharedMaterial = Mat(matName, color);

        static Material Mat(string name, Color color)
        {
            if (!AssetDatabase.IsValidFolder(MaterialDir))
            {
                Directory.CreateDirectory(MaterialDir);
                AssetDatabase.Refresh();
            }
            string path = $"{MaterialDir}/{name.Replace(' ', '_')}.mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null)
            {
                var shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
                mat = new Material(shader);
                AssetDatabase.CreateAsset(mat, path);
            }
            mat.SetColor("_BaseColor", color);
            mat.color = color;
            EditorUtility.SetDirty(mat);
            return mat;
        }
    }
}
