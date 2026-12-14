using System.Linq;
using UnityEngine;

namespace JevPlayground
{
    /// <summary>
    /// IMGUI overlay: a task box, a button to hand control to Jev, and a readout of what Jev
    /// decided. Enter in the task box starts a segment (Shift+Enter for a newline); Escape
    /// leaves the box so WASD drives the player again.
    /// </summary>
    public class PlaygroundUI : MonoBehaviour
    {
        public JevPilot pilot;
        public TowerDirector towers;
        [Tooltip("Size of the panel (text, buttons, width).")]
        [Range(0.5f, 4f)] public float uiScale = 2f;

        /// <summary>True while the task box has keyboard focus, so WASD doesn't move the player.</summary>
        public static bool IsTyping { get; private set; }

        const string TaskControl = "jev_task";
        const float PanelWidth = 380f;
        string taskText = "Go to the red pad, then jump.";
        GUIStyle wrapStyle, boxStyle, headerStyle;

        void OnGUI()
        {
            EnsureStyles();
            HandleKeys();

            GUI.matrix = Matrix4x4.Scale(new Vector3(uiScale, uiScale, 1f));
            GUILayout.BeginArea(new Rect(12, 12, PanelWidth, Screen.height / uiScale - 24));
            GUILayout.BeginVertical(boxStyle);

            GUILayout.Label("Jev Playground", headerStyle);
            GUILayout.Label("WASD / arrows move, Space jumps. Your input overrides Jev at any time.", wrapStyle);

            GUILayout.Space(6);
            GUILayout.Label("Task for Jev's next segment:");
            GUI.SetNextControlName(TaskControl);
            taskText = GUILayout.TextArea(taskText, GUILayout.MinHeight(54));
            GUILayout.Label("Enter = start · Shift+Enter = newline · Esc = back to game", wrapStyle);

            GUILayout.BeginHorizontal();
            GUI.enabled = !pilot.SegmentActive;
            if (GUILayout.Button($"Give Jev control ({pilot.segmentSeconds:0}s)", GUILayout.Height(28))) Begin();
            GUI.enabled = pilot.SegmentActive;
            if (GUILayout.Button("Take back", GUILayout.Height(28), GUILayout.Width(90))) pilot.StopSegment("You took control back.");
            GUI.enabled = true;
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            DrawStatus();

            GUILayout.EndVertical();
            GUILayout.EndArea();
            GUI.matrix = Matrix4x4.identity;

            IsTyping = GUI.GetNameOfFocusedControl() == TaskControl;
        }

        void HandleKeys()
        {
            var e = Event.current;
            bool inBox = GUI.GetNameOfFocusedControl() == TaskControl;

            // Clicking the game view (right of the panel) leaves the task box.
            if (e.type == EventType.MouseDown && e.mousePosition.x > (PanelWidth + 12) * uiScale && inBox)
            {
                GUI.FocusControl(null);
                return;
            }
            if (e.type != EventType.KeyDown) return;

            if (inBox && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter) && !e.shift)
            {
                e.Use();
                Begin();
            }
            else if (inBox && e.keyCode == KeyCode.Escape)
            {
                e.Use();
                GUI.FocusControl(null);
            }
        }

        void Begin()
        {
            GUI.FocusControl(null); // hand the keyboard back to the game
            pilot.StartSegment(taskText);
        }

