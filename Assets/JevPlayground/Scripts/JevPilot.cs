using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace JevPlayground
{
    /// <summary>
    /// Hands the player to Jev for a fixed-length segment. While a segment runs, it repeatedly
    /// sends the game state plus the player's task to Jev and applies the typed answers:
    ///   move (Choice)  -> a movement order: walk to one of a set of candidate points, keep the
    ///                     current order going, or stop
    ///   jump (Noul)    -> whether to jump right now
    ///   done (Noul)    -> whether the task is finished (ends the segment early to save calls)
    /// The player walks to the chosen point and stops there on its own, so it doesn't overshoot
    /// between decisions. Only one request is in flight at a time, so the real decision rate is
    /// max(decisionInterval, request latency).
    /// </summary>
    public class JevPilot : MonoBehaviour
    {
        [Header("References")]
        public PlayerMotor player;

        [Header("Segment")]
        public float segmentSeconds = 10f;
        [Tooltip("Minimum seconds between the start of one request and the next.")]
        public float decisionInterval = 0.5f;
        [Tooltip("Hard cap on requests in a single segment.")]
        public int maxCallsPerSegment = 25;

        [Header("Movement orders")]
        [Tooltip("Distances (m) of the candidate points offered in each of the 8 directions.")]
        public float[] waypointDistances = { 1f, 3f, 6f };
        [Tooltip("The player counts as arrived when this close (m) to the target.")]
        public float arriveRadius = 0.15f;
        [Tooltip("Jev's stop_at_target probability at or above which the player brakes onto the target; below it, the player runs through the target and carries on.")]
        [Range(0f, 1f)] public float stopThreshold = 0.5f;
        [Tooltip("If the player makes less than 5 cm of progress toward its target in this many seconds, the order is dropped as blocked.")]
        public float stuckSeconds = 0.75f;

        [Header("Decision policy")]
        [Range(0f, 1f)] public float jumpThreshold = 0.5f;
        [Range(0f, 1f)] public float doneThreshold = 0.85f;
        [Tooltip("How many of Jev's most recent decisions and order events are included in the state it sees. Cleared at the start of each segment. More history = more input tokens per call.")]
        [Min(0)] public int recentActionMemory = 8;
        [Tooltip("At most this many projectiles are described to Jev, nearest approaching first.")]
        [Min(0)] public int maxProjectilesInState = 8;
        [Tooltip("How far ahead positions are predicted. 0 = automatic (average call latency + one decision cycle).")]
        [Min(0f)] public float predictionSecondsOverride = 0f;

        [Header("Arena")]
        [Tooltip("Half the width of the square arena, measured from the origin to the inside of a wall.")]
        public float arenaHalfSize = 20f;

        [Header("API")]
        public string model = "jev-latest";
        [Tooltip("USD per million input tokens (output tokens are free). See docs.typesafe.ai/models.")]
        public float usdPerMillionInputTokens = 0.042f;

        // ---- Observable state for the UI ----
        public bool SegmentActive { get; private set; }
        public float SegmentTimeLeft => SegmentActive ? Mathf.Max(0f, segmentEnd - Time.time) : 0f;
        public string CurrentTask { get; private set; } = "";
        public string Status { get; private set; } = "Idle";
        public string LastError { get; private set; }
        public int SegmentCalls { get; private set; }
        public int SessionCalls { get; private set; }
        public long SessionInputTokens { get; private set; }
        public float LastLatency { get; private set; }
        public string LastMove { get; private set; } = "-";
        public float LastJump { get; private set; }
        public float LastDone { get; private set; }
        public float LastStop { get; private set; }
        public float LastMoveConfidence { get; private set; }
        /// <summary>Latest order event, e.g. "arrived at red pad" or "blocked going to 6 m north".</summary>
        public string LastMoveNote { get; private set; }
        public string CurrentOrderDescription => order == null
            ? "none (standing)"
            : $"{order.label} — {Round(FlatDistance(player.transform.position, order.target))} m left" +
              (order.carryingOn ? "" : order.stopOnArrival ? " (will stop there)" : " (will run through)");
        public IReadOnlyList<KeyValuePair<string, float>> LastMoveProbabilities => lastMoveProbabilities;
        public float SessionCostUsd => SessionInputTokens * usdPerMillionInputTokens / 1_000_000f;
        public bool HasKey => client != null && client.HasKey;
        public IReadOnlyList<Landmark> Landmarks => landmarks;

        static readonly (string key, Vector2 dir)[] Compass8 =
        {
            ("north", new Vector2(0, 1)), ("north_east", new Vector2(1, 1).normalized),
            ("east", new Vector2(1, 0)), ("south_east", new Vector2(1, -1).normalized),
            ("south", new Vector2(0, -1)), ("south_west", new Vector2(-1, -1).normalized),
            ("west", new Vector2(-1, 0)), ("north_west", new Vector2(-1, 1).normalized),
        };

        /// <summary>A walk-to-a-point order the player carries out until it arrives, gets stuck, or Jev replaces it.</summary>
        class MoveOrder
        {
            public string label;
            public Vector3 target;
            public float issuedAt;
            public float bestDistance;
            public float lastProgressTime;
            public bool stopOnArrival;
            public Vector3 heading;   // direction from where the order was issued toward the target
            public bool carryingOn;   // ran through its original target and is continuing on the same heading
        }

        /// <summary>One entry in the move Choice. Built fresh for every request and kept with it.</summary>
        class MoveOption
        {
            public string key;
            public string label;
            public string description; // Choice criterion text
            public Vector3? target;    // null = stop; continue uses the current order's target
            public bool isContinue;
        }

        JevClient client;
        float segmentEnd;
        float nextRequestTime;
        bool requestInFlight;
        int segmentId;
        int jumpCountAtStart;
        int hitsAtStart;
        float avgLatency;
        MoveOrder order;
        string lastOrderOutcome;
        float lastOrderOutcomeTime;
        Landmark[] landmarks;
        TowerDirector towers;
        readonly List<KeyValuePair<string, float>> lastMoveProbabilities = new();
        readonly List<(float time, string action)> recentActions = new();

        void Awake()
        {
            client = new JevClient(model);
            landmarks = FindObjectsByType<Landmark>(FindObjectsSortMode.None).OrderBy(l => l.displayName).ToArray();
            towers = FindFirstObjectByType<TowerDirector>();
        }

        public void ReloadKey() => client.ReloadKey();

        /// <summary>Forget which landmarks the player has visited.</summary>
        public void ResetVisited()
        {
            foreach (var lm in landmarks) lm.Visited = false;
        }

        // Visits count whoever is driving (you or Jev) and persist across segments until reset.
        void TrackVisits()
        {
            Vector3 p = player.transform.position;
            foreach (var lm in landmarks)
                if (lm.IsPlayerAt(p)) lm.Visited = true;
        }

        public void StartSegment(string task)
        {
            if (string.IsNullOrWhiteSpace(task))
            {
                Status = "Type a task for Jev first.";
                return;
            }
            if (!client.HasKey)
            {
                Status = "No API key found.";
                LastError = $"Set TYPESAFE_API_KEY or put your key in {JevClient.KeyFileRelativePath}, then press Reload key.";
                return;
            }

            CurrentTask = task.Trim();
            segmentId++;
            SegmentActive = true;
            SegmentCalls = 0;
            segmentEnd = Time.time + segmentSeconds;
            nextRequestTime = Time.time;
            requestInFlight = false;
            jumpCountAtStart = player.JumpCount;
            hitsAtStart = towers != null ? towers.HitCount : 0;
            order = null;
            lastOrderOutcome = null;
            LastMoveNote = null;
            recentActions.Clear();
            LastError = null;
            Status = "Jev has control";
            player.ClearAgentInput();
            player.AgentHasControl = true;
        }

        public void StopSegment(string reason)
        {
            if (!SegmentActive) return;
            SegmentActive = false;
            segmentId++; // responses from the old segment are ignored
            requestInFlight = false;
            order = null;
            player.ClearAgentInput();
            player.AgentHasControl = false;
            Status = reason;
        }

        void Update()
        {
            TrackVisits();
            if (!SegmentActive) return;

            if (Time.time >= segmentEnd)
            {
                StopSegment("Segment over — you have control.");
                return;
            }

            DriveOrder();

            if (requestInFlight || Time.time < nextRequestTime) return;
            if (SegmentCalls >= maxCallsPerSegment)
            {
                Status = "Call cap reached for this segment; the current order runs to completion.";
                return;
            }

            requestInFlight = true;
            SegmentCalls++;
            SessionCalls++;
            nextRequestTime = Time.time + decisionInterval;
            int requestSegment = segmentId;

            // The options are captured with the request so the answer maps to the targets Jev actually saw.
            var options = BuildMoveOptions();
            var state = BuildState(options);
            var questions = BuildQuestions(options);
            StartCoroutine(client.Evaluate(state, questions, r => OnResult(r, requestSegment, options)));
        }

        // ------------------------------------------------------------------
        // Carrying out the current order, every frame
        // ------------------------------------------------------------------
        void DriveOrder()
        {
            if (order == null)
            {
                player.SetAgentMove(Vector2.zero);
                return;
            }

            Vector3 p = player.transform.position;
            float dist = FlatDistance(p, order.target);
            if (dist <= arriveRadius)
            {
                if (order.stopOnArrival || order.carryingOn || order.heading == Vector3.zero)
                {
                    EndOrder(order.carryingOn ? $"stopped: {order.label}" : $"arrived at {order.label}");
                    return;
                }
                CarryOn();
                return;
            }

            if (dist < order.bestDistance - 0.05f)
            {
                order.bestDistance = dist;
                order.lastProgressTime = Time.time;
            }
            else if (Time.time - order.lastProgressTime > stuckSeconds && !player.HumanOverriding)
            {
                EndOrder($"blocked going to {order.label} ({Round(dist)} m short)");
                return;
            }

            Vector3 d = order.target - p;
            Vector2 dir = new Vector2(d.x, d.z).normalized;
            float speedScale = 1f;
            if (order.stopOnArrival || order.carryingOn)
            {
                // Full speed until the last moment, then brake as hard as the motor allows: v = sqrt(2·a·d).
                float brakeSpeed = Mathf.Sqrt(2f * player.Acceleration * dist);
                speedScale = Mathf.Clamp(brakeSpeed / Mathf.Max(0.1f, player.MoveSpeed), 0.05f, 1f);
            }
            player.SetAgentMove(dir * speedScale);
        }

        /// <summary>Ran through a pass-through target: keep going the same way until the next order (or a wall).</summary>
        void CarryOn()
        {
            Vector3 p = player.transform.position;
            string passed = order.label;
            float reach = ClearDistance(order.heading, 100f);
            RecordAction($"passed through {passed}, carrying on {Compass(new Vector2(order.heading.x, order.heading.z))}");
            order = new MoveOrder
            {
                label = $"carrying on {Compass(new Vector2(order.heading.x, order.heading.z))} past {passed}",
                target = p + order.heading * reach,
                issuedAt = Time.time,
                bestDistance = reach,
                lastProgressTime = Time.time,
                heading = order.heading,
                carryingOn = true,
            };
        }

        void StartOrder(string label, Vector3 target, bool stopOnArrival)
        {
            Vector3 d = target - player.transform.position;
            d.y = 0f;
            order = new MoveOrder
            {
                label = label,
                target = target,
                issuedAt = Time.time,
                bestDistance = d.magnitude,
                lastProgressTime = Time.time,
                stopOnArrival = stopOnArrival,
                heading = d.sqrMagnitude > 1e-4f ? d.normalized : Vector3.zero,
            };
        }

        void EndOrder(string outcome)
        {
            order = null;
            player.SetAgentMove(Vector2.zero);
            lastOrderOutcome = outcome;
            lastOrderOutcomeTime = Time.time;
            LastMoveNote = outcome;
            RecordAction(outcome);
        }

        // ------------------------------------------------------------------
        // Answers
        // ------------------------------------------------------------------
        void OnResult(JevClient.Result r, int requestSegment, List<MoveOption> options)
        {
            SessionInputTokens += r.inputTokens;
            LastLatency = r.latencySeconds;

            // A stale answer from a segment that already ended must not move the player.
            if (requestSegment != segmentId || !SegmentActive) return;
            requestInFlight = false;

            if (!r.ok)
            {
                // The current order has an endpoint (its target, or a wall), so it's safe to let it keep running.
                LastError = r.error;
                if (r.status == 429 || r.status == 529) nextRequestTime = Time.time + 1.5f;
                if (r.status == 401) StopSegment("API key rejected (401).");
                return;
            }
            LastError = null;
            avgLatency = avgLatency <= 0f ? r.latencySeconds : Mathf.Lerp(avgLatency, r.latencySeconds, 0.3f);
            Apply(r.answers, options);
        }

        void Apply(JObject answers, List<MoveOption> options)
        {
            // ---- move ----
            var move = answers["move"];
            string choice = move?["choice"]?.Value<string>() ?? "stop";
            LastMoveConfidence = move?["confidence"]?.Value<float>() ?? 0f;

            lastMoveProbabilities.Clear();
            if (move?["probabilities"] is JObject probs)
            {
                foreach (var prop in probs.Properties())
                    lastMoveProbabilities.Add(new KeyValuePair<string, float>(prop.Name, prop.Value.Value<float>()));
                lastMoveProbabilities.Sort((a, b) => b.Value.CompareTo(a.Value));
            }

            LastStop = answers["stop_at_target"]?["noul"]?.Value<float>() ?? 1f;
            bool stop = LastStop >= stopThreshold;

            var chosen = options.FirstOrDefault(o => o.key == choice) ?? options.First(o => o.key == "stop");
            string action;
            if (chosen.isContinue)
            {
                // The order may have finished while the request was in flight; then there's nothing to continue.
                if (order != null && !order.carryingOn) order.stopOnArrival = stop;
                action = order != null ? $"continue ({order.label})" : "continue (order had already ended)";
            }
            else if (chosen.target == null)
            {
                if (order != null) { order = null; player.SetAgentMove(Vector2.zero); }
                action = "stop";
            }
            else
            {
                StartOrder(chosen.label, chosen.target.Value, stop);
                action = stop ? $"go to {chosen.label} and stop" : $"run through {chosen.label}";
            }
            LastMove = chosen.key;

            // ---- jump ----
            LastJump = answers["jump"]?["noul"]?.Value<float>() ?? 0f;
            bool jumped = LastJump >= jumpThreshold && player.IsGrounded;
            if (jumped) player.QueueAgentJump();

            RecordAction(jumped ? action + " + jump" : action);

            // ---- done ----
            LastDone = answers["done"]?["noul"]?.Value<float>() ?? 0f;
            if (LastDone >= doneThreshold)
                StopSegment($"Jev thinks the task is done (p={LastDone:0.00}) — you have control.");
        }

        void RecordAction(string action)
        {
            recentActions.Add((Time.time, action));
            while (recentActions.Count > recentActionMemory) recentActions.RemoveAt(0);
        }

        // ------------------------------------------------------------------
        // Move options: Jev selects a target from points code has laid out,
        // rather than inventing coordinates.
        // ------------------------------------------------------------------
        List<MoveOption> BuildMoveOptions()
        {
            Vector3 p = player.transform.position;
            var options = new List<MoveOption>
            {
                new MoveOption
                {
                    key = "stop", label = "stop",
                    description = order != null
                        ? "Cancel the current order and stand still right here."
                        : "Stay standing still right here.",
                },
            };

            // No "continue" once the character has run through its target and is just carrying on:
            // Jev treats that as momentum and keeps picking it even when other points are clearly better.
            // Going the same way is still available as a waypoint in that direction, with its own numbers.
            if (order != null && !order.carryingOn)
            {
                options.Add(new MoveOption
                {
                    key = "continue", label = order.label, target = order.target, isContinue = true,
                    description = $"Keep the current order: keep walking to {order.label} at ({Round(order.target.x)}, {Round(order.target.z)}), " +
                                  $"{Round(FlatDistance(p, order.target))} m away.",
                });
            }

            foreach (var lm in landmarks)
            {
                Vector3 t = lm.transform.position;
                options.Add(new MoveOption
                {
                    key = "go_" + Slug(lm.displayName), label = lm.displayName, target = t,
                    description = $"Walk to the {lm.displayName} at ({Round(t.x)}, {Round(t.z)}).",
                });
            }
            options.Add(new MoveOption
            {
                key = "go_arena_center", label = "the arena center", target = new Vector3(0f, p.y, 0f),
                description = "Walk to the center of the arena at (0, 0).",
            });

            // Short hops in each direction, cut short where something solid is in the way.
            foreach (var (dirKey, dir) in Compass8)
            {
                float lastReach = -1f;
                foreach (float want in waypointDistances.OrderBy(d => d))
                {
                    float reach = ClearDistance(new Vector3(dir.x, 0f, dir.y), want);
                    if (reach < 0.3f || Mathf.Abs(reach - lastReach) < 0.25f) continue; // blocked, or same as a shorter one
                    lastReach = reach;
                    Vector3 t = p + new Vector3(dir.x, 0f, dir.y) * reach;
                    string dirText = dirKey.Replace('_', '-');
                    bool cut = reach < want - 0.05f;
                    options.Add(new MoveOption
                    {
                        key = $"{dirKey}_{want:0.#}m".Replace('.', '_'),
                        label = $"{Round(reach)} m {dirText}",
                        target = t,
                        description = $"Walk {Round(reach)} m {dirText}, to ({Round(t.x)}, {Round(t.z)})" +
                                      (cut ? $" (only {Round(reach)} of {want:0.#} m: something is in the way)." : "."),
                    });
                }
            }
            return options;
        }

        // ------------------------------------------------------------------
        // State: observed facts only. Code does the geometry (positions,
        // distances, predictions); Jev does the judgment of what the task calls for.
        // ------------------------------------------------------------------
        JObject BuildState(List<MoveOption> options)
        {
            Vector3 p = player.transform.position;
            float feetY = p.y - player.GetComponent<CharacterController>().height * 0.5f;
            float horizon = PredictionHorizon();

            var landmarkStates = new JArray();
            foreach (var lm in landmarks)
            {
                Vector3 d = lm.transform.position - p;
                float dist = new Vector2(d.x, d.z).magnitude;
                var entry = new JObject
                {
                    ["name"] = lm.displayName,
                    ["direction_from_player"] = dist < lm.reachRadius ? "here" : Compass(new Vector2(d.x, d.z)),
                    ["distance_m"] = Round(dist),
                    ["offset_from_player"] = new JObject { ["east_x"] = Round(d.x), ["north_z"] = Round(d.z) },
                    ["player_is_at_it"] = dist < lm.reachRadius,
                    ["player_has_visited"] = lm.Visited,
                };
                if (!string.IsNullOrEmpty(lm.description)) entry["description"] = lm.description;
                landmarkStates.Add(entry);
            }

            var recent = new JArray();
            foreach (var (time, action) in recentActions)
                recent.Add(new JObject { ["seconds_ago"] = Round(Time.time - time), ["action"] = action });

            JToken currentOrder;
            if (order != null)
            {
                currentOrder = new JObject
                {
                    ["walking_to"] = order.label,
                    ["target"] = new JObject { ["east_x"] = Round(order.target.x), ["north_z"] = Round(order.target.z) },
                    ["distance_left_m"] = Round(FlatDistance(p, order.target)),
                    ["started_seconds_ago"] = Round(Time.time - order.issuedAt),
                    ["on_arrival"] = order.carryingOn ? "already ran through its target; carrying on until a new order or a wall"
                                   : order.stopOnArrival ? "stop there" : "run through it and carry on in the same direction",
                };
            }
            else
            {
                currentOrder = lastOrderOutcome != null
                    ? $"none — standing still; last order ended {Round(Time.time - lastOrderOutcomeTime)} s ago: {lastOrderOutcome}"
                    : "none — standing still";
            }

            return new JObject
            {
                ["task"] = CurrentTask,
                ["player"] = new JObject
                {
                    ["position"] = new JObject { ["east_x"] = Round(p.x), ["north_z"] = Round(p.z) },
                    ["on_ground"] = player.IsGrounded,
                    ["height_of_feet_m"] = Round(Mathf.Max(0f, feetY)),
                    ["current_move_order"] = currentOrder,
                    ["if_you_keep_the_current_course"] = CurrentCourseJumpCheck(horizon),
                    ["times_jumped_this_segment"] = player.JumpCount - jumpCountAtStart,
                    ["projectile_hits_total"] = towers != null ? towers.HitCount : 0,
                    ["projectile_hits_this_segment"] = towers != null ? towers.HitCount - hitsAtStart : 0,
                },
                ["move_options"] = BuildMoveOptionStates(options, horizon),
                ["arena"] = new JObject
                {
                    ["description"] = $"Flat square floor {arenaHalfSize * 2:0} m across, centered at (0, 0), enclosed by walls. North is +z, east is +x.",
                    ["distance_to_wall_m"] = new JObject
                    {
                        ["north"] = Round(arenaHalfSize - p.z),
                        ["south"] = Round(arenaHalfSize + p.z),
                        ["east"] = Round(arenaHalfSize - p.x),
                        ["west"] = Round(arenaHalfSize + p.x),
                    },
                },
                ["landmarks"] = landmarkStates,
                ["towers"] = BuildTowerState(p, horizon),
                ["predictions"] = new JObject
                {
                    ["seconds_ahead"] = Round(horizon),
                    ["meaning"] = "Predicted positions are where things will be when your next decision takes effect. Projectiles fly in straight lines. " +
                                  $"Your answer takes about {Round(Mathf.Min(horizon, avgLatency > 0f ? avgLatency : 0.3f))} s to arrive; until then the player keeps its current motion, " +
                                  "then it accelerates toward the chosen target, and a jump (if chosen) takes off at that moment and lifts the feet up to " +
                                  $"{Round(player.JumpHeight)} m for about {Round(2f * Mathf.Sqrt(2f * player.JumpHeight * -player.Gravity) / -player.Gravity)} s. " +
                                  "For each move option, position_after_step is where the player would be by then; closest_projectile_distance_m_during_step is the nearest " +
                                  "any projectile comes to the player's body at any moment before then, and closest_projectile_distance_m_during_step_if_jumping is the same if " +
                                  "the character also jumps. if_you_keep_the_current_course gives the same two measurements for simply carrying on as now.",
                },
                ["your_recent_actions"] = recent,
                ["segment"] = new JObject
                {
                    ["seconds_left"] = Round(SegmentTimeLeft),
                    ["seconds_elapsed"] = Round(segmentSeconds - SegmentTimeLeft),
                },
            };
        }

        List<(Vector3 pos, Vector3 vel, float life)> Flights(float horizon) => towers != null
            ? towers.Projectiles.Select(pr => (pos: pr.transform.position, vel: pr.Velocity, life: ProjectileFlightTime(pr, horizon))).ToList()
            : new List<(Vector3 pos, Vector3 vel, float life)>();

        /// <summary>Per-option facts: the target, how far it is, and what the next step would look like with and without a jump.</summary>
        JObject BuildMoveOptionStates(List<MoveOption> options, float horizon)
        {
            Vector3 p = player.transform.position;
            var flights = Flights(horizon);
            bool canJump = player.IsGrounded;
            // New orders follow Jev's latest stop/run-through answer; "continue" keeps the order's own setting.
            bool runThroughNew = LastStop < stopThreshold;

            var result = new JObject();
            foreach (var o in options)
            {
                Vector3? target = o.isContinue ? order?.target : o.target;
                bool runThrough = o.isContinue ? order != null && !order.stopOnArrival : runThroughNew;
                var (end, closest) = StepSim(target, runThrough, false, flights, horizon);

                var entry = new JObject();
                if (target != null)
                {
                    Vector3 t = target.Value;
                    entry["target"] = new JObject { ["east_x"] = Round(t.x), ["north_z"] = Round(t.z) };
                    entry["distance_m"] = Round(FlatDistance(p, t));
                    entry["seconds_to_reach"] = Round(FlatDistance(p, t) / Mathf.Max(0.1f, player.MoveSpeed));
                }
                entry["position_after_step"] = new JObject { ["east_x"] = Round(end.x), ["north_z"] = Round(end.z) };
                if (flights.Count == 0)
                {
                    entry["closest_projectile_distance_m_during_step"] = "no projectiles in flight";
                }
                else
                {
                    entry["closest_projectile_distance_m_during_step"] = Round(closest);
                    if (canJump)
                        entry["closest_projectile_distance_m_during_step_if_jumping"] = Round(StepSim(target, runThrough, true, flights, horizon).closest);
                }
                result[o.key] = entry;
            }
            return result;
        }

        /// <summary>The same with/without-jump measurement for simply carrying on with the current order (or standing).</summary>
        JToken CurrentCourseJumpCheck(float horizon)
        {
            var flights = Flights(horizon);
            if (flights.Count == 0) return "no projectiles in flight";
            if (!player.IsGrounded) return "in the air; can't jump until landing";
            Vector3? target = order?.target;
            bool runThrough = order != null && !order.stopOnArrival;
            return new JObject
            {
                ["closest_projectile_distance_m_during_step_staying_on_ground"] = Round(StepSim(target, runThrough, false, flights, horizon).closest),
                ["closest_projectile_distance_m_during_step_if_jumping_now"] = Round(StepSim(target, runThrough, true, flights, horizon).closest),
            };
        }

        static JObject BuildQuestions(List<MoveOption> options)
        {
            const string role =
                "You are steering the player character in a small 3D arena during a short timed segment. " +
                "Movement works by orders: you pick a point and the character walks straight to it at full speed. " +
                "Separately you decide whether it should stop exactly on the point or run through it and keep going the same way. " +
                "You are asked again roughly every half second; each time you can keep the current order, replace it with a new point, or stop. " +
                "North is +z and east is +x. The character can also jump. " +
                "Towers may be shooting harmless projectiles at the player; hits are only counted.";

            var moveCriteria = new JObject();
            foreach (var o in options) moveCriteria[o.key] = o.description;

            return new JObject
            {
                ["move"] = new JObject
                {
                    ["type"] = "choice",
                    ["instructions"] = new JObject
                    {
                        ["context"] = role,
                        ["question"] = "Which movement order best carries out `task` right now, given `player.current_move_order`, `move_options`, " +
                                       "the landmarks, the towers and their projectiles, and `your_recent_actions`?",
                    },
                    ["criteria"] = moveCriteria,
                },
                ["stop_at_target"] = new JObject
                {
                    ["type"] = "noul",
                    ["instructions"] = new JObject
                    {
                        ["context"] = role,
                        ["question"] = "To carry out `task`, should the character come to rest exactly on the point it is walking to, rather than run through it and keep moving?",
                    },
                    ["criteria"] = new JObject
                    {
                        ["true"] = "The task wants the character standing still at a particular spot: reach a place and stay there, stand on something, or line up on an exact position.",
                        ["false"] = "The task wants continuous movement, such as chasing, intercepting, dodging, running around or patrolling, so the character should keep moving through the point.",
                    },
                },
                ["jump"] = new JObject
                {
                    ["type"] = "noul",
                    ["instructions"] = new JObject
                    {
                        ["context"] = role,
                        ["question"] = "Should the character jump right now to carry out `task`?",
                    },
                    ["criteria"] = new JObject
                    {
                        ["true"] = "The task calls for a jump at this moment, e.g. it asks to jump or hop, to get onto or over something raised that the character is right next to, or to hop over something the task wants avoided (such as an incoming projectile).",
                        ["false"] = "Jumping right now is not part of what the task asks for.",
                    },
                },
                ["done"] = new JObject
                {
                    ["type"] = "noul",
                    ["instructions"] = new JObject
                    {
                        ["context"] = role,
                        ["question"] = "Has `task` already been fully accomplished, so there is nothing left for the character to do this segment?",
                    },
                    ["criteria"] = new JObject
                    {
                        ["true"] = "The task's goal is achieved in the current state and it does not ask for continued activity.",
                        ["false"] = "Some of the task remains, or the task asks for ongoing activity (keep moving, patrol, keep jumping, wander, etc.).",
                    },
                },
            };
        }

        JObject BuildTowerState(Vector3 p, float horizon)
        {
            if (towers == null) return new JObject { ["present"] = false };

            var towerStates = new JArray();
            foreach (var t in towers.Towers)
            {
                Vector3 d = t.transform.position - p;
                towerStates.Add(new JObject
                {
                    ["name"] = t.displayName,
                    ["position"] = new JObject { ["east_x"] = Round(t.transform.position.x), ["north_z"] = Round(t.transform.position.z) },
                    ["direction_from_player"] = Compass(new Vector2(d.x, d.z)),
                    ["distance_m"] = Round(new Vector2(d.x, d.z).magnitude),
                    ["next_shot_in_s"] = towers.towersActive ? Round(t.NextShotIn) : -1f,
                });
            }

            // Raw kinematics only: where each projectile is now and where it will be at the horizon.
            var entries = new List<(float order, JObject json)>();
            foreach (var proj in towers.Projectiles)
            {
                Vector3 pos = proj.transform.position;
                Vector3 vel = proj.Velocity;
                Vector3 r = pos - p;
                Vector2 v2 = new Vector2(vel.x, vel.z);
                bool approaching = Vector2.Dot(new Vector2(r.x, r.z), v2) < 0f;

                var json = new JObject
                {
                    ["from_tower"] = proj.Source != null ? proj.Source.displayName : "unknown",
                    ["position"] = new JObject { ["east_x"] = Round(pos.x), ["north_z"] = Round(pos.z), ["height_m"] = Round(pos.y) },
                    ["velocity_m_per_s"] = new JObject { ["east"] = Round(vel.x), ["north"] = Round(vel.z), ["up"] = Round(vel.y) },
                    ["heading"] = v2.magnitude < 0.1f ? "straight down/up" : Compass(v2),
                    ["direction_from_player"] = Compass(new Vector2(r.x, r.z)),
                    ["distance_from_player_m"] = Round(r.magnitude),
                    ["approaching_player"] = approaching,
                    ["predicted"] = PredictProjectile(proj, p, horizon),
                };
                entries.Add((approaching ? r.magnitude : 1000f + r.magnitude, json)); // nearest approaching first
            }

            var projectileStates = new JArray();
            foreach (var (_, json) in entries.OrderBy(x => x.order).Take(maxProjectilesInState))
                projectileStates.Add(json);

            return new JObject
            {
                ["description"] = $"Towers shoot projectiles that fly perfectly flat at {Round(towers.shotHeight)} m above the floor, aimed left/right at the player with slight random scatter " +
                                  "(they never aim up or down, so a jump can carry the player over one). " +
                                  "A projectile vanishes when it touches anything, including the player. Hits do not hurt the player; they are only counted.",
                ["firing"] = towers.towersActive,
                ["shots_per_second_per_tower"] = Round(towers.fireRate),
                ["projectile_speed_m_per_s"] = Round(towers.projectileSpeed),
                ["tower_list"] = towerStates,
                ["projectiles_in_flight"] = towers.Projectiles.Count,
                ["projectiles"] = projectileStates,
            };
        }

        // ------------------------------------------------------------------
        // Geometry helpers
        // ------------------------------------------------------------------

        /// <summary>
        /// Seconds from this state snapshot until the *next* decision would take effect: this request's
        /// latency plus one decision cycle. Predictions are made for that moment.
        /// </summary>
        float PredictionHorizon()
        {
            if (predictionSecondsOverride > 0f) return predictionSecondsOverride;
            float latency = avgLatency > 0f ? avgLatency : 0.3f;
            return latency + Mathf.Max(decisionInterval, latency);
        }

        /// <summary>How far (up to maxDistance) the player's capsule can travel in a direction before hitting something.</summary>
        float ClearDistance(Vector3 dir, float maxDistance)
        {
            var cc = player.GetComponent<CharacterController>();
            Vector3 center = player.transform.position + cc.center;
            // Lift the capsule's bottom above the floor (and step height) so the floor itself doesn't count.
            Vector3 bottom = center + Vector3.down * (cc.height * 0.5f - cc.radius - cc.stepOffset - 0.05f);
            Vector3 top = center + Vector3.up * (cc.height * 0.5f - cc.radius);
            // Casts ignore colliders they start inside, so the player's own collider is skipped.
            if (Physics.CapsuleCast(bottom, top, cc.radius * 0.9f, dir.normalized, out RaycastHit hit, maxDistance,
                                    Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                return Mathf.Max(0f, hit.distance - 0.05f);
            return maxDistance;
        }

        /// <summary>
        /// Simulates the player through the prediction horizon the way the game will actually play it out:
        /// until Jev's answer arrives (≈ average latency) the player keeps its current velocity; then it
        /// accelerates toward the target (braking onto it, or running through it), and an optional jump
        /// starts at that same moment. Returns where the player ends up and the nearest any projectile
        /// comes to its body along the way.
        /// </summary>
        (Vector3 end, float closest) StepSim(Vector3? target, bool runThrough, bool jump,
                                             List<(Vector3 pos, Vector3 vel, float life)> flights, float horizon)
        {
            const int steps = 40;
            var cc = player.GetComponent<CharacterController>();
            float halfAxis = cc.height * 0.5f - cc.radius;
            float latency = Mathf.Min(horizon, avgLatency > 0f ? avgLatency : 0.3f);
            float accel = player.Acceleration, maxSpeed = player.MoveSpeed, g = player.Gravity;
            float jumpSpeed = Mathf.Sqrt(2f * player.JumpHeight * -g);

            Vector3 start = player.transform.position + cc.center;
            Vector2 pos = new Vector2(start.x, start.z);
            Vector2 vel = new Vector2(player.Velocity.x, player.Velocity.z);
            float groundY = GroundCenterY(cc);
            float y = start.y;
            float vy = player.IsGrounded ? 0f : player.Velocity.y;
            bool jumpPending = jump && player.IsGrounded;

            // Where the capsule can actually get to along the way (walls, towers, the crate).
            Vector2? goal = null;
            if (target != null)
            {
                Vector3 d = target.Value - player.transform.position;
                d.y = 0f;
                float dist = d.magnitude;
                if (dist > 1e-3f)
                {
                    Vector3 dir = d / dist;
                    float reach = ClearDistance(dir, runThrough ? 50f : dist);
                    goal = pos + new Vector2(dir.x, dir.z) * reach;
                }
                else goal = pos;
            }

            float closest = float.MaxValue;
            float dt = horizon / steps;
            for (int i = 0; i <= steps; i++)
            {
                float t = i * dt;
                Vector3 body = new Vector3(pos.x, y, pos.y);
                foreach (var (ppos, pvel, life) in flights)
                {
                    if (t > life) continue; // already vanished
                    Vector3 q = ppos + pvel * t;
                    float dy = Mathf.Clamp(q.y - body.y, -halfAxis, halfAxis);
                    closest = Mathf.Min(closest, (q - (body + Vector3.up * dy)).magnitude);
                }

                // Horizontal: coast on the current velocity until the answer lands, then head for the goal.
                Vector2 desired = vel;
                if (t >= latency)
                {
                    desired = Vector2.zero;
                    if (goal != null)
                    {
                        Vector2 toGoal = goal.Value - pos;
                        float dist = toGoal.magnitude;
                        if (dist > 0.02f) desired = toGoal / dist * Mathf.Min(maxSpeed, Mathf.Sqrt(2f * accel * dist));
                    }
                }
                vel = Vector2.MoveTowards(vel, desired, accel * dt);
                pos += vel * dt;

                // Vertical: the jump (if any) takes off when the answer lands.
                if (jumpPending && t >= latency) { vy = jumpSpeed; jumpPending = false; }
                vy += g * dt;
                y += vy * dt;
                if (y <= groundY) { y = groundY; vy = 0f; }
            }
            return (new Vector3(pos.x, player.transform.position.y, pos.y), closest);
        }

        /// <summary>Height of the player's center when standing on whatever is below it.</summary>
        float GroundCenterY(CharacterController cc)
        {
            Vector3 center = player.transform.position + cc.center;
            if (player.IsGrounded) return center.y;
            // Raycasts ignore colliders they start inside, so the player's own collider is skipped.
            if (Physics.Raycast(center, Vector3.down, out RaycastHit hit, 50f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                return hit.point.y + cc.height * 0.5f + cc.skinWidth;
            return center.y;
        }

        /// <summary>Seconds (up to the horizon) before a projectile vanishes against the world. The player is ignored.</summary>
        float ProjectileFlightTime(Projectile proj, float horizon)
        {
            Vector3 travel = proj.Velocity * horizon;
            if (travel.sqrMagnitude < 1e-6f) return horizon;
            var hits = Physics.SphereCastAll(proj.transform.position, Projectile.Radius, travel.normalized, travel.magnitude,
                                             Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
            float first = float.MaxValue;
            foreach (var h in hits)
            {
                if (proj.Source != null && h.collider.transform.IsChildOf(proj.Source.transform)) continue;
                if (h.collider.GetComponent<PlayerMotor>() != null) continue; // the player will have moved
                first = Mathf.Min(first, h.distance);
            }
            return first < float.MaxValue ? first / proj.Velocity.magnitude : horizon;
        }

        /// <summary>Straight-line position at the horizon, or where it vanishes against the world first (the player is ignored).</summary>
        JObject PredictProjectile(Projectile proj, Vector3 playerPos, float horizon)
        {
            float life = ProjectileFlightTime(proj, horizon);
            Vector3 end = proj.transform.position + proj.Velocity * life;
            return new JObject
            {
                ["position"] = new JObject { ["east_x"] = Round(end.x), ["north_z"] = Round(end.z), ["height_m"] = Round(end.y) },
                ["distance_from_player_now_m"] = Round((end - playerPos).magnitude),
                ["vanishes_against_floor_or_obstacle_before_then"] = life < horizon,
            };
        }

        static float FlatDistance(Vector3 a, Vector3 b) => new Vector2(a.x - b.x, a.z - b.z).magnitude;

        static string Slug(string s) => new string(s.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

        static string Compass(Vector2 d)
        {
            float angle = Mathf.Atan2(d.x, d.y) * Mathf.Rad2Deg; // 0 = north, 90 = east
            if (angle < 0) angle += 360f;
            string[] names = { "north", "north-east", "east", "south-east", "south", "south-west", "west", "north-west" };
            return names[Mathf.RoundToInt(angle / 45f) % 8];
        }

        static float Round(float f) => Mathf.Round(f * 10f) / 10f;
    }
}
