namespace McpTasks.Sample.Server.Tests;

public sealed class BusyMarkerTests
{
    [Theory]
    [Trait("Req", "REF-048")]
    [InlineData(0, 0, 0)]
    public void IsBusy_AllZero_ReturnsFalse(long running, long waiting, long queueDepth)
        => Assert.False(BusyMarker.IsBusy(running, waiting, queueDepth));

    [Theory]
    [Trait("Req", "REF-048")]
    [InlineData(1, 0, 0)]
    [InlineData(0, 1, 0)]
    [InlineData(0, 0, 1)]
    [InlineData(5, 0, 0)]
    [InlineData(0, 5, 0)]
    [InlineData(0, 0, 5)]
    public void IsBusy_OneValueAboveZero_ReturnsTrue(long running, long waiting, long queueDepth)
        => Assert.True(BusyMarker.IsBusy(running, waiting, queueDepth));

    [Fact]
    [Trait("Req", "REF-048")]
    public void IsBusy_OnlyWaitingTasks_ReturnsTrue()
        => Assert.True(BusyMarker.IsBusy(0, 3, 0));

    [Theory]
    [Trait("Req", "REF-048")]
    [InlineData(1, 1, 0)]
    [InlineData(1, 0, 1)]
    [InlineData(0, 1, 1)]
    [InlineData(1, 1, 1)]
    public void IsBusy_Combinations_ReturnsTrue(long running, long waiting, long queueDepth)
        => Assert.True(BusyMarker.IsBusy(running, waiting, queueDepth));

    [Theory]
    [Trait("Req", "REF-048")]
    [InlineData(-5, 0, 0)]
    [InlineData(0, -5, 0)]
    [InlineData(0, 0, -5)]
    [InlineData(-1, -1, -1)]
    [InlineData(long.MinValue, long.MinValue, long.MinValue)]
    public void IsBusy_NegativeValuesOnly_ReturnsFalse(long running, long waiting, long queueDepth)
        => Assert.False(BusyMarker.IsBusy(running, waiting, queueDepth));

    [Theory]
    [Trait("Req", "REF-048")]
    [InlineData(-5, 1, 0)]
    [InlineData(-5, 0, 1)]
    [InlineData(1, -5, 0)]
    [InlineData(0, -5, 1)]
    [InlineData(1, 0, -5)]
    [InlineData(0, 1, -5)]
    [InlineData(-5, -5, 1)]
    public void IsBusy_NegativeValueWithPositiveValue_ReturnsTrue(long running, long waiting, long queueDepth)
        => Assert.True(BusyMarker.IsBusy(running, waiting, queueDepth));

    [Theory]
    [Trait("Req", "REF-048")]
    [InlineData(long.MaxValue, 0, 0)]
    [InlineData(0, long.MaxValue, 0)]
    [InlineData(0, 0, long.MaxValue)]
    [InlineData(long.MaxValue, long.MaxValue, long.MaxValue)]
    public void IsBusy_MaxValue_ReturnsTrue(long running, long waiting, long queueDepth)
        => Assert.True(BusyMarker.IsBusy(running, waiting, queueDepth));
}
