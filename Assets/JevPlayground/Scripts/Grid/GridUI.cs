using UnityEngine;

namespace JevPlayground
{
    /// <summary>
    /// IMGUI panel for the grid scene: world rules, step/run controls, tile brushes, grid editing,
    /// stats, and an inspector for the hovered tile. Click or drag on the grid to paint with the
    /// selected brush. Also keeps the orthographic camera framing the grid right of the panel.
    /// </summary>
    public class GridUI : MonoBehaviour
    {
        public GridWorld world;
        public GridBrain brain;
        public Camera cam;
        [Tooltip("Size of the panel (text, buttons, width).")]
        [Range(0.5f, 4f)] public float uiScale = 2f;

        const float PanelWidth = 400f;
        const float Margin = 12f;

        static readonly (string label, string text)[] Examples =
        {
            ("Living world", null), // GridBrain's default rules
            ("Wildfire", "Fire spreads into every neighboring Forest tile. A Fire tile burns out into Ash on the next tick. Water never burns. " +
                         "Ash slowly recovers into Plains, and Plains next to Forest slowly grow into Forest. Nothing else changes."),
            ("Civilization", "Plains next to a Town become Farm. A Town with at least three Farms around it spreads into neighboring Plains. " +
                             "Plains next to Water are especially likely to become Farm. People appear next to Towns, and a Person standing on open Plains starts a new Farm. " +
                             "Forest next to a Farm is cleared into Plains."),
            ("Monsters", "Monsters move one tile toward the nearest Person or Town each tick: Plains next to a Monster may become Monster, and a Monster with no Person or Town nearby becomes Plains. " +
                         "A Town next to two or more Monsters is destroyed and becomes Ash. A Person next to a Monster dies, leaving Plains. " +
                         "A Monster next to three or more People is defeated, leaving Plains."),
            ("Floods", "Water next to three or more other Water tiles spreads into neighboring Plains and Farm. " +
                       "A lone Water tile with no Water neighbors dries up into Plains. Forest next to Water is never flooded."),
        };

        string widthText, heightText;
        float density = 0.3f;
        string brush;
        string defaultRules;
        bool showState;
        Vector2 scroll, stateScroll;
        bool painting;
        int lastPainted = -1;
        GUIStyle wrapStyle, headerStyle, boxStyle, monoStyle, brushStyle;

        void Start()
        {
            widthText = world.Width.ToString();
            heightText = world.Height.ToString();
            defaultRules = brain.worldRules;
            if (world.tileTypes.Count > 0) brush = world.tileTypes[Mathf.Min(1, world.tileTypes.Count - 1)].name;
        }

        void LateUpdate() => FrameCamera();

        /// <summary>Fits the grid into the area right of the panel.</summary>
        void FrameCamera()
        {
            if (cam == null || world == null) return;
            float panelPx = (PanelWidth + Margin * 2f) * uiScale;
            float availW = Mathf.Max(100f, Screen.width - panelPx), availH = Screen.height;
            float unitsPerPixel = Mathf.Max(world.WorldSize.x / (availW * 0.92f), world.WorldSize.y / (availH * 0.92f));
            cam.orthographic = true;
            cam.orthographicSize = Screen.height * unitsPerPixel * 0.5f;
            Vector3 center = world.WorldCenter;
            cam.transform.position = new Vector3(center.x - panelPx * 0.5f * unitsPerPixel, center.y, -10f);
        }

        int CellUnderMouse(Vector2 guiPos)
        {
            if (guiPos.x < (PanelWidth + Margin * 2f) * uiScale) return -1;
            Vector3 world3 = cam.ScreenToWorldPoint(new Vector3(guiPos.x, Screen.height - guiPos.y, 10f));
            return world.CellAt(world3);
        }

