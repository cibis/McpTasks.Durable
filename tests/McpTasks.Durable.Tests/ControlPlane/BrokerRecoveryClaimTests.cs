using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

/// <summary>
/// Broker mode: the one claim, at once, after the broker answers again following a failure, because a
/// wake-up may have been lost meanwhile (CTL-054 c). It stays due until a claim is possible (CTL-023).
/// </summary>
public sealed class BrokerRecoveryClaimTests
{
    private const int _timeout = 90_000;

    private static readonly string[] _tools = ["echo", "report"];

    private static ControlPlaneHarness NewPlane(Action<DurableTasksOptions>? configure = null) =>
        new(configure, broker: time => new InMemorySignalBroker(time));

    private static ClaimResult Tasks(int count) =>
        new(true, [.. Enumerable.Range(0, count).Select(i => new ClaimedTask(Guid.NewGuid(), new byte[] { 1 }, "echo", "1"))]);

    /// <summary>Starts, waits for the subscription and a receive in flight, and lets one broker call fail.</summary>
    private static async Task FailReceiveAsync(ControlPlaneHarness plane)
    {
        await plane.StartActiveAsync();
        await plane.RunUntilAsync(
            () => plane.InMemoryBroker.IsSubscribed(plane.State.InstanceId) && plane.InMemoryBroker.ReceiveCalls >= 1,
            TimeSpan.FromSeconds(10),
            "the subscription and a receive");
        await FailOneCallAsync(plane);
    }

    private static async Task FailOneCallAsync(ControlPlaneHarness plane)
    {
        // The receive in flight checks for the outage only when its wait (at most 5 s) ends, so the
        // outage lasts longer than that, and stays under the 30 s of CTL-055.
        plane.InMemoryBroker.Outage = true;
        await plane.RunForAsync(TimeSpan.FromSeconds(6));
        Assert.NotEmpty(plane.InMemoryBroker.Failures);
        plane.InMemoryBroker.Outage = false;
    }

