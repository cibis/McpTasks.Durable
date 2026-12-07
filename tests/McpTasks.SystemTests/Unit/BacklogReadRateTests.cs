using McpTasks.SystemTests.Infrastructure;
using Xunit;

namespace McpTasks.SystemTests.Unit;

[Trait("Category", "Unit")]
[Trait("Req", "PRO-017")]
public sealed class BacklogReadRateTests
{
    [Theory]
    [InlineData(499.9, true)]
    [InlineData(500.0, false)]
    [InlineData(612.0, false)]
    public void Passes_MeanAroundLimit_JudgesOnTheMean(double mean, bool expected)
    {
        Assert.Equal(expected, BacklogReadRate.Passes(mean));
    }

    [Fact]
    public void Passes_HighMaximumWithLowMean_Passes()
    {
        int[] perSecond = [100, 100, 900, 100, 100, 100, 100, 100, 100, 100];

        Assert.True(BacklogReadRate.Passes(perSecond.Average()));
    }
}
