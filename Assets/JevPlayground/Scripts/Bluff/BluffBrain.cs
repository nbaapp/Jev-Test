using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Random = UnityEngine.Random;

namespace JevPlayground
{
    /// <summary>
    /// Jev's side of Skull. Each turn (after the first disc), Jev first reads the player: one Choice for where their
    /// skull is (not in their stack, or k-th from the top), from this round's moves and the player's revealed history.
    /// Code turns that read into each bid's and pass's chance to win. Then a second Choice has Jev pick its move
    /// itself: stack a heart, stack its skull, bid, or pass. In "Jev + odds" mode that request also carries the odds.
    /// If a request fails, Jev falls back to the best-odds move, or to stacking a heart.
    /// </summary>
    public class BluffBrain : MonoBehaviour
    {
        public enum Mode { JevDecides, JevDecidesWithOdds }
        public enum Pick { MostLikely, Sample }

        const string ReadId = "player_skull";
        const string ActionId = "action";
        const string NotInStack = "not_in_stack";

        [Header("Decision")]
        public Mode mode = Mode.JevDecidesWithOdds;
        [Tooltip("Take Jev's top move, or draw from its probabilities.")]
        public Pick pick = Pick.MostLikely;
        [Tooltip("How many past rounds (most recent) are sent to Jev in full. The summary always covers every round.")]
        [Range(0, 40)] public int historyRounds = 20;
        [Tooltip("Starting guess for how often the player raises when facing a bid. The player's history takes over as rounds are played.")]
        [Range(0f, 1f)] public float assumedRaiseRate = 0.3f;

        /// <summary>How many times of history <see cref="assumedRaiseRate"/> is worth.</summary>
        const float RaisePriorWeight = 4f;

        [Header("API")]
        public string model = "jev-latest";
        [Tooltip("USD per million input tokens (output tokens are free). See docs.typesafe.ai/models.")]
        public float usdPerMillionInputTokens = 0.042f;

        /// <summary>One move Jev considered: Jev's probability for it, and its calculated chance to win (NaN for stacking).</summary>
        public struct Considered
        {
            public string label;
            public float value;
            public bool chosen;
            public float odds;
        }

        // ---- Last decision, for the UI ----
        public string DecisionLabel { get; private set; }
        /// <summary>Jev's read of the player's skull: [0] not in their stack, [k] k-th from the top. Null if not asked.</summary>
        public float[] Read { get; private set; }
        public float ReadConfidence { get; private set; }
        public List<Considered> Options { get; } = new();
        public string Summary { get; private set; }
        public string LastState { get; private set; }
        /// <summary>Estimated chance the player raises when facing a bid (history + starting guess).</summary>
        public float RaiseRate { get; private set; }
        public int RaiseFaced { get; private set; }
        public int RaiseRaised { get; private set; }

        public int Calls { get; private set; }
        public long InputTokens { get; private set; }
        public float LastLatency { get; private set; }
        public float CostUsd => InputTokens * usdPerMillionInputTokens / 1_000_000f;
        public string LastError { get; private set; }
        public bool HasKey => client != null && client.HasKey;

        JevClient client;

        void Awake()
        {
            client = new JevClient(model, 10);
            if (!Enum.IsDefined(typeof(Mode), mode)) mode = Mode.JevDecidesWithOdds; // scenes saved with the old three modes
        }

        public void ReloadKey() => client.ReloadKey();

        // ------------------------------------------------------------------
        // Deciding