    /// <summary>Starts while every broker call fails, and ends the failure once subscribe has failed.</summary>
    private static async Task FailSubscribeAsync(ControlPlaneHarness plane)
    {
        plane.InMemoryBroker.Outage = true;
        await plane.StartActiveAsync();
        await plane.RunUntilAsync(() => plane.InMemoryBroker.Failures.Count > 0, TimeSpan.FromSeconds(10), "a failed subscribe");
        Assert.False(plane.InMemoryBroker.IsSubscribed(plane.State.InstanceId));
        plane.InMemoryBroker.Outage = false;
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    [Trait("Req", "CTL-053")]
    public async Task Recovery_ReceiveFailedOnceAndNoWork_ClaimsExactlyOnceWithoutAWakeUp()
    {
        await using var plane = NewPlane();
        await FailReceiveAsync(plane);
        Assert.Equal(0, plane.Log.Count(Calls.Claim));

        await plane.RunUntilAsync(() => plane.Log.Count(Calls.Claim) >= 1, TimeSpan.FromSeconds(15), "the claim after recovery");
        await plane.RunForAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, plane.Log.Count(Calls.Claim));
        Assert.Empty(plane.InMemoryBroker.Taken);
        Assert.Empty(plane.InMemoryBroker.Announced);
        Assert.Equal(_tools, plane.Log.Of(Calls.Claim)[0].Argument<string[]>(2).Order());
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    public async Task Recovery_ReceiveFailedOnceAndTheClaimReturnedAsManyAsAsked_ClaimsAgainAtOnceUntilOneReturnsFewer()
    {
        var claims = 0;
        await using var plane = NewPlane();
        plane.Provider.OnClaim = max => Interlocked.Increment(ref claims) <= 2 ? Tasks(max) : new ClaimResult(true, []);
        await FailReceiveAsync(plane);

        await plane.RunUntilAsync(() => Volatile.Read(ref claims) >= 3, TimeSpan.FromSeconds(15), "three claims");
        await plane.RunForAsync(TimeSpan.FromSeconds(30));

        var calls = plane.Log.Of(Calls.Claim);
        Assert.Equal(3, calls.Count);
        Assert.Equal(calls[0].At, calls[2].At);
        Assert.Empty(plane.InMemoryBroker.Taken);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    [Trait("Req", "CTL-053")]
    public async Task Recovery_SubscribeFailedThenSucceeds_ClaimsWithoutAWakeUp()
    {
        await using var plane = NewPlane();
        await FailSubscribeAsync(plane);

        await plane.RunUntilAsync(() => plane.Log.Count(Calls.Claim) >= 1, TimeSpan.FromSeconds(20), "the claim after the subscription");
        await plane.RunForAsync(TimeSpan.FromSeconds(30));

        Assert.True(plane.InMemoryBroker.IsSubscribed(plane.State.InstanceId));
        Assert.Equal(1, plane.Log.Count(Calls.Claim));
        Assert.Empty(plane.InMemoryBroker.Taken);
        Assert.Empty(plane.InMemoryBroker.Announced);
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    [Trait("Req", "CTL-023")]
    [InlineData("running slots full")]
    [InlineData("waiting slots full")]
    [InlineData("answer waits for a slot")]
    [InlineData("no tools")]
    public async Task Recovery_SubscribeFailedAndNoClaimPossible_ClaimsNothingUntilItIsThenWithoutAWakeUp(string reason)
    {
        await using var plane = NewPlane(o =>
        {
            o.MaxConcurrentTasks = 2;
            o.MaxWaitingTasks = 2;
        });
        switch (reason)
        {
            case "running slots full":
                plane.Slots.RunningCount = 2;
                break;
            case "waiting slots full":
                plane.Slots.WaitingCount = 2;
                break;
            case "answer waits for a slot":
                plane.Slots.AnswersWaitingForSlot = 1;
                break;
            default:
                plane.Catalog.ToolNames = [];
                break;
        }

        await FailSubscribeAsync(plane);
        await plane.RunUntilAsync(
            () => plane.InMemoryBroker.IsSubscribed(plane.State.InstanceId), TimeSpan.FromSeconds(20), "the subscription");
        await plane.RunForAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, plane.Log.Count(Calls.Claim));

        switch (reason)
        {
            case "running slots full":
                plane.Slots.RunningCount = 0;
                break;
            case "waiting slots full":
                plane.Slots.WaitingCount = 0;
                break;
            case "answer waits for a slot":
                plane.Slots.AnswersWaitingForSlot = 0;
                break;
            default:
                plane.Catalog.ToolNames = _tools;
                break;
        }

        await plane.RunUntilAsync(() => plane.Log.Count(Calls.Claim) >= 1, TimeSpan.FromSeconds(120), "the claim once possible");
        await plane.RunForAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, plane.Log.Count(Calls.Claim));
        Assert.Empty(plane.InMemoryBroker.Taken);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    [Trait("Req", "CTL-023")]
    public async Task Recovery_ReceiveFailedAndNoFreeSlotAfterwards_ClaimsNothingUntilASlotFrees()
    {
        await using var plane = NewPlane(o => o.MaxConcurrentTasks = 1);
        await plane.StartActiveAsync();
        await plane.RunUntilAsync(
            () => plane.InMemoryBroker.IsSubscribed(plane.State.InstanceId) && plane.InMemoryBroker.ReceiveCalls >= 1,
            TimeSpan.FromSeconds(10),
            "the subscription and a receive");
        plane.Slots.RunningCount = 1;
        await FailOneCallAsync(plane);

        await plane.RunForAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, plane.Log.Count(Calls.Claim));

        plane.Slots.RunningCount = 0;
        await plane.RunUntilAsync(() => plane.Log.Count(Calls.Claim) >= 1, TimeSpan.FromSeconds(120), "the claim once a slot is free");
        await plane.RunForAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, plane.Log.Count(Calls.Claim));
        Assert.Empty(plane.InMemoryBroker.Taken);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    public async Task Recovery_NoFailureAndNoWakeUp_ClaimsNothing()
    {
        await using var plane = NewPlane();
        await plane.StartActiveAsync();
        await plane.RunUntilAsync(
            () => plane.InMemoryBroker.IsSubscribed(plane.State.InstanceId), TimeSpan.FromSeconds(10), "the subscription");

        await plane.RunForAsync(TimeSpan.FromSeconds(60));

        Assert.Empty(plane.InMemoryBroker.Failures);
        Assert.Equal(0, plane.Log.Count(Calls.Claim));
        Assert.Empty(plane.InMemoryBroker.Taken);
    }
}
