using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace JevPlayground
{
    /// <summary>
    /// Advances a GridWorld one tick at a time. Every tile is its own request: Jev sees only the
    /// shared world rules, that tile's own state and its eight neighbors' states, and answers one
    /// Choice — "which tile type should you become next tick?", with every tile type as an option.
    /// All tiles read the same snapshot and the new states are applied together, like Life.
    /// Identical neighborhoods are cached, so repeated situations cost nothing.
    /// </summary>
    public class GridBrain : MonoBehaviour
    {
        public enum Pick { MostLikely, Sample }

        const string QuestionId = "next_state";

        [Header("References")]
        public GridWorld world;

        [Header("Rule")]
        [TextArea(3, 10)] public string worldRules =
            "Fire spreads into neighboring Forest, Farm and Town tiles. A Fire tile burns out into Ash on the next tick. " +
            "Water never burns, and Fire next to Water goes out. " +
            "Ash slowly recovers into Plains, and Plains surrounded by Forest slowly grow into Forest. " +
            "Plains next to a Town may be turned into Farm. A Town with Farms around it slowly spreads into neighboring Plains. " +
            "People occasionally appear next to Towns and Farms, and wander around. Monsters occasionally appear deep in Forests and wander toward People. " +
            "A Person next to a Monster may be killed, leaving Plains, but several People together can defeat a Monster.";
        [Tooltip("MostLikely: take Jev's top choice (deterministic, can settle). Sample: draw from Jev's probabilities, so slow or occasional rules actually happen sometimes.")]
        public Pick pick = Pick.Sample;
        [Tooltip("Tell each tile the tick number (enables time-based rules, but defeats the cache since every tick's state differs).")]
        public bool tellCellsGeneration;

        [Header("Running")]
        [Min(1)] public int generationsPerRun = 20;
        [Min(0f)] public float secondsBetweenGenerations = 0.3f;
        [Tooltip("End a run early when a tick changes nothing (MostLikely only; sampling never settles for sure).")]
        public bool stopWhenStable = true;

        [Header("API")]
        public string model = "jev-latest";
        [Range(1, 32)] public int maxConcurrentRequests = 8;
        [Range(0, 5)] public int maxRetries = 2;
        public bool useCache = true;
        [Tooltip("USD per million input tokens (output tokens are free). See docs.typesafe.ai/models.")]
        public float usdPerMillionInputTokens = 0.042f;

        // ---- Observable state for the UI ----
        public bool Busy { get; private set; }
        public bool Running { get; private set; }
        public int RunGenerationsLeft { get; private set; }
        public int GenerationDone { get; private set; }
        public int GenerationTotal { get; private set; }
        public int GenerationCacheHits { get; private set; }
        public int GenerationFailures { get; private set; }
        public int LastChanged { get; private set; } = -1;
        public float LastGenerationSeconds { get; private set; }
        public int SessionCalls { get; private set; }
        public long SessionInputTokens { get; private set; }
        public int SessionCacheHits { get; private set; }
        public float SessionCostUsd => SessionInputTokens * usdPerMillionInputTokens / 1_000_000f;
        public string Status { get; private set; } = "Idle";
        public string LastError { get; private set; }
        public bool HasKey => client != null && client.HasKey;

        /// <summary>Jev's answer for one tile: the probability of each tile type, and how concentrated they are.</summary>
        class Answer
        {
            public List<KeyValuePair<string, float>> probabilities; // highest first
            public float confidence;
        }

        JevClient client;
        readonly Dictionary<string, Answer> cache = new();
        const int MaxCacheEntries = 50_000;
        float nextStepTime;
        bool cancel;
        float backoffUntil;
        int inFlight;

        // Per-tick buffers
        JObject[] genStates;
        string[] genKeys;
        Answer[] genAnswers;

        void Awake() => client = new JevClient(model, 10);

        public void ReloadKey() => client.ReloadKey();
        public void ClearCache() => cache.Clear();

        // ------------------------------------------------------------------
        // Control

        public void Step()
        {
            if (Busy) return;
            StartCoroutine(JevGeneration());
        }

        public void Run()
        {
            Running = true;
            RunGenerationsLeft = generationsPerRun;
            nextStepTime = Time.time;
        }

        public void Pause()
        {
            Running = false;
            Status = "Paused.";
        }

        /// <summary>Abandons the tick in flight; the grid is left as it was.</summary>
        public void Cancel()
        {
            Running = false;
            if (Busy) cancel = true;
        }

        void Update()
        {
            if (!Running || Busy || Time.time < nextStepTime) return;
            if (RunGenerationsLeft <= 0)
            {
                Running = false;
                Status = $"Run finished ({generationsPerRun} ticks).";
                return;
            }
            RunGenerationsLeft--;
            Step();
        }

        void Finish(int changed, float seconds)
        {
            LastChanged = changed;
            LastGenerationSeconds = seconds;
            nextStepTime = Time.time + secondsBetweenGenerations;
            Status = $"Tick {world.Generation}: {changed} tile{(changed == 1 ? "" : "s")} changed.";

            if (Running && stopWhenStable && pick == Pick.MostLikely && changed == 0)
            {
                Running = false;
                Status = $"Stable at tick {world.Generation} — nothing changed.";
            }
        }

        // ------------------------------------------------------------------
        // One Jev tick

        IEnumerator JevGeneration()
        {
            if (!HasKey)
            {
                LastError = $"No API key. Set TYPESAFE_API_KEY or create {JevClient.KeyFileRelativePath}.";
                Running = false;
                yield break;
            }
            if (world.tileTypes.Count < 2)
            {
                LastError = "Define at least two tile types on the GridWorld.";
                Running = false;
                yield break;
            }

            Busy = true;
            cancel = false;
            LastError = null;
            float start = Time.realtimeSinceStartup;

            var snapshot = world.CopyCells();
            int n = snapshot.Length;
            genStates = new JObject[n];
            genKeys = new string[n];
            genAnswers = new Answer[n];
            if (cache.Count > MaxCacheEntries) cache.Clear();

            // The tile types are the choice's options, so they're part of what a cached answer depends on.
            var questions = BuildQuestions();
            string questionsKey = questions.ToString(Formatting.None);

            var queue = new Queue<int>();
            GenerationCacheHits = 0;
            for (int i = 0; i < n; i++)
            {
                genStates[i] = BuildCellState(snapshot, i);
                string stateJson = genStates[i].ToString(Formatting.None);
                genKeys[i] = stateJson + "\n" + questionsKey;
                world.SetLastState(i, genStates[i].ToString(Formatting.Indented));

                if (useCache && cache.TryGetValue(genKeys[i], out var cached))
                {
                    genAnswers[i] = cached;
                    GenerationCacheHits++;
                }
                else
                {
                    queue.Enqueue(i);
                    world.MarkPending(i, true);
                }
            }
            SessionCacheHits += GenerationCacheHits;
            GenerationTotal = n;
            GenerationDone = n - queue.Count;
            GenerationFailures = 0;

            inFlight = 0;
            while ((queue.Count > 0 && !cancel) || inFlight > 0)
            {
                while (!cancel && inFlight < maxConcurrentRequests && queue.Count > 0 && Time.time >= backoffUntil)
                {
                    inFlight++;
                    StartCoroutine(AskCell(queue.Dequeue(), questions));
                }
                Status = $"Tick {world.Generation + 1}: asking Jev… {GenerationDone}/{GenerationTotal}";
                yield return null;
            }

            if (cancel)
            {
                for (int i = 0; i < n; i++) world.MarkPending(i, false);
                Busy = false;
                Status = "Tick cancelled; grid unchanged.";
                yield break;
            }

            var next = new string[n];
            var confidence = new float[n];
            var answerText = new string[n];
            var failed = new bool[n];
            for (int i = 0; i < n; i++)
            {
                var a = genAnswers[i];
                if (a == null)
                {
                    next[i] = snapshot[i]; // no answer: keep the current state
                    confidence[i] = float.NaN;
                    failed[i] = true;
                    continue;
                }
                next[i] = pick == Pick.MostLikely ? a.probabilities[0].Key : SampleFrom(a.probabilities);
                confidence[i] = a.confidence;
                answerText[i] = string.Join(", ", a.probabilities.Where(kv => kv.Value >= 0.01f).Select(kv => $"{kv.Key} {kv.Value:0.00}"));
            }

            int changed = world.ApplyGeneration(next, confidence, answerText, failed);
            Busy = false;
            Finish(changed, Time.realtimeSinceStartup - start);
            if (GenerationFailures > 0) Status += $" {GenerationFailures} tile(s) got no answer and kept their state.";
        }

        static string SampleFrom(List<KeyValuePair<string, float>> probabilities)
        {
            float total = probabilities.Sum(kv => kv.Value);
            float r = Random.value * total;
            foreach (var kv in probabilities)
            {
                r -= kv.Value;
                if (r <= 0f) return kv.Key;
            }
            return probabilities[0].Key;
        }

        IEnumerator AskCell(int i, JObject questions)
        {
            for (int attempt = 0; attempt <= maxRetries && !cancel; attempt++)
            {
                JevClient.Result r = default;
                yield return client.Evaluate(genStates[i], questions, res => r = res);
                SessionCalls++;
                SessionInputTokens += r.inputTokens;

                if (r.ok && ParseAnswer(r.answers[QuestionId]) is Answer a)
                {
                    genAnswers[i] = a;
                    cache[genKeys[i]] = a;
                    break;
                }

                LastError = r.error ?? "Response had no next_state probabilities.";
                if (r.status == 401) { cancel = true; Running = false; LastError = "API key rejected (401)."; break; }
                if (r.status == 429 || r.status == 529) backoffUntil = Time.time + 1.5f * (attempt + 1);
                if (attempt < maxRetries) yield return new WaitForSeconds(0.5f * (attempt + 1));
            }

            if (genAnswers[i] == null) GenerationFailures++;
            world.MarkPending(i, false);
            GenerationDone++;
            inFlight--;
        }

        static Answer ParseAnswer(JToken answer)
        {
            if (answer?["probabilities"] is not JObject probs || !probs.HasValues) return null;
            var list = probs.Properties().Select(p => new KeyValuePair<string, float>(p.Name, p.Value.Value<float>())).ToList();
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            return new Answer { probabilities = list, confidence = answer["confidence"]?.Value<float>() ?? 0f };
        }

        // ------------------------------------------------------------------
        // What a tile knows

        /// <summary>
        /// Everything one tile is told: the world rules, its own state, and its eight neighbors'
        /// states (with a tally, so Jev doesn't have to count). Nothing about its position or the
        /// rest of the grid, so tiles with the same neighborhood share a cached answer.
        /// </summary>
        public JObject BuildCellState(string[] cells, int i)
        {
            var neighbors = new JObject();
            foreach (var (name, dc, dr) in GridWorld.Neighborhood)
            {
                int j = world.Neighbor(i, dc, dr);
                neighbors[name] = j < 0 ? GridWorld.Outside : cells[j];
            }

            var counts = new JObject();
            foreach (var kv in world.NeighborCounts(cells, i)) counts[kv.Key] = kv.Value;

            var state = new JObject { ["world_rules"] = worldRules };
            if (tellCellsGeneration) state["tick"] = world.Generation;
            state["you"] = new JObject { ["current_state"] = cells[i] };
            state["neighbors"] = neighbors;
            state["neighbor_counts"] = counts;
            return state;
        }

        JObject BuildQuestions()
        {
            const string context =
                "You are one tile in a grid-shaped world that evolves like a cellular automaton. Every tile is in exactly one state: " +
                "a kind of terrain, a building, or a creature standing there. Every tick, all tiles decide at the same moment which state to be in next. " +
                "You can see only `world_rules`, your own `you.current_state`, and the states of your eight immediate `neighbors` " +
                "(`neighbor_counts` tallies them). Every other tile makes the same decision from its own neighborhood. " +
                "Staying in your current state is a valid answer, and is right whenever no rule changes you.";

            var criteria = new JObject();
            foreach (var t in world.tileTypes)
                if (!string.IsNullOrWhiteSpace(t.name) && criteria[t.name] == null)
                    criteria[t.name] = string.IsNullOrWhiteSpace(t.description) ? t.name : t.description;

            return new JObject
            {
                [QuestionId] = new JObject
                {
                    ["type"] = "choice",
                    ["instructions"] = new JObject
                    {
                        ["context"] = context,
                        ["question"] = "Following `world_rules`, which state should you be in on the next tick, given `you.current_state` and your `neighbors`?",
                    },
                    ["criteria"] = criteria,
                },
            };
        }
    }
}