        /// <summary>Picks one of <paramref name="moves"/> for Jev. Always calls <paramref name="done"/>.</summary>
        public IEnumerator Decide(BluffGame g, List<Move> moves, Action<Move> done)
        {
            LastError = null;
            LastState = null;
            Read = null;
            Options.Clear();
            bool firstDisc = g.CurrentPhase == BluffGame.Phase.Placing;
            DecisionLabel = firstDisc ? $"Round {g.Round}, first disc"
                : g.CurrentBid > 0 ? $"Round {g.Round}, facing a bid of {g.CurrentBid}"
                : $"Round {g.Round}, stacking";
            UpdateRaiseRate(g.History);

            if (moves.Count == 1)
            {
                Options.Add(new Considered { label = MoveLabel(moves[0]), value = 1f, chosen = true, odds = float.NaN });
                Summary = "Only one legal move.";
                done(moves[0]);
                yield break;
            }

            var state = BuildState(g, firstDisc);
            int playerStack = g.Player.stack.Count;

            // 1. Where is the player's skull? (Not asked for the first disc: both are placed at once.)
            if (!firstDisc && playerStack > 0)
            {
                JObject answers = null;
                yield return Ask(state, new JObject { [ReadId] = ReadQuestion(playerStack) }, a => answers = a);
                Read = ParseRead(answers?[ReadId], playerStack);
            }
            float[] belief = Read ?? Uniform(playerStack);

            // 2. Each bid's and pass's chance to win, under that read.
            var jevTop = g.Jev.TopFirst;
            float[] odds = moves.Select(m => m.kind == MoveKind.Place ? float.NaN : WinChance(g, m, jevTop, belief)).ToArray();
            int bestOdds = BestOdds(odds);

            // 3. Jev picks the move.
            var actionState = (JObject)state.DeepClone();
            if (!firstDisc) actionState["your_read_of_player"] = DescribeRead(belief, Read == null);
            bool withOdds = mode == Mode.JevDecidesWithOdds && bestOdds >= 0;
            if (withOdds) actionState["move_odds"] = DescribeOdds(moves, odds);

            JObject actionAnswers = null;
            yield return Ask(actionState, ActionQuestions(g, moves, withOdds ? odds : null, firstDisc), a => actionAnswers = a);
            var probs = ParseProbabilities(actionAnswers?[ActionId]);

            int chosen;
            float[] weights;
            if (probs == null)
            {
                chosen = bestOdds >= 0 ? bestOdds : Math.Max(0, moves.FindIndex(m => m.kind == MoveKind.Place && m.disc == Disc.Heart));
                weights = new float[moves.Count];
                Summary = $"Jev's move request failed, so it took {MoveLabel(moves[chosen])}.";
            }
            else
            {
                weights = moves.Select(m => probs.TryGetValue(MoveId(m), out float p) ? p : 0f).ToArray();
                chosen = pick == Pick.MostLikely ? ArgMax(weights) : SampleIndex(weights);
                Summary = (Read != null ? ReadSummary(belief) + " " : "") +
                          $"Jev picks {MoveLabel(moves[chosen])} ({weights[chosen]:0%})." +
                          (bestOdds >= 0 ? $" Best odds: {MoveLabel(moves[bestOdds])} ({odds[bestOdds]:0%} to win)." : "");
            }

            for (int i = 0; i < moves.Count; i++)
                Options.Add(new Considered { label = MoveLabel(moves[i]), value = weights[i], chosen = i == chosen, odds = odds[i] });
            done(moves[chosen]);
        }

        /// <summary>
        /// Chance Jev wins the round with a bid or pass, under its read of the player's skull.
        /// Pass: the player must make the current bid. Bid b: the player raises to b+1 at <see cref="RaiseRate"/>
        /// (Jev then passes and they must make b+1), otherwise passes and Jev must make b.
        /// </summary>
        float WinChance(BluffGame g, Move m, List<Disc> jevTop, float[] read)
        {
            if (m.kind == MoveKind.Pass) return 1f - BluffMath.PlayerMakes(g.CurrentBid, jevTop, read);
            float jevMakes = BluffMath.JevMakes(m.bid, jevTop, read);
            if (m.bid >= g.MaxBid) return jevMakes; // nobody can raise past every disc on the table
            float playerFails = 1f - BluffMath.PlayerMakes(m.bid + 1, jevTop, read);
            return (1f - RaiseRate) * jevMakes + RaiseRate * playerFails;
        }

