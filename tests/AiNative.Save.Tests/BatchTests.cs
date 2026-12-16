using System.Linq;
using AiNative.Save.Tools;
using Xunit;

namespace AiNative.Save.Tests;

public class BatchTests
{
    [Fact]
    public void EveryFeasiblePairIsCoveredAndMutationsReplay()
    {
        int[][] dimensions = { new[] { 1, 2 }, new[] { 0, 7, 12 }, new[] { 0, 12, 15 } };
        var pairs = SaveBatch.Combinations(dimensions, row => row[1] <= row[2], true).ToArray();
        var all = SaveBatch.Combinations(dimensions, row => row[1] <= row[2], false).ToArray();
        Assert.NotEmpty(pairs);
        Assert.True(pairs.Length < all.Length);
        foreach (int[] row in all)
        {
            Assert.Contains(pairs, other => row[0] == other[0] && row[1] == other[1]);
            Assert.Contains(pairs, other => row[0] == other[0] && row[2] == other[2]);
            Assert.Contains(pairs, other => row[1] == other[1] && row[2] == other[2]);
        }
        Assert.All(pairs, row => Assert.True(row[1] <= row[2]));
        Assert.Equal(SaveBatch.Mutations(42, 32, 100).ToArray(), SaveBatch.Mutations(42, 32, 100).ToArray());
    }
}
