using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace JevPlayground
{
    /// <summary>
    /// IMGUI for the Skull scene: the table (Jev's stack, the bidding, your stack and hand, log, past rounds) on the
    /// left, and Jev's brain (mode, its read of your skull, the moves it weighed, API stats) on the right.
    /// Click a disc in your hand to stack it.
    /// </summary>
    public class BluffUI : MonoBehaviour
    {
        public BluffGame game;
        public BluffBrain brain;
        [Tooltip("Size of the table: discs, bids, log. Shrinks automatically if a row of discs wouldn't fit across.")]
        [Range(0.5f, 5f)] public float tableScale = 3f;
        [Tooltip("Size of Jev's brain panel.")]
        [Range(0.5f, 4f)] public float panelScale = 2f;

        const float PanelWidth = 420f;
        const float Margin = 12f;
        const float CardW = 78f, CardH = 108f, CardGap = 10f;
        const float MinTableWidth = 5 * (CardW + CardGap) + 30f; // logical width the table needs at any scale

        static readonly Color Felt = new(0.07f, 0.22f, 0.14f);
        static readonly Color CardBack = new(0.18f, 0.27f, 0.55f);
        static readonly Color HeartFace = new(0.97f, 0.95f, 0.92f);
        static readonly Color SkullFace = new(0.12f, 0.12f, 0.13f);
        static readonly Color Highlight = new(1f, 0.85f, 0.2f);
        static readonly Color JevBar = new(0.35f, 0.75f, 1f);

        bool peek, showState;
        Vector2 tableScroll, panelScroll, stateScroll;
        GUIStyle wrapStyle, headerStyle, bigStyle, boxStyle, monoStyle, cardTextStyle, cardHeartStyle;

        void OnGUI()
        {
            EnsureStyles();
            GUI.matrix = Matrix4x4.identity;
            Fill(new Rect(0, 0, Screen.width, Screen.height), Felt);

            // Jev's panel on the right, then the table fills what's left (shrunk if needed to fit the discs).
            float panelPx = (PanelWidth + Margin) * panelScale;
            float tablePx = Screen.width - panelPx - Margin * 2f;
            float ts = Mathf.Max(0.5f, Mathf.Min(tableScale, tablePx / MinTableWidth));

            Scale(ts);
            GUILayout.BeginArea(new Rect(Margin / ts, Margin / ts, tablePx / ts, (Screen.height - Margin * 2f) / ts));
            tableScroll = GUILayout.BeginScrollView(tableScroll);
            DrawTable();
            GUILayout.EndScrollView();
            GUILayout.EndArea();

            Scale(panelScale);
            GUILayout.BeginArea(new Rect((Screen.width - panelPx) / panelScale, Margin, PanelWidth, Screen.height / panelScale - Margin * 2f), boxStyle);
            panelScroll = GUILayout.BeginScrollView(panelScroll);
            DrawBrain();
            GUILayout.EndScrollView();
            GUILayout.EndArea();
            GUI.matrix = Matrix4x4.identity;
        }

        // ------------------------------------------------------------------
        // Table

        bool RoundEnded => game.CurrentPhase is BluffGame.Phase.RoundOver or BluffGame.Phase.GameOver;

        void DrawTable()
        {
            GUILayout.Label("Jev Skull", headerStyle);
            GUILayout.Label($"Game {game.GameNumber}, round {game.Round} · Games won: you <b>{game.PlayerGames}</b> – <b>{game.JevGames}</b> Jev", wrapStyle);
            GUILayout.Label($"You: {Points(game.Player.points)} · {game.Player.Discs} discs      Jev: {Points(game.Jev.points)} · {game.Jev.Discs} discs", wrapStyle);

            GUILayout.Space(10);
            GUILayout.Label($"<b>Jev's stack</b> (bottom → top) · {game.Jev.HandCount} disc{(game.Jev.HandCount == 1 ? "" : "s")} in hand", wrapStyle);
            DrawStack(game.Jev, i => RoundEnded || game.Jev.IsRevealed(i), peek);

            GUILayout.Space(12);
            DrawControls();
            GUILayout.Space(12);

            GUILayout.Label("<b>Your stack</b> (bottom → top)", wrapStyle);
            DrawStack(game.Player, _ => true, false);

            GUILayout.Space(6);
            GUILayout.Label(game.CanPlayerPlace ? "<b>Your hand</b> — click a disc to stack it" : "<b>Your hand</b>", wrapStyle);
            DrawHand();

            GUILayout.Space(12);
            GUILayout.Label("<b>This round</b>", wrapStyle);
            foreach (string line in game.Log) GUILayout.Label(line, wrapStyle);

            DrawPastRounds();
        }

        static string Points(int points) =>
            string.Concat(Enumerable.Range(0, BluffGame.PointsToWin).Select(i => i < points ? "●" : "○")) + " points";

        void DrawControls()
        {
            string bidLine = game.CurrentBid > 0
                ? $"Current bid: <b>{game.CurrentBid}</b> by {(game.CurrentBidder == Side.Player ? "you" : "Jev")} · {game.MaxBid} discs on the table"
                : $"No bids yet · {game.MaxBid} disc{(game.MaxBid == 1 ? "" : "s")} on the table";
            GUILayout.Label(bidLine, bigStyle);

            switch (game.CurrentPhase)
            {
                case BluffGame.Phase.Placing:
                    GUILayout.Label(game.Player.stack.Count == 0
                        ? "Place your first disc: click one in your hand."
                        : "<color=#80d0ff>Waiting for Jev's first disc…</color>", bigStyle);
                    break;

                case BluffGame.Phase.Stacking or BluffGame.Phase.Bidding when game.JevThinking:
                    GUILayout.Label("<color=#80d0ff>Jev is thinking…</color>", bigStyle);
                    break;

                case BluffGame.Phase.Stacking when game.ToAct == Side.Player:
                    GUILayout.Label(game.Player.HandCount > 0
                        ? "Your turn: stack a disc from your hand, or bid:"
                        : "Your hand is empty, so you must bid:", wrapStyle);
                    DrawBidButtons();
                    break;

                case BluffGame.Phase.Bidding when game.ToAct == Side.Player:
                    GUILayout.Label("Raise, or pass and make Jev flip:", wrapStyle);
                    DrawBidButtons();
                    if (GUILayout.Button($"Pass — Jev must flip {game.CurrentBid}", GUILayout.Width(220), GUILayout.Height(30)))
                        game.PlayerPass();
                    break;

                case BluffGame.Phase.Flipping:
                    GUILayout.Label($"{(game.Challenger == Side.Player ? "You are" : "Jev is")} flipping: <b>{game.Flipped}/{game.CurrentBid}</b>…", bigStyle);
                    break;

                case BluffGame.Phase.RoundOver:
                    GUILayout.Label(game.RoundWinner == Side.Player
                        ? "<color=#90ff90><b>You win the round.</b></color>"
                        : "<color=#ff9090><b>Jev wins the round.</b></color>", bigStyle);
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button("Next round", GUILayout.Width(140), GUILayout.Height(32))) game.NewRound();
                    if (GUILayout.Button("Reset match", GUILayout.Width(110), GUILayout.Height(32))) game.ResetMatch();
                    GUILayout.EndHorizontal();
                    break;

                case BluffGame.Phase.GameOver:
                    GUILayout.Label(game.GameWinner == Side.Player
                        ? "<color=#90ff90><b>You win the game!</b></color>"
                        : "<color=#ff9090><b>Jev wins the game.</b></color>", bigStyle);
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button("New game", GUILayout.Width(140), GUILayout.Height(32))) game.NewGame();
                    if (GUILayout.Button("Reset match", GUILayout.Width(110), GUILayout.Height(32))) game.ResetMatch();
                    GUILayout.EndHorizontal();
                    break;
            }
        }

        void DrawBidButtons()
        {
            if (game.MinBid > game.MaxBid) return;
            GUILayout.BeginHorizontal();
            for (int b = game.MinBid; b <= game.MaxBid; b++)
                if (GUILayout.Button(b.ToString(), GUILayout.Width(42), GUILayout.Height(34))) game.PlayerBid(b);
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        /// <summary>A stack from bottom to top; flipped discs are outlined.</summary>
        void DrawStack(Seat seat, System.Func<int, bool> faceUp, bool ghost)
        {
            GUILayout.BeginHorizontal();
            if (seat.stack.Count == 0)
            {
                Rect empty = CardRect();
                Outline(empty, new Color(1f, 1f, 1f, 0.15f), 2f);
                GUI.Label(empty, "<size=12>empty</size>", cardTextStyle);
            }
            for (int i = 0; i < seat.stack.Count; i++)
            {
                Rect r = CardRect();
                bool heart = seat.stack[i] == Disc.Heart;
                if (faceUp(i)) DrawFace(r, heart, 1f);
                else if (ghost) DrawFace(r, heart, 0.45f);
                else DrawBack(r, false);
                if (seat.IsRevealed(i) && game.CurrentPhase is BluffGame.Phase.Flipping or BluffGame.Phase.RoundOver or BluffGame.Phase.GameOver)
                    Outline(r, Highlight, 3f);
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        /// <summary>Your unplayed discs; clicking one stacks it when you're allowed to.</summary>
        void DrawHand()
        {
            var hand = new List<Disc>();
            for (int i = 0; i < game.Player.HandHearts; i++) hand.Add(Disc.Heart);
            if (game.Player.HandSkull) hand.Add(Disc.Skull);

            GUILayout.BeginHorizontal();
            if (hand.Count == 0) GUILayout.Label("(empty)", wrapStyle);
            foreach (var d in hand)
            {
                Rect r = CardRect();
                bool canClick = game.CanPlayerPlace;
                DrawFace(r, d == Disc.Heart, 1f);
                if (canClick && r.Contains(Event.current.mousePosition)) Outline(r, Highlight, 3f);
                if (canClick && GUI.Button(r, GUIContent.none, GUIStyle.none)) game.PlayerPlace(d);
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        Rect CardRect()
        {
            Rect r = GUILayoutUtility.GetRect(CardW, CardH, GUILayout.Width(CardW), GUILayout.Height(CardH));
            GUILayout.Space(CardGap);
            return r;
        }

        void DrawBack(Rect r, bool hover)
        {
            Fill(r, hover ? Color.Lerp(CardBack, Color.white, 0.25f) : CardBack);
            GUI.Label(r, "?", cardTextStyle);
        }

        void DrawFace(Rect r, bool heart, float alpha)
        {
            var old = GUI.color;
            Fill(r, heart ? HeartFace : SkullFace, alpha);
            GUI.color = new Color(1f, 1f, 1f, alpha);
            GUI.Label(r, heart ? "<color=#d91f2e>♥</color>" : "SKULL", heart ? cardHeartStyle : cardTextStyle);
            GUI.color = old;
        }

        void DrawPastRounds()
        {
            if (game.History.Count == 0) return;
            GUILayout.Space(12);
            GUILayout.Label("<b>Past rounds</b> (stacks top first — what Jev learns from)", wrapStyle);
            foreach (var r in game.History.AsEnumerable().Reverse().Take(12))
            {
                string result = r.winner == Side.Player ? "<color=#90ff90>you won</color>" : "<color=#ff9090>Jev won</color>";
                string challenge = $"{(r.challenger == Side.Player ? "you" : "Jev")} went for {r.bid}";
                GUILayout.Label($"G{r.game} R{r.round}: you [{StackText(r.playerStackTopFirst)}] · Jev [{StackText(r.jevStackTopFirst)}] · " +
                                $"{BluffGame.DescribeMoves(r.moves, true, true)} · {challenge} · {result}", wrapStyle);
            }
        }

        static string StackText(List<Disc> topFirst) =>
            string.Join(" ", topFirst.Select(d => d == Disc.Heart ? "♥" : "<b>skull</b>"));

        // ------------------------------------------------------------------
        // Jev's brain

        void DrawBrain()
        {
            GUILayout.Label("Jev's brain", headerStyle);

            Section("Decision mode");
            GUI.enabled = !game.JevThinking;
            brain.mode = (BluffBrain.Mode)GUILayout.Toolbar((int)brain.mode, new[] { "Jev decides", "Jev + odds" });
            GUILayout.Label(brain.mode == BluffBrain.Mode.JevDecides
                ? "Jev reads where your skull is, then picks its move from its read alone."
                : "Jev reads where your skull is, code works out each bid's and pass's win odds, and Jev picks its move with the odds in hand.", wrapStyle);
            brain.pick = (BluffBrain.Pick)GUILayout.Toolbar((int)brain.pick, new[] { "Top move", "Sample Jev's odds" });
            brain.historyRounds = Mathf.RoundToInt(Slider("History", brain.historyRounds, 0, 40, "0", " rnds"));
            brain.assumedRaiseRate = Slider("Raise guess", brain.assumedRaiseRate, 0f, 1f, "0%");
            GUILayout.Label($"<size=10>How often Jev expects you to raise its bids. Starts at this guess; " +
                            $"history so far: raised {brain.RaiseRaised} of {brain.RaiseFaced} times → using {brain.RaiseRate:0%}.</size>", wrapStyle);
            GUI.enabled = true;
            peek = GUILayout.Toggle(peek, " Peek at Jev's stack (testing)");

            Section(brain.DecisionLabel == null ? "Jev's read: where's your skull?" : $"Jev's read: where's your skull? · {brain.DecisionLabel}");
            if (brain.Read == null)
            {
                GUILayout.Label(brain.DecisionLabel == null ? "Jev hasn't decided anything yet." : "No read this turn.", wrapStyle);
            }
            else
            {
                GUILayout.Label($"Your stack from the top · confidence {brain.ReadConfidence:0.00}", wrapStyle);
                for (int k = 0; k < brain.Read.Length; k++)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(BluffBrain.PositionLabel(k), GUILayout.Width(70));
                    Bar(brain.Read[k], JevBar, 12f);
                    GUILayout.Label($"{brain.Read[k]:0%}", GUILayout.Width(40));
                    GUILayout.EndHorizontal();
                }
            }

            if (brain.Options.Count > 0)
            {
                Section("Moves · Jev's probability for each");
                foreach (var o in brain.Options)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(o.chosen ? $"<b>▶ {o.label}</b>" : $"   {o.label}", wrapStyle, GUILayout.Width(96));
                    Bar(o.value, o.chosen ? Highlight : JevBar, 12f);
                    GUILayout.Label($"{o.value:0%}", GUILayout.Width(40));
                    GUILayout.Label(float.IsNaN(o.odds) ? "" : $"<size=10>win {o.odds:0%}</size>", wrapStyle, GUILayout.Width(56));
                    GUILayout.EndHorizontal();
                }
                GUILayout.Label(brain.Summary, wrapStyle);
            }

            Section("Status");
            if (!brain.HasKey)
            {
                GUILayout.Label($"<color=#ff8080>No API key.</color> Set TYPESAFE_API_KEY or create {JevClient.KeyFileRelativePath}. " +
                                "Until then Jev plays the best-odds move, or stacks a heart.", wrapStyle);
                if (GUILayout.Button("Reload key")) brain.ReloadKey();
            }
            GUILayout.Label($"{brain.Calls} calls · {brain.InputTokens:N0} input tokens · ≈${brain.CostUsd:0.0000}" +
                            (brain.Calls > 0 ? $" · last {brain.LastLatency:0.00}s" : ""), wrapStyle);
            if (!string.IsNullOrEmpty(brain.LastError))
                GUILayout.Label($"<color=#ff8080>{brain.LastError}</color>", wrapStyle);

            showState = GUILayout.Toggle(showState, " Show the state Jev saw last");
            if (showState)
            {
                stateScroll = GUILayout.BeginScrollView(stateScroll, GUILayout.Height(320));
                GUILayout.Label(brain.LastState ?? "(nothing sent yet)", monoStyle);
                GUILayout.EndScrollView();
            }
        }

        // ------------------------------------------------------------------
        // Drawing helpers

        static void Scale(float s) => GUI.matrix = Matrix4x4.Scale(new Vector3(s, s, 1f));

        void Section(string title)
        {
            GUILayout.Space(10);
            GUILayout.Label($"<b>{title}</b>", wrapStyle);
        }

        float Slider(string label, float value, float min, float max, string format, string unit = "")
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, GUILayout.Width(70));
            value = GUILayout.HorizontalSlider(value, min, max, GUILayout.ExpandWidth(true));
            GUILayout.Label(value.ToString(format) + unit, GUILayout.Width(60));
            GUILayout.EndHorizontal();
            return value;
        }

        static void Bar(float value, Color color, float height)
        {
            Rect r = GUILayoutUtility.GetRect(100, height, GUILayout.ExpandWidth(true), GUILayout.Height(height));
            r.y += 2f;
            Fill(r, new Color(1f, 1f, 1f, 0.08f));
            Fill(new Rect(r.x, r.y, r.width * Mathf.Clamp01(value), r.height), color);
        }

        static void Fill(Rect r, Color c, float alpha = 1f)
        {
            if (Event.current.type != EventType.Repaint) return;
            var old = GUI.color;
            GUI.color = new Color(c.r, c.g, c.b, c.a * alpha);
            GUI.DrawTexture(r, Texture2D.whiteTexture);
            GUI.color = old;
        }

        static void Outline(Rect r, Color c, float t)
        {
            Fill(new Rect(r.x - t, r.y - t, r.width + 2 * t, t), c);
            Fill(new Rect(r.x - t, r.yMax, r.width + 2 * t, t), c);
            Fill(new Rect(r.x - t, r.y, t, r.height), c);
            Fill(new Rect(r.xMax, r.y, t, r.height), c);
        }

        void EnsureStyles()
        {
            if (wrapStyle != null) return;
            wrapStyle = new GUIStyle(GUI.skin.label) { wordWrap = true, richText = true };
            headerStyle = new GUIStyle(GUI.skin.label) { fontSize = 18, fontStyle = FontStyle.Bold };
            bigStyle = new GUIStyle(wrapStyle) { fontSize = 16 };
            boxStyle = new GUIStyle(GUI.skin.box) { padding = new RectOffset(10, 10, 8, 10) };
            monoStyle = new GUIStyle(GUI.skin.label) { wordWrap = false, fontSize = 11 };
            cardTextStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter, fontSize = 16, fontStyle = FontStyle.Bold, richText = true,
                normal = { textColor = Color.white },
            };
            cardHeartStyle = new GUIStyle(cardTextStyle) { fontSize = 48 };
        }
    }
}