        /// <summary>From revealed history: each time the player faced a bid they could raise, did they? Blended with the starting guess.</summary>
        void UpdateRaiseRate(List<RoundRecord> history)
        {
            int faced = 0, raised = 0;
            foreach (var r in history)
            {
                int bid = 0;
                foreach (var m in r.moves)
                {
                    if (m.by == Side.Player && bid > 0 && bid < r.TotalStacked)
                    {
                        faced++;
                        if (m.kind == MoveKind.Bid) raised++;
                    }
                    if (m.kind == MoveKind.Bid) bid = m.bid;
                }
            }
            RaiseFaced = faced;
            RaiseRaised = raised;
            RaiseRate = (raised + assumedRaiseRate * RaisePriorWeight) / (faced + RaisePriorWeight);
        }

        static float[] Uniform(int playerStack)
        {
            var u = new float[playerStack + 1];
            for (int i = 0; i < u.Length; i++) u[i] = 1f / u.Length;
            return u;
        }

        static int BestOdds(float[] odds)
        {
            int best = -1;
            for (int i = 0; i < odds.Length; i++)
                if (!float.IsNaN(odds[i]) && (best < 0 || odds[i] > odds[best])) best = i;
            return best;
        }

        static string MoveId(Move m) => m.kind switch
        {
            MoveKind.Place => m.disc == Disc.Heart ? "stack_heart" : "stack_skull",
            MoveKind.Bid => $"bid_{m.bid}",
            _ => "pass",
        };

        public static string MoveLabel(Move m) => m.kind switch
        {
            MoveKind.Place => m.disc == Disc.Heart ? "Stack ♥" : "Stack skull",
            MoveKind.Bid => $"Bid {m.bid}",
            _ => "Pass",
        };

        static string PositionId(int k) => k == 0 ? NotInStack : $"from_top_{k}";
        public static string PositionLabel(int k) => k == 0 ? "No skull" : k == 1 ? "Top" : $"{k}{(k == 2 ? "nd" : k == 3 ? "rd" : "th")}";

        static string ReadSummary(float[] read)
        {
            int likely = ArgMax(read);
            return likely == 0
                ? $"Reads your stack as skull-free ({read[0]:0%})."
                : $"Reads your skull as {(likely == 1 ? "on top" : $"{PositionLabel(likely)} from the top")} ({read[likely]:0%}).";
        }

        // ------------------------------------------------------------------
        // Requests

        IEnumerator Ask(JObject state, JObject questions, Action<JObject> done)
        {
            string stateJson = state.ToString(Formatting.Indented);
            LastState = LastState == null ? stateJson : LastState + "\n\n--- second request ---\n" + stateJson;

            const int maxRetries = 1;
            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                JevClient.Result r = default;
                yield return client.Evaluate(state, questions, res => r = res);
                Calls++;
                InputTokens += r.inputTokens;
                LastLatency = r.latencySeconds;

                if (r.ok)
                {
                    done(r.answers);
                    yield break;
                }
                LastError = r.error;
                if (r.status == 401 || !client.HasKey) break;
                if (attempt < maxRetries) yield return new WaitForSeconds(0.5f);
            }
            done(null);
        }

        float[] ParseRead(JToken answer, int playerStack)
        {
            var probs = ParseProbabilities(answer);
            if (probs == null) return null;
            var read = new float[playerStack + 1];
            for (int k = 0; k < read.Length; k++)
                read[k] = probs.TryGetValue(PositionId(k), out float p) ? p : 0f;
            float total = read.Sum();
            if (total <= 0f) return null;
            for (int k = 0; k < read.Length; k++) read[k] /= total;
            ReadConfidence = answer["confidence"]?.Value<float>() ?? 0f;
            return read;
        }

        static Dictionary<string, float> ParseProbabilities(JToken answer)
        {
            if (answer?["probabilities"] is not JObject probs || !probs.HasValues) return null;
            return probs.Properties().ToDictionary(p => p.Name, p => p.Value.Value<float>());
        }

        static int ArgMax(IReadOnlyList<float> values)
        {
            int best = 0;
            for (int i = 1; i < values.Count; i++)
                if (values[i] > values[best]) best = i;
            return best;
        }

