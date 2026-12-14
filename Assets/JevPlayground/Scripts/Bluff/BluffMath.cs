using System;
using System.Collections.Generic;

namespace JevPlayground
{
    /// <summary>
    /// Skull odds from Jev's side. Jev knows its own stack; for the player's stack it has a read:
    /// a probability for where their skull is, index 0 = not in their stack, k = k-th disc from the top.
    /// A challenger flips their own stack from the top first, then the opponent's from the top.
    /// </summary>
    public static class BluffMath
    {
        /// <summary>True when the first <paramref name="count"/> discs (top first) are all hearts.</summary>
        public static bool TopClear(List<Disc> topFirst, int count)
        {
            for (int i = 0; i < count && i < topFirst.Count; i++)
                if (topFirst[i] == Disc.Skull) return false;
            return true;
        }

        /// <summary>Chance the player's top <paramref name="count"/> discs are all hearts, under Jev's read.</summary>
        public static float PlayerTopClear(float[] read, int count)
        {
            float p = read[0];
            for (int k = count + 1; k < read.Length; k++) p += read[k];
            return p;
        }

        /// <summary>Chance Jev makes <paramref name="bid"/> as challenger.</summary>
        public static float JevMakes(int bid, List<Disc> jevTopFirst, float[] read)
        {
            if (!TopClear(jevTopFirst, Math.Min(bid, jevTopFirst.Count))) return 0f;
            int fromPlayer = bid - jevTopFirst.Count;
            return fromPlayer <= 0 ? 1f : PlayerTopClear(read, fromPlayer);
        }

        /// <summary>Chance the player makes <paramref name="bid"/> as challenger.</summary>
        public static float PlayerMakes(int bid, List<Disc> jevTopFirst, float[] read)
        {
            int playerStack = read.Length - 1;
            int fromJev = bid - playerStack;
            if (fromJev > 0 && !TopClear(jevTopFirst, fromJev)) return 0f;
            return PlayerTopClear(read, Math.Min(bid, playerStack));
        }
    }
}