        void OnGUI()
        {
            EnsureStyles();
            GUI.matrix = Matrix4x4.identity;
            HandleGridMouse(); // in screen pixels

            GUI.matrix = Matrix4x4.Scale(new Vector3(uiScale, uiScale, 1f));
            GUILayout.BeginArea(new Rect(Margin, Margin, PanelWidth, Screen.height / uiScale - Margin * 2f), boxStyle);
            scroll = GUILayout.BeginScrollView(scroll);

            GUILayout.Label("Jev Grid", headerStyle);
            GUILayout.Label("Each tile asks Jev on its own what to become next: it sees only the world rules, its own state and its 8 neighbors. " +
                            "Pick a brush and click or drag on the grid to paint.", wrapStyle);

            DrawRule();
            DrawControls();
            DrawBrushes();
            DrawEditing();
            DrawStats();
            DrawInspector();

            GUILayout.EndScrollView();
            GUILayout.EndArea();
            GUI.matrix = Matrix4x4.identity;
        }

        void HandleGridMouse()
        {
            var e = Event.current;
            int cell = CellUnderMouse(e.mousePosition);
            if (e.type == EventType.Repaint) world.HoverIndex = cell;

            if (e.type == EventType.MouseUp) { painting = false; lastPainted = -1; return; }
            if (brain.Busy || cell < 0 || e.button != 0 || string.IsNullOrEmpty(brush)) return;

            if (e.type == EventType.MouseDown)
            {
                GUI.FocusControl(null);
                painting = true;
                world.Set(cell, brush);
                lastPainted = cell;
                e.Use();
            }
            else if (e.type == EventType.MouseDrag && painting && cell != lastPainted)
            {
                world.Set(cell, brush);
                lastPainted = cell;
                e.Use();
            }
        }

