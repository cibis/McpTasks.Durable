using System.Data;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

/// <summary>
/// Broker mode: the 500 ms hold of a claim after a wake-up, the follow-up claims of a full claim and the
/// one connection of a chain (CTL-054 a, b).
/// </summary>
public sealed class BrokerClaimHoldTests
{
    private const int _timeout = 90_000;

    private static readonly TimeSpan _hold = TimeSpan.FromMilliseconds(500);

    private static readonly string[] _tools = ["echo", "report"];

    private static ControlPlaneHarness NewPlane(Action<DurableTasksOptions>? configure = null) =>
        new(configure, broker: time => new InMemorySignalBroker(time));

    private static ClaimResult Tasks(int count) =>
        new(true, [.. Enumerable.Range(0, count).Select(_ => new ClaimedTask(Guid.NewGuid(), new byte[] { 1 }, "echo", "1"))]);

    private static async Task ReadyAsync(ControlPlaneHarness plane)
    {
        await plane.StartActiveAsync();
        await plane.RunUntilAsync(
            () => plane.InMemoryBroker.IsSubscribed(plane.State.InstanceId) && plane.InMemoryBroker.ReceiveCalls >= 1,
            TimeSpan.FromSeconds(10),
            "the subscription and a receive");
        await plane.SettleAsync();
    }

    private static Task WakeAsync(ControlPlaneHarness plane) =>
        plane.InMemoryBroker.AnnounceWorkAsync(new McpTaskWork("echo"), TestContext.Current.CancellationToken);

