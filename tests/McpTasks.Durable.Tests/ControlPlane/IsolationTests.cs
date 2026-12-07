using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

public sealed class IsolationTests
{
    private const int _timeout = 60_000;

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-001")]
    public async Task Heartbeat_RegistrationAndLaterBeats_AreSynchronousCallsOutsideTheThreadPool()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();

        await plane.RunUntilMoreAsync(Calls.Heartbeat, 3);

        var calls = plane.Log.Of(Calls.OpenHeartbeatConnection, Calls.Register, Calls.Heartbeat);
        Assert.All(calls, call => Assert.False(call.OnThreadPool, $"{call.Name} ran on a pool thread."));
        Assert.Empty(plane.Log.Of(Calls.HeartbeatAsync));
        Assert.DoesNotContain(
            plane.Log.Of(Calls.OpenConnection),
            call => call.Argument<FakeDbConnection>(0).Plane == ConnectionPlane.Heartbeat);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-001")]
    public async Task Heartbeat_RegistrationAndLaterBeats_UseOneDedicatedConnection()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();

        await plane.RunUntilMoreAsync(Calls.Heartbeat, 3);

        var opened = Assert.Single(plane.Log.Of(Calls.OpenHeartbeatConnection));
        var dedicated = opened.Argument<FakeDbConnection>(0);
        Assert.All(
            plane.Log.Of(Calls.Register, Calls.Heartbeat),
            call => Assert.Same(dedicated, call.Argument<FakeDbConnection>(0)));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-001")]
    public async Task Watchdog_FencingWhileAHeartbeatHangs_ActsOutsideTheThreadPool()
    {
        await using var plane = new ControlPlaneHarness();
        var gate = plane.NewGate();
        plane.Provider.OnHeartbeat = _ =>
        {
            gate.Wait();
            return 1;
        };
        await plane.StartActiveAsync();

        await plane.RunUntilAsync(
            () => plane.Log.Count(Calls.CancelAll) > 0, TimeSpan.FromSeconds(90), "the fence");

        Assert.False(plane.Log.Of(Calls.CancelAll)[0].OnThreadPool);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-001")]
    public async Task Watchdog_RegistrationCallNeverReturns_KeepsTicking()
    {
        await using var plane = new ControlPlaneHarness();
        var gate = plane.NewGate();
        plane.Control.OnRegister = _ => gate.Wait();
        await plane.StartAsync();
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Register) == 1, "the registration to begin");
        var blockedAt = plane.Now;

        await plane.RunForAsync(TimeSpan.FromSeconds(20));

        await plane.WaitForAsync(
            () => plane.State.HeartbeatThreadLastTick >= plane.After(blockedAt, TimeSpan.FromSeconds(14)),
            "a watchdog tick during the blocked registration");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-001")]
    public async Task InstanceLoop_Statements_UseConnectionsOfTheInstanceLoopPlane()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();

        await plane.RunForAsync(TimeSpan.FromSeconds(12));

        var calls = plane.Log.Of(Calls.Poll, Calls.Claim, Calls.Statistics);
        Assert.Contains(calls, c => c.Name == Calls.Poll);
        Assert.Contains(calls, c => c.Name == Calls.Claim);
        Assert.Contains(calls, c => c.Name == Calls.Statistics);
        Assert.All(
            calls,
            c => Assert.Equal(ConnectionPlane.InstanceLoop, c.Argument<FakeDbConnection>(0).Plane));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-001")]
    public async Task LeaderDuties_Statements_UseConnectionsOfTheLeaderPlane()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();

        await plane.RunForAsync(TimeSpan.FromSeconds(75), TimeSpan.FromMilliseconds(500));

        var calls = plane.Log.Of(
            Calls.IsLeader,
            Calls.MarkDeadInstances,
            Calls.Sweep,
            Calls.Expire,
            Calls.DeleteDeadInstances,
            Calls.DeleteDueFinishedTasks);
        Assert.Contains(calls, c => c.Name == Calls.IsLeader);
        Assert.Contains(calls, c => c.Name == Calls.MarkDeadInstances);
        Assert.Contains(calls, c => c.Name == Calls.DeleteDueFinishedTasks);
        Assert.All(
            calls,
            c => Assert.Equal(ConnectionPlane.Leader, c.Argument<FakeDbConnection>(0).Plane));
    }
}
