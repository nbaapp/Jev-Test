using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace JevPlayground
{
    public enum Side { Player, Jev }
    public enum Disc { Heart, Skull }
    public enum MoveKind { Place, Bid, Pass }

    /// <summary>One move: stack a disc, bid, or pass.</summary>
    public struct Move
    {
        public Side by;
        public MoveKind kind;
        public Disc disc; // Place only
        public int bid;   // Bid only

        public static Move Place(Side s, Disc d) => new() { by = s, kind = MoveKind.Place, disc = d };
        public static Move Bid(Side s, int b) => new() { by = s, kind = MoveKind.Bid, bid = b };
        public static Move Pass(Side s) => new() { by = s, kind = MoveKind.Pass };

        public bool SameAs(Move o) => by == o.by && kind == o.kind &&
                                      (kind != MoveKind.Place || disc == o.disc) && (kind != MoveKind.Bid || bid == o.bid);
    }

    /// <summary>One player's discs: what they still own, and this round's stack (index 0 = bottom).</summary>
    public class Seat
    {
        public int hearts = BluffGame.StartHearts;
        public bool hasSkull = true;
        public int points;
        public bool lostAnyDisc;
        public readonly List<Disc> stack = new();
        /// <summary>Discs flipped this round, counted from the top.</summary>
        public int revealed;

        public int Discs => hearts + (hasSkull ? 1 : 0);
        public int HandHearts => hearts - stack.Count(d => d == Disc.Heart);
        public bool HandSkull => hasSkull && !stack.Contains(Disc.Skull);
        public int HandCount => Discs - stack.Count;
        /// <summary>The stack from the top down: the order it's flipped in.</summary>
        public List<Disc> TopFirst => Enumerable.Reverse(stack).ToList();
        public bool IsRevealed(int index) => index >= stack.Count - revealed;
    }

    /// <summary>A finished round with both stacks revealed: the history Jev learns the player from.</summary>
    public class RoundRecord
    {
        public int game, round;
        public Side starter;
        public List<Disc> playerStackTopFirst, jevStackTopFirst;
        public List<Move> moves;
        public Side challenger;
        public int bid;
        public bool made;
        public bool hitOwnSkull;
        public Side winner;

        public int TotalStacked => playerStackTopFirst.Count + jevStackTopFirst.Count;
    }

    /// <summary>
    /// Skull for two. Each player owns 3 hearts and 1 skull. Each round both place a first disc face down,
    /// then take turns stacking another disc or bidding how many discs they can flip without a skull.
    /// Once someone bids, it's raise or pass. The last bidder flips their own stack from the top, then the
    /// opponent's: all hearts scores a point (2 wins the game); a skull costs them a random disc for good,
    /// and losing every disc loses the game. Both stacks are revealed after every round.
    /// </summary>
    public class BluffGame : MonoBehaviour
    {
        public enum Phase { Placing, Stacking, Bidding, Flipping, RoundOver, GameOver }

        public const int StartHearts = 3;
        public const int PointsToWin = 2;

        public BluffBrain brain;
        [Min(0f)] public float flipDelay = 0.6f;

        public Seat Player { get; private set; } = new();
        public Seat Jev { get; private set; } = new();
        public Phase CurrentPhase { get; private set; }
        public int GameNumber { get; private set; }
        public int Round { get; private set; }
        public Side Starter { get; private set; }
        public Side ToAct { get; private set; }
        public int CurrentBid { get; private set; }
        public Side CurrentBidder { get; private set; }
        public List<Move> Moves { get; } = new();
        public Side Challenger { get; private set; }
        public int Flipped { get; private set; }
        public bool JevThinking { get; private set; }
        public Side RoundWinner { get; private set; }
        public Side GameWinner { get; private set; }
        public int PlayerGames { get; private set; }
        public int JevGames { get; private set; }
        public List<RoundRecord> History { get; } = new();
        public List<string> Log { get; } = new();

        public int MaxBid => Player.stack.Count + Jev.stack.Count;
        public int MinBid => CurrentBid + 1;
        public Seat SeatOf(Side s) => s == Side.Player ? Player : Jev;

        public bool CanPlayerPlace => Player.HandCount > 0 &&
            ((CurrentPhase == Phase.Placing && Player.stack.Count == 0) ||
             (CurrentPhase == Phase.Stacking && ToAct == Side.Player && !JevThinking));
        public bool CanPlayerBid => (CurrentPhase == Phase.Stacking || CurrentPhase == Phase.Bidding) &&
                                    ToAct == Side.Player && !JevThinking && MinBid <= MaxBid;
        public bool CanPlayerPass => CurrentPhase == Phase.Bidding && ToAct == Side.Player && !JevThinking;

        void Start() => NewGame();

        public void ResetMatch()
        {
            if (JevThinking) return;
            History.Clear();
            PlayerGames = JevGames = 0;
            GameNumber = 0;
            NewGame();
        }

        public void NewGame()
        {
            if (JevThinking) return;
            GameNumber++;
            Player = new Seat();
            Jev = new Seat();
            Round = 0;
            Starter = GameNumber % 2 == 1 ? Side.Player : Side.Jev;
            NewRound();
        }

        public void NewRound()
        {
            if (JevThinking) return;
            StopAllCoroutines();
            Round++;
            foreach (var seat in new[] { Player, Jev })
            {
                seat.stack.Clear();
                seat.revealed = 0;
            }
            Moves.Clear();
            CurrentBid = 0;
            Flipped = 0;
            CurrentPhase = Phase.Placing;

            Log.Clear();
            Log.Add($"Game {GameNumber}, round {Round}: both place a first disc face down. {Name(Starter)} go{(Starter == Side.Player ? "" : "es")} first after that.");
            StartCoroutine(JevTurn()); // Jev places its first disc while you place yours
        }

        // ------------------------------------------------------------------
        // Moves

        public void PlayerPlace(Disc d)
        {
            if (!CanPlayerPlace || !InHand(Player, d)) return;
            Apply(Move.Place(Side.Player, d));
        }

        public void PlayerBid(int bid)
        {
            if (!CanPlayerBid || bid < MinBid || bid > MaxBid) return;
            Apply(Move.Bid(Side.Player, bid));
        }

        public void PlayerPass()
        {
            if (!CanPlayerPass) return;
            Apply(Move.Pass(Side.Player));
        }

        public static bool InHand(Seat s, Disc d) => d == Disc.Heart ? s.HandHearts > 0 : s.HandSkull;

        /// <summary>Every move <paramref name="side"/> may make right now.</summary>
        public List<Move> LegalMoves(Side side)
        {
            var seat = SeatOf(side);
            var moves = new List<Move>();
            bool placing = CurrentPhase == Phase.Placing && seat.stack.Count == 0;
            bool stacking = CurrentPhase == Phase.Stacking && ToAct == side;
            bool bidding = CurrentPhase == Phase.Bidding && ToAct == side;

            if (placing || stacking)
            {
                if (seat.HandHearts > 0) moves.Add(Move.Place(side, Disc.Heart));
                if (seat.HandSkull) moves.Add(Move.Place(side, Disc.Skull));
            }
            if (bidding) moves.Add(Move.Pass(side));
            if (stacking || bidding)
                for (int b = MinBid; b <= MaxBid; b++) moves.Add(Move.Bid(side, b));
            return moves;
        }

        void Apply(Move m)
        {
            Moves.Add(m);
            switch (m.kind)
            {
                case MoveKind.Place:
                    SeatOf(m.by).stack.Add(m.disc);
                    Log.Add(m.by == Side.Player ? $"You stack a {Name(m.disc)}." : "Jev stacks a disc.");
                    if (CurrentPhase == Phase.Placing)
                    {
                        if (Player.stack.Count == 0 || Jev.stack.Count == 0) return; // waiting on the other first disc
                        CurrentPhase = Phase.Stacking;
                        ToAct = Starter;
                    }
                    else ToAct = Other(m.by);
                    NextTurn();
                    break;

                case MoveKind.Bid:
                    CurrentBid = m.bid;
                    CurrentBidder = m.by;
                    CurrentPhase = Phase.Bidding;
                    ToAct = Other(m.by);
                    Log.Add($"{Name(m.by)} bid{Verb(m.by)} {m.bid}.");
                    if (m.bid >= MaxBid)
                    {
                        Log.Add("That's every disc on the table, so nobody can raise.");
                        StartChallenge();
                    }
                    else NextTurn();
                    break;

                case MoveKind.Pass:
                    Log.Add($"{Name(m.by)} pass{(m.by == Side.Player ? "" : "es")}.");
                    StartChallenge();
                    break;
            }
        }

        void NextTurn()
        {
            if (ToAct == Side.Jev) StartCoroutine(JevTurn());
        }

        IEnumerator JevTurn()
        {
            JevThinking = true;
            var legal = LegalMoves(Side.Jev);
            var move = legal[0];
            yield return brain.Decide(this, legal, m => move = m);
            JevThinking = false;

            var stillLegal = LegalMoves(Side.Jev);
            if (stillLegal.Count == 0) yield break;
            Apply(stillLegal.Any(l => l.SameAs(move)) ? move : stillLegal[0]);
        }

        // ------------------------------------------------------------------
        // Challenge

        void StartChallenge()
        {
            Challenger = CurrentBidder;
            Log.Add($"{Name(Challenger)} must flip {CurrentBid} disc{(CurrentBid == 1 ? "" : "s")}: {(Challenger == Side.Player ? "your" : "its")} own stack first, from the top.");
            StartCoroutine(Flip());
        }

        IEnumerator Flip()
        {
            CurrentPhase = Phase.Flipping;
            Flipped = 0;
            foreach (var owner in new[] { Challenger, Other(Challenger) })
            {
                var seat = SeatOf(owner);
                while (Flipped < CurrentBid && seat.revealed < seat.stack.Count)
                {
                    yield return new WaitForSeconds(flipDelay);
                    seat.revealed++;
                    Disc d = seat.stack[seat.stack.Count - seat.revealed];
                    string whose = owner == Challenger ? (owner == Side.Player ? "your own" : "its own") : (owner == Side.Player ? "your" : "Jev's");
                    if (d == Disc.Skull)
                    {
                        Log.Add($"{Name(Challenger)} flip{Verb(Challenger)} {whose} SKULL!");
                        EndRound(false, owner == Challenger);
                        yield break;
                    }
                    Flipped++;
                    Log.Add($"{Name(Challenger)} flip{Verb(Challenger)} {whose} heart ({Flipped}/{CurrentBid}).");
                }
            }
            EndRound(true, false);
        }

        void EndRound(bool made, bool hitOwnSkull)
        {
            var c = SeatOf(Challenger);
            if (made)
            {
                c.points++;
                RoundWinner = Challenger;
                Log.Add($"{Name(Challenger)} made {CurrentBid} and score{Verb(Challenger)} a point ({c.points}/{PointsToWin}).");
            }
            else
            {
                RoundWinner = Other(Challenger);
                // The failed challenger loses one of their discs at random, for good. The opponent never sees which.
                Disc lost = Random.Range(0, c.Discs) < c.hearts ? Disc.Heart : Disc.Skull;
                if (lost == Disc.Heart) c.hearts--;
                else c.hasSkull = false;
                c.lostAnyDisc = true;
                Log.Add(Challenger == Side.Player
                    ? $"You lose a disc for good: a {Name(lost)}. {c.Discs} left."
                    : $"Jev loses a disc for good (you don't see which). {c.Discs} left.");
            }

            History.Add(new RoundRecord
            {
                game = GameNumber,
                round = Round,
                starter = Starter,
                playerStackTopFirst = Player.TopFirst,
                jevStackTopFirst = Jev.TopFirst,
                moves = new List<Move>(Moves),
                challenger = Challenger,
                bid = CurrentBid,
                made = made,
                hitOwnSkull = hitOwnSkull,
                winner = RoundWinner,
            });

            if (c.points >= PointsToWin || c.Discs == 0)
            {
                GameWinner = c.points >= PointsToWin ? Challenger : Other(Challenger);
                if (GameWinner == Side.Player) PlayerGames++;
                else JevGames++;
                CurrentPhase = Phase.GameOver;
                Log.Add(c.Discs == 0
                    ? $"{Name(Challenger)} {(Challenger == Side.Player ? "have" : "has")} no discs left. {(GameWinner == Side.Player ? "You win" : "Jev wins")} the game!"
                    : $"{(GameWinner == Side.Player ? "You win" : "Jev wins")} the game!");
            }
            else
            {
                Starter = Challenger; // the challenger starts the next round
                CurrentPhase = Phase.RoundOver;
            }
        }

        // ------------------------------------------------------------------
        // Helpers

        public static Side Other(Side s) => s == Side.Player ? Side.Jev : Side.Player;
        public static string Name(Side s) => s == Side.Player ? "You" : "Jev";
        public static string Name(Disc d) => d == Disc.Heart ? "heart" : "skull";
        static string Verb(Side s) => s == Side.Player ? "" : "s";

        /// <summary>"Player stacks a heart, Jev stacks, Player bids 2, Jev passes". Hidden discs show as just "stacks".</summary>
        public static string DescribeMoves(IEnumerable<Move> moves, bool showPlayerDiscs, bool showJevDiscs) =>
            string.Join(", ", moves.Select(m =>
            {
                string who = m.by == Side.Player ? "Player" : "Jev";
                bool show = m.by == Side.Player ? showPlayerDiscs : showJevDiscs;
                return m.kind switch
                {
                    MoveKind.Place => show ? $"{who} stacks a {Name(m.disc)}" : $"{who} stacks",
                    MoveKind.Bid => $"{who} bids {m.bid}",
                    _ => $"{who} passes",
                };
            }));
    }
}