    /// <summary>One wake-up and the claim it causes; returns the claim's timestamp.</summary>
    private static async Task<long> FirstClaimAsync(ControlPlaneHarness plane)
    {
        await WakeAsync(plane);
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Claim) >= 1, "the first claim");
        await plane.SettleAsync();
        return plane.Log.Of(Calls.Claim)[0].At;
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    public async Task Hold_WakeUpTaken499MsAfterTheLastClaimStarted_IsClaimedOnlyAt500Ms()
    {
        await using var plane = NewPlane();
        await ReadyAsync(plane);
        var first = await FirstClaimAsync(plane);

        await plane.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        await WakeAsync(plane);
        await plane.SettleAsync();
        await plane.AdvanceAsync(TimeSpan.FromMilliseconds(399));
        Assert.Equal(1, plane.Log.Count(Calls.Claim));

        await plane.AdvanceAsync(TimeSpan.FromMilliseconds(1));
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Claim) >= 2, "the claim at the end of the hold");

        Assert.InRange(
            plane.Between(first, plane.Log.Of(Calls.Claim)[1].At), _hold, _hold + TimeSpan.FromMilliseconds(1));
        await plane.RunForAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, plane.Log.Count(Calls.Claim));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    public async Task Hold_WakeUpTakenAtOnce499MsAfterTheLastClaim_IsHeldForOneMillisecond()
    {
        await using var plane = NewPlane();
        await ReadyAsync(plane);
        var first = await FirstClaimAsync(plane);

        await plane.AdvanceAsync(TimeSpan.FromMilliseconds(499));
        await WakeAsync(plane);
        await plane.SettleAsync();
        Assert.Equal(1, plane.Log.Count(Calls.Claim));

        await plane.AdvanceAsync(TimeSpan.FromMilliseconds(1));
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Claim) >= 2, "the claim after the hold");
        Assert.InRange(
            plane.Between(first, plane.Log.Of(Calls.Claim)[1].At), _hold, _hold + TimeSpan.FromMilliseconds(1));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    public async Task Hold_WakeUpTaken500MsAfterTheLastClaimStarted_IsClaimedAtOnce()
    {
        await using var plane = NewPlane();
        await ReadyAsync(plane);
        var first = await FirstClaimAsync(plane);

        await plane.AdvanceAsync(_hold);
        await WakeAsync(plane);
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Claim) >= 2, "the claim at once");

        Assert.InRange(
            plane.Between(first, plane.Log.Of(Calls.Claim)[1].At), _hold, _hold + TimeSpan.FromMilliseconds(1));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    public async Task Hold_NoClaimBefore_ClaimsAtOnce()
    {
        await using var plane = NewPlane();
        await ReadyAsync(plane);

        await WakeAsync(plane);
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Claim) >= 1, "the claim at once");

        Assert.Equal(plane.Now, plane.Log.Of(Calls.Claim)[0].At);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    public async Task Hold_WakeUpTakenWhileHeld_IsCoveredByTheOneClaimAfterIt()
    {
        await using var plane = NewPlane();
        await ReadyAsync(plane);
        await FirstClaimAsync(plane);

        await plane.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        await WakeAsync(plane);
        await plane.SettleAsync();
        await plane.RunForAsync(TimeSpan.FromSeconds(1));
        var claims = plane.Log.Count(Calls.Claim);
        await plane.RunForAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(2, claims);
        Assert.Equal(2, plane.Log.Count(Calls.Claim));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    public async Task Hold_ClaimAfterItTakesEverythingQueuedUpToTheLimit()
    {
        await using var plane = NewPlane();
        await ReadyAsync(plane);
        await FirstClaimAsync(plane);

        await plane.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        await WakeAsync(plane);
        await plane.SettleAsync();
        await plane.AdvanceAsync(TimeSpan.FromMilliseconds(400));
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Claim) >= 2, "the claim after the hold");

        var claim = plane.Log.Of(Calls.Claim)[1];
        Assert.Equal(plane.Options.ClaimBatchSize, claim.Argument<int>(3));
        Assert.Equal(_tools, claim.Argument<string[]>(2).Order());
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    public async Task Hold_StatisticsRequestedWhileHeld_IsServedWithoutMovingTheClockAndTheClaimStaysHeld()
    {
        await using var plane = NewPlane();
        await ReadyAsync(plane);
        await FirstClaimAsync(plane);
        await plane.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        await WakeAsync(plane);
        await plane.SettleAsync();

        _ = plane.Statistics.TryGetLatest(out _, out _);
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Statistics) == 1, "the refresh during the hold");
        await plane.SettleAsync();
        Assert.Equal(1, plane.Log.Count(Calls.Claim));

        await plane.AdvanceAsync(TimeSpan.FromMilliseconds(400));
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Claim) >= 2, "the claim after the hold");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    public async Task Hold_StopWhileHeld_EndsTheHoldWithoutMovingTheClock()
    {
        await using var plane = NewPlane();
        await ReadyAsync(plane);
        await FirstClaimAsync(plane);
        await plane.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        await WakeAsync(plane);
        await plane.SettleAsync();

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        try
        {
            await plane.StopAsync(cancelled.Token).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The host's shutdown token was already cancelled.
        }

        Assert.Equal(1, plane.Log.Count(Calls.Claim));
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    [Trait("Req", "CTL-024")]
    [InlineData(16, 50, 16)]
    [InlineData(5, 50, 5)]
    [InlineData(16, 3, 3)]
    [InlineData(1, 50, 1)]
    public async Task FollowUp_ClaimAsksForTheMinimumOfFreeSlotsAndBatchSize(int batch, int slots, int expected)
    {
        await using var plane = NewPlane(o =>
        {
            o.ClaimBatchSize = batch;
            o.MaxConcurrentTasks = slots;
        });
        var claims = 0;
        plane.Provider.OnClaim = max => Interlocked.Increment(ref claims) == 1 ? Tasks(max) : new ClaimResult(true, []);
        await ReadyAsync(plane);

        await WakeAsync(plane);
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Claim) >= 2, "the follow-up claim");

        var calls = plane.Log.Of(Calls.Claim);
        Assert.Equal(expected, calls[0].Argument<int>(3));
        Assert.Equal(expected, calls[1].Argument<int>(3));
        Assert.Equal(calls[0].At, calls[1].At);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    public async Task FollowUp_ClaimReturnedOneFewerThanAsked_EndsTheChain()
    {
        await using var plane = NewPlane();
        plane.Provider.OnClaim = max => Tasks(max - 1);
        await ReadyAsync(plane);

        await WakeAsync(plane);
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Claim) >= 1, "the claim");
        await plane.RunForAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(1, plane.Log.Count(Calls.Claim));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    public async Task FollowUp_FullClaimWithinTheHoldOfTheLastClaim_IsNeverHeld()
    {
        await using var plane = NewPlane();
        var claims = 0;
        plane.Provider.OnClaim = max => Interlocked.Increment(ref claims) <= 5 ? Tasks(max) : new ClaimResult(true, []);
        await ReadyAsync(plane);

        await WakeAsync(plane);
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Claim) >= 6, "six claims without moving the clock");

        Assert.All(plane.Log.Of(Calls.Claim), c => Assert.Equal(plane.Log.Of(Calls.Claim)[0].At, c.At));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    [Trait("Req", "CTL-023")]
    public async Task FollowUp_FullClaimThenNoFreeSlot_StaysDueUntilASlotIsFreeAndIsNotHeld()
    {
        await using var plane = NewPlane(o => o.MaxConcurrentTasks = 2);
        var claims = 0;
        plane.Provider.OnClaim = max =>
        {
            if (Interlocked.Increment(ref claims) == 1)
            {
                plane.Slots.RunningCount = 2;
                return Tasks(max);
            }

            return new ClaimResult(true, []);
        };
        await ReadyAsync(plane);

        await WakeAsync(plane);
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Claim) >= 1, "the full claim");
        await plane.RunForAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, plane.Log.Count(Calls.Claim));

        plane.Slots.RunningCount = 0;
        var freed = plane.Now;
        await plane.RunUntilAsync(() => plane.Log.Count(Calls.Claim) >= 2, TimeSpan.FromSeconds(10), "the claim once a slot is free");

        Assert.InRange(plane.Between(freed, plane.Log.Of(Calls.Claim)[1].At), TimeSpan.Zero, TimeSpan.FromSeconds(1));
        Assert.Single(plane.InMemoryBroker.Taken);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    public async Task Chain_ClaimAndItsFollowUps_UseOneConnectionClosedWhenTheChainEnds()
    {
        await using var plane = NewPlane();
        var claims = 0;
        plane.Provider.OnClaim = max => Interlocked.Increment(ref claims) <= 3 ? Tasks(max) : new ClaimResult(true, []);
        await ReadyAsync(plane);

        await WakeAsync(plane);
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Claim) >= 4, "the chain");
        await plane.SettleAsync();

        var calls = plane.Log.Of(Calls.Claim);
        var connection = calls[0].Argument<System.Data.Common.DbConnection>(0);
        Assert.All(calls, c => Assert.Same(connection, c.Argument<System.Data.Common.DbConnection>(0)));
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    public async Task Chain_NextChainAfterAWakeUp_OpensAConnectionOfItsOwnAndNoneIsHeldWhileWaiting()
    {
        await using var plane = NewPlane();
        await ReadyAsync(plane);
        await FirstClaimAsync(plane);
        var first = plane.Log.Of(Calls.Claim)[0].Argument<System.Data.Common.DbConnection>(0);
        Assert.Equal(ConnectionState.Closed, first.State);

        await plane.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        await WakeAsync(plane);
        await plane.SettleAsync();
        Assert.Equal(ConnectionState.Closed, first.State);
        await plane.AdvanceAsync(TimeSpan.FromMilliseconds(400));
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Claim) >= 2, "the second claim");

        Assert.NotSame(first, plane.Log.Of(Calls.Claim)[1].Argument<System.Data.Common.DbConnection>(0));
    }
}