        void DrawRule()
        {
            Section("World rules (shared by every tile)");
            GUI.enabled = !brain.Busy;
            brain.worldRules = GUILayout.TextArea(brain.worldRules, GUILayout.MinHeight(90));

            GUILayout.Label("Examples:", wrapStyle);
            for (int i = 0; i < Examples.Length; i += 3)
            {
                GUILayout.BeginHorizontal();
                for (int k = i; k < Mathf.Min(i + 3, Examples.Length); k++)
                    if (GUILayout.Button(Examples[k].label)) brain.worldRules = Examples[k].text ?? defaultRules;
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(4);
            brain.pick = (GridBrain.Pick)GUILayout.Toolbar((int)brain.pick, new[] { "Most likely state", "Sample Jev's odds" });
            GUILayout.Label(brain.pick == GridBrain.Pick.Sample
                ? "Each tile draws its next state from Jev's probabilities, so \"slowly\" and \"occasionally\" rules happen some of the time."
                : "Each tile takes Jev's top answer. Deterministic, but rare events never fire.", wrapStyle);
            brain.tellCellsGeneration = GUILayout.Toggle(brain.tellCellsGeneration, " Tell tiles the tick number (disables cache hits)");
            GUI.enabled = true;
        }

        void DrawControls()
        {
            Section("Run");
            GUILayout.BeginHorizontal();
            GUI.enabled = !brain.Busy && !brain.Running;
            if (GUILayout.Button("Step", GUILayout.Height(28))) brain.Step();
            if (GUILayout.Button($"Run {brain.generationsPerRun}", GUILayout.Height(28))) brain.Run();
            GUI.enabled = brain.Running;
            if (GUILayout.Button("Pause", GUILayout.Height(28))) brain.Pause();
            GUI.enabled = brain.Busy;
            if (GUILayout.Button("Cancel", GUILayout.Height(28))) brain.Cancel();
            GUI.enabled = true;
            GUILayout.EndHorizontal();

            brain.generationsPerRun = Mathf.RoundToInt(Slider("Ticks/run", brain.generationsPerRun, 1, 100, "0"));
            brain.secondsBetweenGenerations = Slider("Delay", brain.secondsBetweenGenerations, 0f, 2f, "0.0", "s");
            if (brain.pick == GridBrain.Pick.MostLikely)
                brain.stopWhenStable = GUILayout.Toggle(brain.stopWhenStable, " Stop the run when nothing changes");
        }

        void DrawBrushes()
        {
            Section("Tile types · brush");
            var counts = world.StateCounts();
            var types = world.tileTypes;
            float w = (PanelWidth - 40f) / 3f;
            for (int i = 0; i < types.Count; i += 3)
            {
                GUILayout.BeginHorizontal();
                for (int k = i; k < Mathf.Min(i + 3, types.Count); k++)
                {
                    var t = types[k];
                    counts.TryGetValue(t.name, out int n);
                    string label = $"<color=#{ColorUtility.ToHtmlStringRGB(t.color)}>■</color> {t.name}  <size=10>{n}</size>";
                    if (GUILayout.Toggle(brush == t.name, label, brushStyle, GUILayout.Width(w))) brush = t.name;
                }
                GUILayout.EndHorizontal();
            }
            GUILayout.Label("Edit tile types (names, the descriptions Jev sees, colors) on the Grid object's GridWorld component. " +
                            "The first one is the blank ground.", wrapStyle);
        }

        void DrawEditing()
        {
            Section("Grid");
            GUI.enabled = !brain.Busy;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button($"Clear to {world.Ground}")) world.Clear();
            if (GUILayout.Button($"Fill with {brush}") && !string.IsNullOrEmpty(brush)) world.Fill(_ => brush);
            if (GUILayout.Button("Scatter")) world.Scatter(density);
            GUILayout.EndHorizontal();
            density = Slider("Density", density, 0.05f, 0.95f, "0.00");

            GUILayout.BeginHorizontal();
            GUILayout.Label("Size", GUILayout.Width(80));
            widthText = GUILayout.TextField(widthText, GUILayout.Width(40));
            GUILayout.Label("×", GUILayout.Width(12));
            heightText = GUILayout.TextField(heightText, GUILayout.Width(40));
            if (GUILayout.Button("Resize") && int.TryParse(widthText, out int w) && int.TryParse(heightText, out int h))
            {
                world.Resize(w, h);
                widthText = world.Width.ToString();
                heightText = world.Height.ToString();
            }
            GUILayout.EndHorizontal();
            GUILayout.Label($"{world.Count} tiles → up to {world.Count} Jev calls per tick (fewer with cache hits).", wrapStyle);

            world.wrapEdges = GUILayout.Toggle(world.wrapEdges, " Wrap edges (torus)");
            GUI.enabled = true;

            world.view = (GridWorld.View)GUILayout.Toolbar((int)world.view, new[] { "Show states", "Show Jev's confidence" });
        }

        void DrawStats()
        {
            Section("Status");
            if (!brain.HasKey)
            {
                GUILayout.Label($"<color=#ff8080>No API key.</color> Set TYPESAFE_API_KEY or create {JevClient.KeyFileRelativePath}.", wrapStyle);
                if (GUILayout.Button("Reload key")) brain.ReloadKey();
            }

            GUILayout.Label($"Tick <b>{world.Generation}</b>" +
                            (brain.LastChanged >= 0 ? $" · last tick changed {brain.LastChanged}" : "") +
                            (brain.Running ? $" · <color=#80d0ff>running, {brain.RunGenerationsLeft} left</color>" : ""), wrapStyle);
            GUILayout.Label(brain.Status, wrapStyle);

            if (brain.Busy)
            {
                Rect r = GUILayoutUtility.GetRect(200, 14, GUILayout.ExpandWidth(true));
                GUI.Box(r, GUIContent.none);
                GUI.Box(new Rect(r.x, r.y, r.width * brain.GenerationDone / Mathf.Max(1, brain.GenerationTotal), r.height), GUIContent.none);
            }
            else if (brain.GenerationTotal > 0)
            {
                GUILayout.Label($"Last tick: {brain.LastGenerationSeconds:0.0}s · {brain.GenerationCacheHits} cache hits" +
                                (brain.GenerationFailures > 0 ? $" · <color=#ff8080>{brain.GenerationFailures} failed</color>" : ""), wrapStyle);
            }

            GUILayout.Label($"Session: {brain.SessionCalls:N0} calls · {brain.SessionCacheHits:N0} cache hits · " +
                            $"{brain.SessionInputTokens:N0} input tokens · ≈${brain.SessionCostUsd:0.0000}", wrapStyle);
            GUILayout.BeginHorizontal();
            brain.useCache = GUILayout.Toggle(brain.useCache, " Cache identical neighborhoods");
            if (GUILayout.Button("Clear cache", GUILayout.Width(90))) brain.ClearCache();
            GUILayout.EndHorizontal();
            brain.maxConcurrentRequests = Mathf.RoundToInt(Slider("Parallel", brain.maxConcurrentRequests, 1, 32, "0", " req"));

            if (!string.IsNullOrEmpty(brain.LastError))
                GUILayout.Label($"<color=#ff8080>{brain.LastError}</color>", wrapStyle);
        }