        static int SampleIndex(IReadOnlyList<float> weights)
        {
            float total = weights.Sum();
            if (total <= 0f) return ArgMax(weights);
            float r = Random.value * total;
            for (int i = 0; i < weights.Count; i++)
            {
                r -= weights[i];
                if (r <= 0f) return i;
            }
            return weights.Count - 1;
        }

        // ------------------------------------------------------------------
        // What Jev knows

        static readonly string Rules =
            $"Two players: you (Jev) and the player. Each starts with {BluffGame.StartHearts + 1} discs: {BluffGame.StartHearts} hearts and 1 skull. " +
            "Each round, both players first place one disc face down to start their own stack. Then, beginning with the round's first player, " +
            "players take turns either adding one more disc from their hand to the top of their stack, or bidding: how many discs they claim " +
            "they can flip over without revealing a skull, at most the number of discs in both stacks. Once anyone has bid, no more discs are " +
            "stacked: players take turns raising the bid or passing. When a player passes, the last bidder is the challenger: they flip their own " +
            "stack first, from the top, then the opponent's stack from the top, until they have flipped as many discs as they bid. " +
            $"If every flipped disc is a heart, the challenger scores a point; {BluffGame.PointsToWin} points win the game. If they flip a skull " +
            "(even their own), the challenger loses one of their discs at random, for good, and the opponent doesn't see which. " +
            "A player who loses all their discs loses the game. The challenger starts the next round. After every round, both stacks are revealed.";

        const string Context =
            "You are Jev, playing the bluffing game Skull against a human player (rules in `game_rules`). " +
            "You know your own discs and stack (`your_discs`). The player's stack is face down: you only know how many discs are in it. " +
            "Their stacking and bidding are your clues. `player_history` shows every earlier round with both stacks revealed afterwards: " +
            "use it to learn this player's habits, such as when they stack their skull and whether they bid with it in their stack.";

        JObject BuildState(BluffGame g, bool firstDisc)
        {
            var jev = g.Jev;
            var player = g.Player;

            var round = new JObject
            {
                ["game"] = g.GameNumber,
                ["round"] = g.Round,
                ["first_player"] = g.Starter == Side.Player ? "player" : "you",
                ["moves_so_far"] = firstDisc
                    ? "None yet: both players are placing their first disc face down at the same time."
                    : BluffGame.DescribeMoves(g.Moves, false, true),
            };
            if (!firstDisc) round["max_possible_bid"] = g.MaxBid;
            if (g.CurrentBid > 0)
            {
                round["current_bid"] = g.CurrentBid;
                round["current_bid_by"] = g.CurrentBidder == Side.Player ? "player" : "you";
            }

            var playerDiscs = new JObject
            {
                ["discs_owned"] = player.Discs,
                ["still_has_skull"] = player.lostAnyDisc ? "unknown: they have lost a disc, which may have been their skull" : "yes",
            };
            if (!firstDisc)
            {
                playerDiscs["stack_size"] = player.stack.Count;
                playerDiscs["discs_in_hand"] = player.HandCount;
            }

            return new JObject
            {
                ["game_rules"] = Rules,
                ["your_discs"] = new JObject
                {
                    ["hearts_owned"] = jev.hearts,
                    ["skull_owned"] = jev.hasSkull,
                    ["your_stack_top_first"] = new JArray(jev.TopFirst.Select(d => BluffGame.Name(d)).ToArray()),
                    ["in_hand"] = new JObject { ["hearts"] = jev.HandHearts, ["skull"] = jev.HandSkull },
                },
                ["player_discs"] = playerDiscs,
                ["this_round"] = round,
                ["score"] = new JObject
                {
                    ["player_points"] = player.points,
                    ["your_points"] = jev.points,
                    ["points_to_win"] = BluffGame.PointsToWin,
                    ["games_won"] = new JObject { ["player"] = g.PlayerGames, ["you"] = g.JevGames },
                },
                ["player_history"] = BuildHistory(g.History),
            };
        }

