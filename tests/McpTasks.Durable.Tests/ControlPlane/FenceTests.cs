using McpTasks.Durable.Telemetry.Contracts;
using McpTasks.Durable.Tests.Fakes;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

public sealed class FenceTests
{
    private const int _timeout = 60_000;

    private static readonly TimeSpan _selfFenceAfter = TimeSpan.FromSeconds(75);

    /// <summary>How late after the self-fence time a fence may be seen.</summary>
    private static readonly TimeSpan _lateness = TimeSpan.FromSeconds(1);

    /// <summary>
    /// A registered instance whose next heartbeat updates zero rows, and which cannot register anew,
    /// so that it stays fenced.
    /// </summary>
    private static async Task FenceByZeroRowsAsync(ControlPlaneHarness plane)
    {
        plane.Control.OnRegister = _ => throw new FakeDbException();
        plane.Control.OnMarkDead = (_, _) => throw new FakeDbException();
        plane.Provider.OnHeartbeat = _ => 0;
        await plane.RunUntilAsync(() => plane.State.IsFenced, TimeSpan.FromSeconds(10), "the fence");
        await plane.SettleAsync();
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-012")]
    public async Task Heartbeat_UpdatesZeroRows_FencesTheInstance()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        var registeredAt = plane.Now;

        await FenceByZeroRowsAsync(plane);

        Assert.True(plane.State.IsFenced);
        Assert.Equal(1, plane.Log.Count(Calls.Heartbeat));
        Assert.True(plane.Between(registeredAt, plane.Now) < _selfFenceAfter);
        Assert.Equal([FenceReason.Reaped], plane.Metrics.FenceEvents);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-012")]
    public async Task Heartbeat_UpdatesOneRow_DoesNotFence()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();

        await plane.RunUntilMoreAsync(Calls.Heartbeat, 4);

        Assert.False(plane.State.IsFenced);
        Assert.Equal(0, plane.Log.Count(Calls.CancelAll));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-013")]
    public async Task Watchdog_NoHeartbeatSucceedsAfterRegistration_FencesAtSelfFenceAfter()
    {
        await using var plane = new ControlPlaneHarness();
        plane.Provider.OnHeartbeat = _ => throw new FakeDbException();
        await plane.StartActiveAsync();
        var registration = Assert.Single(plane.Log.Of(Calls.Register)).At;
        plane.Control.OnRegister = _ => throw new FakeDbException();

        await plane.RunToAsync(plane.After(registration, _selfFenceAfter - TimeSpan.FromMilliseconds(500)),
            TimeSpan.FromMilliseconds(500));
        Assert.False(plane.State.IsFenced);
        Assert.Equal(0, plane.Log.Count(Calls.CancelAll));

        await plane.RunUntilAsync(() => plane.State.IsFenced, TimeSpan.FromSeconds(5), "the fence");

        var fencedAt = plane.Log.Of(Calls.CancelAll)[0].At;
        Assert.InRange(
            plane.Between(registration, fencedAt), _selfFenceAfter, _selfFenceAfter + _lateness);
        Assert.Equal([FenceReason.Watchdog], plane.Metrics.FenceEvents);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-013")]
    public async Task Watchdog_HeartbeatStatementNeverReturns_FencesAtSelfFenceAfter()
    {
        await using var plane = new ControlPlaneHarness();
        var gate = plane.NewGate();
        plane.Provider.OnHeartbeat = _ =>
        {
            gate.Wait();
            return 1;
        };
        await plane.StartActiveAsync();
        var registration = Assert.Single(plane.Log.Of(Calls.Register)).At;

        await plane.RunUntilAsync(() => plane.State.IsFenced, TimeSpan.FromSeconds(90), "the fence");

        Assert.Equal(1, plane.Log.Count(Calls.Heartbeat));
        var fencedAt = plane.Log.Of(Calls.CancelAll)[0].At;
        Assert.InRange(
            plane.Between(registration, fencedAt), _selfFenceAfter, _selfFenceAfter + _lateness);
        Assert.Equal([FenceReason.Watchdog], plane.Metrics.FenceEvents);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-013")]
    public async Task Watchdog_SlowSuccessfulHeartbeat_CountsFromItsStart()
    {
        await using var plane = new ControlPlaneHarness();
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
        await plane.StartActiveAsync();
        var registration = Assert.NotNull(plane.State.LastHeartbeatStart);
        await plane.RunUntilMoreAsync(Calls.Heartbeat, 1);
        var heartbeat = plane.Log.Of(Calls.Heartbeat)[0];
        plane.Control.OnRegister = _ => throw new FakeDbException();

        await plane.RunForAsync(TimeSpan.FromSeconds(20));
        gate.Release();
        // The start of the 20 s statement, not its end.
        var start = await plane.RecordedStartAsync(registration, heartbeat);

        Assert.Equal(plane.After(start, _selfFenceAfter), plane.State.SelfFenceDeadline);
        await plane.RunUntilAsync(
            () => plane.State.IsFenced, TimeSpan.FromSeconds(70), "the fence", TimeSpan.FromMilliseconds(500));
        var fencedAt = plane.Log.Of(Calls.CancelAll)[0].At;
        Assert.InRange(plane.Between(start, fencedAt), _selfFenceAfter, _selfFenceAfter + _lateness);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-013")]
    public async Task Watchdog_SlowRegistration_CountsFromItsStart()
    {
        await using var plane = new ControlPlaneHarness();
        var gate = plane.NewGate();
        plane.Control.OnRegister = _ => gate.Wait();
        await plane.StartAsync();
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Register) == 1, "the registration to begin");
        var start = plane.Log.Of(Calls.Register)[0].At;
        plane.Provider.OnHeartbeat = _ => throw new FakeDbException();
        await plane.RunForAsync(TimeSpan.FromSeconds(20));

        gate.Release();
        await plane.WaitForAsync(() => plane.State.IsActive, "the registration to succeed");

        Assert.Equal(start, plane.State.LastHeartbeatStart);
        Assert.Equal(plane.After(start, _selfFenceAfter), plane.State.SelfFenceDeadline);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-013")]
    public async Task Watchdog_HeartbeatsKeepSucceeding_NeverFences()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();

        await plane.RunForAsync(TimeSpan.FromSeconds(160), TimeSpan.FromMilliseconds(500));

        Assert.False(plane.State.IsFenced);
        Assert.Equal(0, plane.Log.Count(Calls.CancelAll));
        Assert.Empty(plane.Metrics.FenceEvents);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-013")]
    public async Task Watchdog_HeartbeatSucceedsAgainBeforeTheDeadline_DoesNotFence()
    {
        await using var plane = new ControlPlaneHarness();
        plane.Provider.OnHeartbeat = _ => throw new FakeDbException();
        await plane.StartActiveAsync();
        var registration = plane.Now;
        await plane.RunForAsync(TimeSpan.FromSeconds(60), TimeSpan.FromMilliseconds(500));

        plane.Provider.OnHeartbeat = _ => 1;
        await plane.RunForAsync(TimeSpan.FromSeconds(40), TimeSpan.FromMilliseconds(500));

        Assert.False(plane.State.IsFenced);
        Assert.Equal(0, plane.Log.Count(Calls.CancelAll));
        Assert.True(plane.State.LastHeartbeatStart > plane.After(registration, TimeSpan.FromSeconds(60)));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-014")]
    public async Task Fence_Happens_CancelsEveryRegistryEntry()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();

        await FenceByZeroRowsAsync(plane);

        await plane.WaitForAsync(() => plane.Log.Count(Calls.CancelAll) > 0, "cancel-all");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-014")]
    public async Task Fence_Happens_MarksTheInstanceNotReadyAndFenced()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        var token = plane.State.FenceToken;
        Assert.False(token.IsCancellationRequested);

        await FenceByZeroRowsAsync(plane);

        Assert.True(plane.State.IsFenced);
        Assert.False(plane.State.IsActive);
        Assert.True(token.IsCancellationRequested);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-014")]
    public async Task Fence_Happens_StopsClaiming()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        await plane.RunUntilMoreAsync(Calls.Claim, 2);

        await FenceByZeroRowsAsync(plane);
        var claims = plane.Log.Count(Calls.Claim);
        await plane.RunForAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(claims, plane.Log.Count(Calls.Claim));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-014")]
    public async Task Fence_BeforeTheDeadline_BringsTheSelfFenceDeadlineToTheFence()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();

        await FenceByZeroRowsAsync(plane);

        var heartbeat = Assert.Single(plane.Log.Of(Calls.Heartbeat)).At;
        var deadline = Assert.NotNull(plane.State.SelfFenceDeadline);
        Assert.InRange(deadline, heartbeat, plane.Now);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-014")]
    public async Task Fence_ByTheWatchdog_LeavesTheSelfFenceDeadlineInThePast()
    {
        await using var plane = new ControlPlaneHarness();
        plane.Provider.OnHeartbeat = _ => throw new FakeDbException();
        await plane.StartActiveAsync();
        var registration = Assert.Single(plane.Log.Of(Calls.Register)).At;
        plane.Control.OnRegister = _ => throw new FakeDbException();

        await plane.RunUntilAsync(
            () => plane.State.IsFenced, TimeSpan.FromSeconds(90), "the fence", TimeSpan.FromMilliseconds(500));
        await plane.RunForAsync(TimeSpan.FromSeconds(10));

        Assert.True(plane.State.IsFenced);
        Assert.False(plane.State.IsActive);
        Assert.Equal(plane.After(registration, _selfFenceAfter), plane.State.SelfFenceDeadline);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-016")]
    public async Task HeartbeatThread_BeforeStart_HasNoTick()
    {
        await using var plane = new ControlPlaneHarness();

        Assert.Null(plane.State.HeartbeatThreadLastTick);
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-016")]
    [InlineData("healthy")]
    [InlineData("registration fails")]
    [InlineData("heartbeat fails")]
    [InlineData("heartbeat hangs")]
    public async Task HeartbeatThread_WhateverTheDatabaseDoes_RecordsATickEveryIteration(string database)
    {
        await using var plane = new ControlPlaneHarness();
        var gate = plane.NewGate();
        switch (database)
        {
            case "registration fails":
                plane.Control.OnRegister = _ => throw new FakeDbException();
                break;
            case "heartbeat fails":
                plane.Provider.OnHeartbeat = _ => throw new FakeDbException();
                break;
            case "heartbeat hangs":
                plane.Provider.OnHeartbeat = _ =>
                {
                    gate.Wait();
                    return 1;
                };
                break;
            default:
                break;
        }

        await plane.StartAsync();
        await plane.RunForAsync(TimeSpan.FromSeconds(10));

        // Each window of one longest heartbeat interval (5 s + 20 %) must see a new tick.
        for (var window = 0; window < 4; window++)
        {
            var from = plane.Now;
            await plane.RunForAsync(TimeSpan.FromSeconds(6));

            await plane.WaitForAsync(
                () => plane.State.HeartbeatThreadLastTick > from, $"a tick in window {window}");
        }
    }
}