        void DrawStatus()
        {
            if (!pilot.HasKey)
            {
                GUILayout.Label($"<color=#ff8080>No API key.</color> Set TYPESAFE_API_KEY or create {JevClient.KeyFileRelativePath} in the project folder.", wrapStyle);
                if (GUILayout.Button("Reload key")) pilot.ReloadKey();
                GUILayout.Space(4);
            }

            string who = pilot.SegmentActive
                ? $"<color=#80d0ff>JEV</color> · {pilot.SegmentTimeLeft:0.0}s left · call {pilot.SegmentCalls}/{pilot.maxCallsPerSegment}"
                : "<color=#a0ffa0>YOU</color>";
            GUILayout.Label($"Control: {who}", wrapStyle);
            if (pilot.SegmentActive && pilot.player.HumanOverriding)
                GUILayout.Label("<color=#ffd080>You're overriding Jev's movement</color>", wrapStyle);
            GUILayout.Label(pilot.Status, wrapStyle);
            if (!string.IsNullOrEmpty(pilot.CurrentTask))
                GUILayout.Label($"<i>Task: {pilot.CurrentTask}</i>", wrapStyle);

            GUILayout.Space(4);
            GUILayout.Label($"Last decision: move <b>{pilot.LastMove}</b> (conf {pilot.LastMoveConfidence:0.00}) · " +
                            $"stop-at-target p={pilot.LastStop:0.00} · jump p={pilot.LastJump:0.00} · done p={pilot.LastDone:0.00}", wrapStyle);
            if (pilot.SegmentActive)
                GUILayout.Label($"Order: {pilot.CurrentOrderDescription}", wrapStyle);
            if (!string.IsNullOrEmpty(pilot.LastMoveNote))
                GUILayout.Label($"<color=#ffd080>{pilot.LastMoveNote}</color>", wrapStyle);

            foreach (var kv in pilot.LastMoveProbabilities.Take(6))
            {
                if (kv.Value < 0.02f) continue;
                GUILayout.BeginHorizontal();
                GUILayout.Label(kv.Key, GUILayout.Width(120));
                Rect r = GUILayoutUtility.GetRect(200, 14);
                GUI.Box(new Rect(r.x, r.y + 2, r.width * kv.Value, r.height - 4), GUIContent.none);
                GUILayout.Label($"{kv.Value:0.00}", GUILayout.Width(36));
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(4);
            GUILayout.BeginHorizontal();
            var visited = pilot.Landmarks.Where(l => l.Visited).Select(l => l.displayName).ToList();
            GUILayout.Label($"Visited: {(visited.Count > 0 ? string.Join(", ", visited) : "none")}", wrapStyle);
            if (GUILayout.Button("Reset visited", GUILayout.Width(100))) pilot.ResetVisited();
            GUILayout.EndHorizontal();

            DrawTowers();

            GUILayout.Space(4);
            GUILayout.Label($"Session: {pilot.SessionCalls} calls · {pilot.SessionInputTokens:N0} input tokens · " +
                            $"≈${pilot.SessionCostUsd:0.00000} · last latency {pilot.LastLatency * 1000:0} ms", wrapStyle);

            if (!string.IsNullOrEmpty(pilot.LastError))
                GUILayout.Label($"<color=#ff8080>{pilot.LastError}</color>", wrapStyle);
        }

        void DrawTowers()
        {
            if (towers == null) return;
            GUILayout.Space(4);
            GUILayout.BeginHorizontal();
            towers.towersActive = GUILayout.Toggle(towers.towersActive, " Towers firing");
            GUILayout.Label($"Hits: <b>{towers.HitCount}</b> · in flight: {towers.Projectiles.Count}", wrapStyle);
            if (GUILayout.Button("Reset hits", GUILayout.Width(80))) towers.ResetHits();
            GUILayout.EndHorizontal();

            towers.fireRate = Slider("Fire rate", towers.fireRate, 0.1f, 3f, "0.0", "/s");
            towers.projectileSpeed = Slider("Proj. speed", towers.projectileSpeed, 2f, 40f, "0", " m/s");
            towers.aimScatterDegrees = Slider("Scatter", towers.aimScatterDegrees, 0f, 20f, "0", "°");
        }

        float Slider(string label, float value, float min, float max, string format, string unit)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, GUILayout.Width(80));
            value = GUILayout.HorizontalSlider(value, min, max, GUILayout.ExpandWidth(true));
            GUILayout.Label(value.ToString(format) + unit, GUILayout.Width(60));
            GUILayout.EndHorizontal();
            return value;
        }

        void EnsureStyles()
        {
            if (wrapStyle != null) return;
            wrapStyle = new GUIStyle(GUI.skin.label) { wordWrap = true, richText = true };
            headerStyle = new GUIStyle(GUI.skin.label) { fontSize = 16, fontStyle = FontStyle.Bold };
            boxStyle = new GUIStyle(GUI.skin.box) { padding = new RectOffset(10, 10, 8, 10) };
        }
    }
}