        JToken BuildHistory(List<RoundRecord> history)
        {
            if (history.Count == 0) return "No rounds played yet, so you know nothing about this player's habits.";

            int bids = 0, bidsWithSkull = 0, skullRounds = 0, skullFirst = 0;
            foreach (var r in history)
            {
                bool skullStacked = r.playerStackTopFirst.Contains(Disc.Skull);
                if (skullStacked) skullRounds++;
                if (r.playerStackTopFirst.Count > 0 && r.playerStackTopFirst[^1] == Disc.Skull) skullFirst++;
                if (r.moves.Any(m => m.by == Side.Player && m.kind == MoveKind.Bid))
                {
                    bids++;
                    if (skullStacked) bidsWithSkull++;
                }
            }

            var past = new JArray();
            foreach (var r in history.Skip(Math.Max(0, history.Count - historyRounds)))
            {
                string challenger = r.challenger == Side.Player ? "Player" : "Jev";
                string result = r.made
                    ? $"{challenger} challenged for {r.bid} and made it."
                    : $"{challenger} challenged for {r.bid} and flipped {(r.hitOwnSkull ? "their own" : r.challenger == Side.Player ? "Jev's" : "the player's")} skull.";
                past.Add(new JObject
                {
                    ["game"] = r.game,
                    ["round"] = r.round,
                    ["player_stack_top_first"] = new JArray(r.playerStackTopFirst.Select(d => BluffGame.Name(d)).ToArray()),
                    ["jev_stack_top_first"] = new JArray(r.jevStackTopFirst.Select(d => BluffGame.Name(d)).ToArray()),
                    ["moves"] = BluffGame.DescribeMoves(r.moves, true, true),
                    ["result"] = result + $" {(r.winner == Side.Player ? "Player" : "Jev")} won the round.",
                });
            }

            return new JObject
            {
                ["description"] = "Earlier rounds, with both stacks revealed afterwards (stacks listed top first).",
                ["summary"] = new JObject
                {
                    ["rounds_played"] = history.Count,
                    ["rounds_player_stacked_their_skull"] = skullRounds,
                    ["rounds_player_placed_their_skull_first"] = skullFirst,
                    ["rounds_player_bid"] = bids,
                    ["rounds_player_bid_with_their_skull_in_their_stack"] = bidsWithSkull,
                    ["times_player_faced_a_bid"] = RaiseFaced,
                    ["times_they_raised_it"] = RaiseRaised,
                },
                ["recent_rounds"] = past,
            };
        }

        static JObject DescribeRead(float[] read, bool isGuess)
        {
            var probs = new JObject();
            for (int k = 0; k < read.Length; k++) probs[PositionId(k)] = Math.Round(read[k], 2);
            return new JObject
            {
                ["description"] = isGuess
                    ? "Your read was unavailable, so every position is treated as equally likely."
                    : "Your own read of where the player's skull is, from their moves and history.",
                ["skull_position_probabilities"] = probs,
            };
        }

        string OddsExplanation =>
            "Each bid's and pass's `win_chance` is the chance you win this round with it, given `your_read_of_player` and your own stack. " +
            $"It assumes that after your bid the player raises by one {RaiseRate:0%} of the time (estimated from `player_history`), after which " +
            "you pass and they must make it; otherwise they pass and you must make your bid. Stacking a disc has no number: it keeps the round going.";

        JObject DescribeOdds(List<Move> moves, float[] odds)
        {
            var byMove = new JObject();
            for (int i = 0; i < moves.Count; i++)
                if (!float.IsNaN(odds[i])) byMove[MoveLabel(moves[i])] = Math.Round(odds[i], 2);
            return new JObject
            {
                ["description"] = OddsExplanation,
                ["player_raise_rate"] = Math.Round(RaiseRate, 2),
                ["win_chance"] = byMove,
            };
        }

