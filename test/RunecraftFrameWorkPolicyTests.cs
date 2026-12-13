namespace RunecraftHelper.Tests;

using Xunit;

public sealed class RunecraftFrameWorkPolicyTests
{
    [Fact]
    public void LockedRecipeHighlightDoesNotRequireLocalizedRewardTableScan()
    {
        Assert.False(RunecraftFrameWorkPolicy.NeedsLocalizedRewardMap(
            showMonolithRewards: false,
            showDebugWindow: false));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RewardAndDebugWindowsRequireLocalizedRewardNames(bool showRewards, bool showDebug)
    {
        Assert.True(RunecraftFrameWorkPolicy.NeedsLocalizedRewardMap(showRewards, showDebug));
    }

    [Fact]
    public void LargeRewardIndexResumesAcrossFramesWithoutSkippingRows()
    {
        var indexed = new List<int>();
        using var scan = IndexRows().GetEnumerator();

        Assert.True(RunecraftFrameWorkPolicy.AdvanceScan(scan));
        Assert.InRange(indexed.Count, 1, 128);
        while (RunecraftFrameWorkPolicy.AdvanceScan(scan)) { }

        Assert.Equal(Enumerable.Range(0, 257), indexed);

        IEnumerable<ValueTuple> IndexRows()
        {
            for (int row = 0; row < 257; row++)
            {
                indexed.Add(row);
                yield return default;
            }
        }
    }
}