        void DrawInspector()
        {
            Section("Hovered tile");
            int i = world.HoverIndex;
            if (i < 0 || i >= world.Count)
            {
                GUILayout.Label("Hover a tile to inspect it.", wrapStyle);
                return;
            }

            string state = world.StateOf(i);
            var neighbors = world.NeighborCounts(world.CopyCells(), i);
            GUILayout.Label($"Column {world.Column(i) + 1}, row {world.Row(i) + 1} · " +
                            $"<b><color=#{ColorUtility.ToHtmlStringRGB(world.ColorOf(state))}>{state}</color></b>" +
                            (world.HadError(i) ? " · <color=#ff8080>last request failed</color>" : ""), wrapStyle);
            GUILayout.Label("Neighbors: " + string.Join(", ", neighbors.ConvertAll(kv => $"{kv.Value} {kv.Key}")), wrapStyle);

            float conf = world.LastConfidence(i);
            string answer = world.LastAnswer(i);
            GUILayout.Label(answer == null
                ? "Jev hasn't judged it yet."
                : $"Jev's last odds: {answer}" + (float.IsNaN(conf) ? "" : $" · confidence {conf:0.00}"), wrapStyle);

            showState = GUILayout.Toggle(showState, " Show the state Jev saw for this tile last tick");
            if (showState)
            {
                string json = world.LastState(i) ?? "(not asked yet)";
                stateScroll = GUILayout.BeginScrollView(stateScroll, GUILayout.Height(220));
                GUILayout.Label(json, monoStyle);
                GUILayout.EndScrollView();
            }
        }

        void Section(string title)
        {
            GUILayout.Space(8);
            GUILayout.Label($"<b>{title}</b>", wrapStyle);
        }

        float Slider(string label, float value, float min, float max, string format, string unit = "")
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, GUILayout.Width(80));
            value = GUILayout.HorizontalSlider(value, min, max, GUILayout.ExpandWidth(true));
            GUILayout.Label(value.ToString(format) + unit, GUILayout.Width(56));
            GUILayout.EndHorizontal();
            return value;
        }

        void EnsureStyles()
        {
            if (wrapStyle != null) return;
            wrapStyle = new GUIStyle(GUI.skin.label) { wordWrap = true, richText = true };
            headerStyle = new GUIStyle(GUI.skin.label) { fontSize = 16, fontStyle = FontStyle.Bold };
            boxStyle = new GUIStyle(GUI.skin.box) { padding = new RectOffset(10, 10, 8, 10) };
            monoStyle = new GUIStyle(GUI.skin.label) { wordWrap = false, fontSize = 11 };
            brushStyle = new GUIStyle(GUI.skin.button) { richText = true, alignment = TextAnchor.MiddleLeft };
        }
    }
}
