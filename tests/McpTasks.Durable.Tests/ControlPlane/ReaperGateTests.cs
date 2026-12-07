using McpTasks.Durable.Tests.Fakes;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

public sealed class ReaperGateTests
{
    private const int _timeout = 60_000;

    private static readonly TimeSpan _heartbeatWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _reconnectGrace = TimeSpan.FromSeconds(10);

    private static readonly string[] _reaperStatements =
        [Calls.MarkDeadInstances, Calls.Sweep, Calls.Expire, Calls.DeleteDeadInstances];

    private static IReadOnlyList<Call> Reaper(ControlPlaneHarness plane) => plane.Log.Of(_reaperStatements);

    private static Task RunUntilReapingAsync(ControlPlaneHarness plane) =>
        plane.RunUntilMoreAsync(Calls.MarkDeadInstances, 1);

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-031")]
    public async Task Reaper_AfterStart_WaitsTheReconnectGraceFromTheFirstLeaderCheck()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();

        await RunUntilReapingAsync(plane);

        var check = plane.Log.Of(Calls.IsLeader)[0];
        var first = Reaper(plane)[0];
        // The latest first run: the grace, one longest reaper interval and one step of slack.
        Assert.InRange(
            plane.Between(check.At, first.At),
            _reconnectGrace,
            _reconnectGrace + TimeSpan.FromSeconds(7));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-031")]
    public async Task Reaper_WhileBothConditionsHold_RunsEveryReaperInterval()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        await RunUntilReapingAsync(plane);

        await plane.RunForAsync(TimeSpan.FromSeconds(60));

        var runs = plane.Log.Of(Calls.MarkDeadInstances);
        var gaps = runs.Zip(runs.Skip(1), (a, b) => plane.Between(a.At, b.At)).ToList();
        Assert.True(gaps.Count >= 9, $"Only {runs.Count} reaper runs in 60 s.");
        // 5 s +- 20 %, plus the leader tick and the step of the test clock.
        Assert.All(
            gaps,
            gap => Assert.InRange(gap, TimeSpan.FromSeconds(3.75), TimeSpan.FromSeconds(6.75)));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-031")]
    public async Task Reaper_OwnHeartbeatOlderThanTheWindow_RunsNoStatementUntilItSucceedsAgain()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        await RunUntilReapingAsync(plane);
        plane.Provider.OnHeartbeat = _ => throw new FakeDbException();
        await plane.SettleAsync();
        var lastSuccess = Assert.NotNull(plane.State.LastHeartbeatStart);

        await plane.RunForAsync(TimeSpan.FromSeconds(40));

        // A call is recorded after the instance checked, by which time the clock may have moved a step.
        var limit = plane.After(lastSuccess, _heartbeatWindow + ControlPlaneHarness.Step);
        Assert.All(
            Reaper(plane),
            call => Assert.True(
                call.At <= limit,
                $"{call.Name} ran {plane.Between(lastSuccess, call.At)} after the last heartbeat started."));

        plane.Provider.OnHeartbeat = _ => 1;
        await RunUntilReapingAsync(plane);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-031")]
    public async Task Reaper_HeartbeatWindow_CountsFromTheStartOfTheHeartbeat()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        await RunUntilReapingAsync(plane);

        // The next heartbeat takes 12 s and succeeds; no later one does.
        var gate = plane.NewGate();
        var beats = 0;
        plane.Provider.OnHeartbeat = _ =>
        {
            if (Interlocked.Increment(ref beats) > 1)
            {
                throw new FakeDbException();
            }

            gate.Wait();
            return 1;
        };
        await plane.RunUntilAsync(() => Volatile.Read(ref beats) == 1, TimeSpan.FromSeconds(10), "a heartbeat");
        var heartbeat = plane.Log.Of(Calls.Heartbeat)[^1];
        var previous = Assert.NotNull(plane.State.LastHeartbeatStart);
        await plane.RunForAsync(TimeSpan.FromSeconds(12));
        gate.Release();
        var start = await plane.RecordedStartAsync(previous, heartbeat);

        await plane.RunForAsync(TimeSpan.FromSeconds(20));

        var limit = plane.After(start, _heartbeatWindow + ControlPlaneHarness.Step);
        Assert.All(
            Reaper(plane),
            call => Assert.True(
                call.At <= limit,
                $"{call.Name} ran {plane.Between(start, call.At)} after that heartbeat started."));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-031")]
    public async Task Reaper_HeartbeatTurnsStaleDuringARun_RunsNoFurtherStatement()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        await RunUntilReapingAsync(plane);
        await plane.SettleAsync();
        var armed = 1;
        plane.Provider.OnMarkDeadInstances = () =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                // The first statement takes 12 s, during which no heartbeat succeeds.
                plane.Provider.OnHeartbeat = _ => throw new FakeDbException();
                plane.Time.Advance(TimeSpan.FromSeconds(12));
            }

            return 0;
        };

        await plane.RunUntilAsync(() => Volatile.Read(ref armed) == 0, TimeSpan.FromSeconds(10), "a slow run");
        var slow = plane.Log.Of(Calls.MarkDeadInstances)[^1];
        await plane.RunForAsync(TimeSpan.FromSeconds(15));

        Assert.True(plane.Between(Assert.NotNull(plane.State.LastHeartbeatStart), plane.Now) > _heartbeatWindow);
        Assert.DoesNotContain(Reaper(plane), call => call.Sequence > slow.Sequence);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-031")]
    public async Task Reaper_AfterFailedLeaderChecks_WaitsTheReconnectGraceFromTheFirstSuccess()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        await RunUntilReapingAsync(plane);
        plane.Control.OnIsLeader = () => throw new FakeDbException();
        await plane.RunUntilMoreAsync(Calls.IsLeader, 1);
        var broken = plane.Log.Of(Calls.IsLeader)[^1];
        await plane.RunForAsync(TimeSpan.FromSeconds(20));

        plane.Control.OnIsLeader = () => true;
        await RunUntilReapingAsync(plane);

        var back = plane.Log.Of(Calls.IsLeader).First(c => c.Sequence > broken.Sequence && c.Argument<bool>(1));
        var resumed = Reaper(plane).First(c => c.Sequence > broken.Sequence);
        Assert.True(
            plane.Between(back.At, resumed.At) >= _reconnectGrace,
            $"The reaper resumed {plane.Between(back.At, resumed.At)} after the connection came back.");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-031")]
    public async Task Reaper_AfterAFailedReaperStatement_WaitsTheReconnectGraceAgain()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        await RunUntilReapingAsync(plane);
        await plane.SettleAsync();
        var armed = 1;
        plane.Provider.OnMarkDeadInstances = () =>
            Interlocked.Exchange(ref armed, 0) == 1 ? throw new FakeDbException() : 0;
        await plane.RunUntilAsync(() => Volatile.Read(ref armed) == 0, TimeSpan.FromSeconds(10), "a failed run");
        var failed = plane.Log.Of(Calls.MarkDeadInstances)[^1];

        await RunUntilReapingAsync(plane);

        var back = plane.Log.Of(Calls.IsLeader).First(c => c.Sequence > failed.Sequence && c.Argument<bool>(1));
        var resumed = Reaper(plane).First(c => c.Sequence > failed.Sequence);
        Assert.True(
            plane.Between(back.At, resumed.At) >= _reconnectGrace,
            $"The reaper resumed {plane.Between(back.At, resumed.At)} after the next successful check.");
    }
}