        static JObject ReadQuestion(int playerStack)
        {
            var criteria = new JObject
            {
                [NotInStack] = "Their skull is not in their stack: it is still in their hand, or they have lost it.",
            };
            for (int k = 1; k <= playerStack; k++)
            {
                criteria[PositionId(k)] = k == 1
                    ? "Their skull is the top disc of their stack (the most recent one they placed)."
                    : $"Their skull is disc {k} from the top of their {playerStack}-disc stack" + (k == playerStack ? " (the bottom one, placed first)." : ".");
            }
            return new JObject
            {
                ["type"] = "choice",
                ["instructions"] = new JObject
                {
                    ["context"] = Context,
                    ["question"] = "Given this round's moves and the player's habits in `player_history`, where is the player's skull right now?",
                },
                ["criteria"] = criteria,
            };
        }

        JObject ActionQuestions(BluffGame g, List<Move> moves, float[] odds, bool firstDisc)
        {
            var jevTop = g.Jev.TopFirst;
            int playerStack = g.Player.stack.Count;
            int skullDepth = jevTop.IndexOf(Disc.Skull) + 1; // 0 = not in Jev's stack

            var criteria = new JObject();
            for (int i = 0; i < moves.Count; i++)
            {
                var m = moves[i];
                string text;
                switch (m.kind)
                {
                    case MoveKind.Place when m.disc == Disc.Heart:
                        text = firstDisc
                            ? "Start your stack with a heart."
                            : $"Stack a heart. Your stack becomes {jevTop.Count + 1} discs with a heart on top.";
                        break;
                    case MoveKind.Place:
                        text = firstDisc
                            ? "Start your stack with your skull. It sits at the bottom: you can still challenge safely while your bid stays below your stack size."
                            : "Stack your skull on top. A challenger who reaches your stack flips it first and fails, but any challenge you make yourself would flip it first too.";
                        break;
                    case MoveKind.Pass:
                    {
                        int fromJev = g.CurrentBid - playerStack;
                        text = $"Pass. The player must flip {g.CurrentBid}: their own {playerStack} disc{(playerStack == 1 ? "" : "s")} first";
                        text += fromJev > 0
                            ? $", then your top {fromJev}, which {(skullDepth > 0 && skullDepth <= fromJev ? "include your skull" : "are all hearts")}."
                            : ", so they never reach your stack.";
                        break;
                    }
                    default:
                    {
                        int own = Math.Min(m.bid, jevTop.Count);
                        int fromPlayer = m.bid - jevTop.Count;
                        text = $"Bid {m.bid}. If the player passes, you flip your top {own}" +
                               (skullDepth > 0 && skullDepth <= own ? " (including your own skull, so you would fail)" : " (all hearts)") +
                               (fromPlayer > 0 ? $", then the top {fromPlayer} of the player's {playerStack} discs." : ".");
                        break;
                    }
                }
                if (odds != null && !float.IsNaN(odds[i])) text += $" Calculated chance you win: {odds[i]:0%}.";
                criteria[MoveId(m)] = text;
            }

            string context = Context;
            if (!firstDisc)
            {
                context += " `your_read_of_player` is your estimate of where their skull is. " +
                           "Passing makes the player prove their bid: they flip their own stack first, then yours from the top, so your skull can catch them. " +
                           "Bidding puts that burden on you if the player passes: you flip your own stack first, then theirs. " +
                           "A bid can also be a trap: with your skull near the top of your stack, a bid can tempt the player to raise and then flip into it. " +
                           "Stacking instead of bidding keeps the round going and adds a disc the player can't see.";
            }
            if (odds != null) context += " `move_odds` gives the calculated chance to win for bids and passes. " + OddsExplanation +
                                         " Weigh those odds with what you know about this player to pick your move.";

            return new JObject
            {
                [ActionId] = new JObject
                {
                    ["type"] = "choice",
                    ["instructions"] = new JObject
                    {
                        ["context"] = context,
                        ["question"] = firstDisc
                            ? "Which disc do you place first?"
                            : "Which move gives you the best chance of winning this round, and the game?",
                    },
                    ["criteria"] = criteria,
                },
            };
        }
    }
}
