using System;
using System.Collections.Generic;
using System.Linq;

namespace AiNative.Save.Tools
{
    public enum SampleSource { Gameplay, Constructed, Invalid }

    public static class SaveBatch
    {
        public static IEnumerable<int> Mutations(uint seed, int samples, int maximum)
        {
            if (samples < 0 || maximum < 1)
            { throw new ArgumentOutOfRangeException(); }
            uint state = seed == 0 ? 1u : seed;
            for (int i = 0; i < samples; i++)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                yield return (int)(state % (uint)maximum);
            }
        }

        // For small fixture sets. Cover every feasible pair of values in stable input order.
        public static IEnumerable<int[]> Combinations(int[][] choices, Predicate<int[]> allowed, bool pairwise)
        {
            if (choices.Length < 2 || choices.Any(c => c.Length == 0))
            { throw new ArgumentException(nameof(choices)); }
            var seen = new HashSet<(int, int, int, int)>();
            var indices = new int[choices.Length];
            while (true)
            {
                int[] row = choices.Select((values, i) => values[indices[i]]).ToArray();
                if (allowed(row))
                {
                    bool added = false;
                    for (int a = 0; a < row.Length; a++)
                    {
                        for (int b = a + 1; b < row.Length; b++)
                        { added |= seen.Add((a, row[a], b, row[b])); }
                    }
                    if (!pairwise || added)
                    { yield return row; }
                }
                int index = indices.Length - 1;
                while (index >= 0 && ++indices[index] == choices[index].Length)
                { indices[index--] = 0; }
                if (index < 0)
                { yield break; }
            }
        }
    }
}
