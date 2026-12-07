using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

public sealed class DrainTests
{
    private const int _timeout = 60_000;

    /// <summary>The default drain window: grace period 30 s minus the safety margin of 15 s.</summary>
    private static readonly TimeSpan _window = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan _slack = TimeSpan.FromMilliseconds(500);

    private static Task RunUntilMarkedAsync(ControlPlaneHarness plane) =>
        plane.RunUntilAsync(
            () => plane.Drain.Completion.IsCompleted, TimeSpan.FromSeconds(40), "the drain to complete");

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-040")]
    public async Task BeginDrain_ActiveInstance_IsDrainingAtOnce()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        Assert.False(plane.State.IsDraining);
        Assert.Null(plane.Drain.DrainDeadline);

        plane.Drain.BeginDrain();

        // "Not ready" is what Hosting derives from this.
        Assert.True(plane.State.IsDraining);
        Assert.False(plane.Drain.Completion.IsCompleted);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-040")]
    public async Task BeginDrain_ClaimingInstance_StopsClaiming()
    {
        await using var plane = new ControlPlaneHarness();
        plane.Provider.OnClaim = _ =>
            new ClaimResult(true, [new ClaimedTask(Guid.NewGuid(), new byte[] { 1 }, "echo", "1")]);
        await plane.StartActiveAsync();
        await plane.RunUntilMoreAsync(Calls.Claim, 2);

        plane.Drain.BeginDrain();
        await plane.SettleAsync();
        var claims = plane.Log.Count(Calls.Claim);
        await RunUntilMarkedAsync(plane);
        await plane.RunForAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(claims, plane.Log.Count(Calls.Claim));
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-042")]
    [InlineData(30, 15, 15)] // the defaults
    [InlineData(120, 15, 105)]
    [InlineData(30, 5, 25)]
    [InlineData(15, 15, 0)]
    [InlineData(10, 15, 0)] // never before the start
    [InlineData(0, 15, 0)]
    public async Task DrainDeadline_IsStartPlusGraceMinusMarginAndNeverBeforeTheStart(
        int graceSeconds,
        int marginSeconds,
        int windowSeconds)
    {
        await using var plane = new ControlPlaneHarness(o =>
        {
            o.TerminationGracePeriodSeconds = graceSeconds;
            o.DrainSafetyMargin = TimeSpan.FromSeconds(marginSeconds);
        });
        await plane.StartActiveAsync();
        var start = plane.Now;

        plane.Drain.BeginDrain();

        Assert.Equal(plane.After(start, TimeSpan.FromSeconds(windowSeconds)), plane.Drain.DrainDeadline);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-042")]
    public async Task DrainDeadline_BeginDrainRepeated_DoesNotMove()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        plane.Drain.BeginDrain();
        var deadline = plane.Drain.DrainDeadline;
        await plane.RunForAsync(TimeSpan.FromSeconds(5));

        plane.Drain.BeginDrain();

        Assert.Equal(deadline, plane.Drain.DrainDeadline);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-042")]
    public async Task Drain_BeforeAndAtTheDeadline_AsksExecutionOnceOnlyAtTheDeadline()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        var start = plane.Now;
        plane.Drain.BeginDrain();

        await plane.RunToAsync(plane.After(start, _window - _slack));
        Assert.Empty(plane.Log.Of(Calls.CancelAndFailAll));
        Assert.Empty(plane.Log.Of(Calls.MarkDead));

        await RunUntilMarkedAsync(plane);
        await plane.RunForAsync(TimeSpan.FromSeconds(10));

        var call = Assert.Single(plane.Log.Of(Calls.CancelAndFailAll));
        Assert.Equal(TaskTerminalReason.Drained, call.Argument<TaskTerminalReason>(0));
        Assert.InRange(plane.Between(start, call.At), _window, _window + _slack);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-042")]
    public async Task Drain_WallClockJumps_KeepsTheMonotonicDeadline()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        var start = plane.Now;
        plane.Drain.BeginDrain();
        var deadline = plane.Drain.DrainDeadline;

        plane.Time.JumpWallClock(TimeSpan.FromHours(1));
        await plane.RunForAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(plane.Log.Of(Calls.CancelAndFailAll));
        plane.Time.JumpWallClock(TimeSpan.FromHours(-3));
        await RunUntilMarkedAsync(plane);

        Assert.Equal(deadline, plane.Drain.DrainDeadline);
        var call = Assert.Single(plane.Log.Of(Calls.CancelAndFailAll));
        Assert.InRange(plane.Between(start, call.At), _window, _window + _slack);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-042")]
    public async Task Drain_MovesOver_MarksTheRowDrainedAndCompletes()
    {
        await using var plane = new ControlPlaneHarness();
        var moves = plane.NewPendingTask();
        plane.Executor.OnCancelAndFailAll = _ => moves.Task;
        await plane.StartActiveAsync();
        var instanceId = plane.State.InstanceId;
        plane.Drain.BeginDrain();
        await plane.RunUntilMoreAsync(Calls.CancelAndFailAll, 1);

        // Inside the time of the moves: the row waits for them.
        await plane.RunForAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(plane.Log.Of(Calls.MarkDead));
        Assert.True(plane.State.IsActive);
        Assert.False(plane.Drain.Completion.IsCompleted);

        moves.SetResult();
        await plane.WaitForAsync(() => plane.Drain.Completion.IsCompleted, "the drain to complete");

        var marked = Assert.Single(plane.Control.Marked);
        Assert.Equal((instanceId, InstanceDeadReason.Drained), (marked.InstanceId, marked.Reason));
        Assert.False(plane.State.IsActive);
        await plane.Drain.Completion;
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-042")]
    [InlineData(15, 5)] // the default margin
    [InlineData(30, 10)]
    public async Task Drain_MovesDoNotEnd_CancelsThemAfterAThirdOfTheMarginAndMarksTheRow(
        int marginSeconds,
        int movesSeconds)
    {
        var limit = TimeSpan.FromSeconds(movesSeconds);
        await using var plane = new ControlPlaneHarness(o =>
        {
            o.DrainSafetyMargin = TimeSpan.FromSeconds(marginSeconds);
            o.TerminationGracePeriodSeconds = marginSeconds + 5;
        });
        var moves = plane.NewPendingTask(); // ignores its token
        plane.Executor.OnCancelAndFailAll = _ => moves.Task;
        await plane.StartActiveAsync();
        plane.Drain.BeginDrain();
        await plane.RunUntilMoreAsync(Calls.CancelAndFailAll, 1);
        var call = Assert.Single(plane.Log.Of(Calls.CancelAndFailAll));
        var token = call.Argument<CancellationToken>(1);

        await plane.RunToAsync(plane.After(call.At, limit - _slack));
        Assert.False(token.IsCancellationRequested);
        Assert.Empty(plane.Log.Of(Calls.MarkDead));

        await plane.RunUntilAsync(
            () => plane.Drain.Completion.IsCompleted, TimeSpan.FromSeconds(3), "the drain to complete");

        Assert.True(token.IsCancellationRequested);
        var marked = Assert.Single(plane.Control.Marked);
        Assert.Equal(InstanceDeadReason.Drained, marked.Reason);
        Assert.InRange(plane.Between(call.At, marked.At), limit, limit + _slack);
        Assert.False(moves.Task.IsCompleted);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-044")]
    public async Task HostStopping_NoDrainStarted_BeginsItWithTheSameDeadline()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        var start = plane.Now;

        await plane.StoppingAsync();

        Assert.True(plane.State.IsDraining);
        Assert.Equal(plane.After(start, _window), plane.Drain.DrainDeadline);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-044")]
    public async Task HostStop_NoDrainStarted_BeginsItWithTheSameDeadline()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        var start = plane.Now;

        var stop = plane.StopAsync(TestContext.Current.CancellationToken);
        await plane.WaitForAsync(() => plane.Drain.DrainDeadline is not null, "the drain to begin");

        Assert.Equal(plane.After(start, _window), plane.Drain.DrainDeadline);
        await RunUntilMarkedAsync(plane);
        await stop.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-044")]
    public async Task HostStop_DrainAlreadyStarted_KeepsItsDeadline()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        plane.Drain.BeginDrain();
        var deadline = plane.Drain.DrainDeadline;
        await plane.RunForAsync(TimeSpan.FromSeconds(5));

        await plane.StoppingAsync();
        var stop = plane.StopAsync(TestContext.Current.CancellationToken);
        await plane.SettleAsync();

        Assert.Equal(deadline, plane.Drain.DrainDeadline);
        await RunUntilMarkedAsync(plane);
        await stop.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-044")]
    public async Task HostStop_RowNotYetMarked_WaitsUntilItIs()
    {
        await using var plane = new ControlPlaneHarness();
        plane.Control.OnMarkDead = (_, _) => throw new FakeDbException();
        await plane.StartActiveAsync();
        await plane.StoppingAsync();
        var stop = plane.StopAsync(TestContext.Current.CancellationToken);

        await plane.RunForAsync(TimeSpan.FromSeconds(40), TimeSpan.FromMilliseconds(500));
        Assert.NotEmpty(plane.Log.Of(Calls.MarkDead));
        Assert.False(stop.IsCompleted);

        plane.Control.OnMarkDead = (_, _) => { };
        await plane.RunUntilAsync(() => stop.IsCompleted, TimeSpan.FromSeconds(10), "the stop to return");

        await stop;
        Assert.Single(plane.Control.Marked);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-044")]
    public async Task HostStop_ShutdownTokenCancelled_StopsWaiting()
    {
        await using var plane = new ControlPlaneHarness();
        plane.Control.OnMarkDead = (_, _) => throw new FakeDbException();
        await plane.StartActiveAsync();
        using var shutdown = new CancellationTokenSource();
        var stop = plane.StopAsync(shutdown.Token);
        await plane.RunForAsync(TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(500));
        Assert.False(stop.IsCompleted);

        await shutdown.CancelAsync();

        // Returning or reporting the cancellation are both an end of the wait.
        var ended = await Task.WhenAny(
            stop, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(stop, ended);
        Assert.Empty(plane.Control.Marked);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-045")]
    public async Task Drain_MovesOverButRowNotMarked_StartsNoFurtherHeartbeatOrRegistration()
    {
        await using var plane = new ControlPlaneHarness();
        plane.Control.OnMarkDead = (_, _) => throw new FakeDbException();
        await plane.StartActiveAsync();
        plane.Drain.BeginDrain();
        await plane.RunUntilMoreAsync(Calls.MarkDead, 1);
        var first = plane.Log.Of(Calls.MarkDead)[0];

        await plane.RunForAsync(TimeSpan.FromSeconds(30));

        Assert.DoesNotContain(
            plane.Log.Of(Calls.Heartbeat, Calls.Register), c => c.Sequence > first.Sequence);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-045")]
    public async Task Drain_MovesCutOff_StartsNoFurtherHeartbeatOrRegistration()
    {
        await using var plane = new ControlPlaneHarness();
        var moves = plane.NewPendingTask();
        plane.Executor.OnCancelAndFailAll = _ => moves.Task;
        plane.Control.OnMarkDead = (_, _) => throw new FakeDbException();
        await plane.StartActiveAsync();
        plane.Drain.BeginDrain();
        await plane.RunUntilMoreAsync(Calls.MarkDead, 1);
        var first = plane.Log.Of(Calls.MarkDead)[0];

        await plane.RunForAsync(TimeSpan.FromSeconds(30));

        Assert.DoesNotContain(
            plane.Log.Of(Calls.Heartbeat, Calls.Register), c => c.Sequence > first.Sequence);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-045")]
    public async Task Drain_HeartbeatUnderWayWhenTheMovesEnd_MarksTheRowAfterIt()
    {
        await using var plane = new ControlPlaneHarness();
        var gate = plane.NewGate();
        plane.Provider.OnHeartbeat = _ =>
        {
            gate.Wait();
            return 1;
        };
        await plane.StartActiveAsync();
        await plane.RunUntilMoreAsync(Calls.Heartbeat, 1);
        plane.Drain.BeginDrain();
        await plane.RunUntilMoreAsync(Calls.CancelAndFailAll, 1);

        await plane.RunForAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(plane.Log.Of(Calls.MarkDead));

        gate.Release();
        await plane.RunUntilAsync(
            () => plane.Drain.Completion.IsCompleted, TimeSpan.FromSeconds(7), "the drain to complete");

        Assert.Equal(InstanceDeadReason.Drained, Assert.Single(plane.Control.Marked).Reason);
        Assert.Single(plane.Log.Of(Calls.Heartbeat));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-045")]
    public async Task Drain_RegistrationUnderWayWhenTheMovesEnd_MarksTheNewRowAfterIt()
    {
        await using var plane = new ControlPlaneHarness();
        var gate = plane.NewGate();
        plane.Control.OnRegister = _ => gate.Wait();
        await plane.StartAsync();
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Register) == 1, "the registration to begin");
        var registering = plane.Log.Of(Calls.Register)[0].Argument<Guid>(1);
        plane.Drain.BeginDrain();
        await plane.RunUntilMoreAsync(Calls.CancelAndFailAll, 1);

        await plane.RunForAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(plane.Log.Of(Calls.MarkDead));
        Assert.False(plane.Drain.Completion.IsCompleted);

        gate.Release();
        await plane.RunUntilAsync(
            () => plane.Drain.Completion.IsCompleted, TimeSpan.FromSeconds(7), "the drain to complete");

        var marked = Assert.Single(plane.Control.Marked);
        Assert.Equal((registering, InstanceDeadReason.Drained), (marked.InstanceId, marked.Reason));
        Assert.False(plane.State.IsActive);
        Assert.Single(plane.Log.Of(Calls.Register));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-045")]
    public async Task Drain_MarkingFails_IsRetriedEveryHeartbeatIntervalUntilItSucceeds()
    {
        await using var plane = new ControlPlaneHarness();
        var attempts = 0;
        plane.Control.OnMarkDead = (_, _) =>
        {
            if (Interlocked.Increment(ref attempts) <= 4)
            {
                throw new FakeDbException();
            }
        };
        await plane.StartActiveAsync();
        plane.Drain.BeginDrain();
        // The window of 15 s and three retries of at most 6 s each.
        await plane.RunUntilMoreAsync(Calls.MarkDead, 4, TimeSpan.FromSeconds(40));
        Assert.False(plane.Drain.Completion.IsCompleted);

        await plane.RunUntilAsync(
            () => plane.Drain.Completion.IsCompleted, TimeSpan.FromSeconds(10), "the drain to complete");

        var calls = plane.Log.Of(Calls.MarkDead);
        Assert.Equal(5, calls.Count);
        // 5 s +- 20 %, plus the step of the test clock.
        Assert.All(
            calls.Zip(calls.Skip(1), (a, b) => plane.Between(a.At, b.At)),
            gap => Assert.InRange(gap, TimeSpan.FromSeconds(3.75), TimeSpan.FromSeconds(6.25)));
        Assert.Single(plane.Control.Marked);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-045")]
    public async Task Drain_RowFoundNotActiveByTheAttemptUnderWay_DoesNotFence()
    {
        await using var plane = new ControlPlaneHarness();
        var gate = plane.NewGate();
        plane.Provider.OnHeartbeat = _ =>
        {
            gate.Wait();
            return 0;
        };
        await plane.StartActiveAsync();
        await plane.RunUntilMoreAsync(Calls.Heartbeat, 1);
        plane.Drain.BeginDrain();
        await plane.RunUntilMoreAsync(Calls.CancelAndFailAll, 1);
        await plane.RunForAsync(TimeSpan.FromSeconds(1));

        gate.Release();
        await plane.RunUntilAsync(
            () => plane.Drain.Completion.IsCompleted, TimeSpan.FromSeconds(7), "the drain to complete");
        await plane.RunForAsync(TimeSpan.FromSeconds(5));

        Assert.False(plane.State.IsFenced);
        Assert.Empty(plane.Metrics.FenceEvents);
        Assert.Empty(plane.Log.Of(Calls.CancelAll));
        Assert.Equal(InstanceDeadReason.Drained, Assert.Single(plane.Control.Marked).Reason);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-045")]
    public async Task Drain_RowMarked_IsNotActiveAndDoesNotRegisterAgain()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        plane.Drain.BeginDrain();
        await RunUntilMarkedAsync(plane);
        var marked = plane.Log.Of(Calls.MarkDead)[^1];

        await plane.RunForAsync(TimeSpan.FromSeconds(100), TimeSpan.FromMilliseconds(500));

        Assert.False(plane.State.IsActive);
        Assert.DoesNotContain(
            plane.Log.Of(Calls.Heartbeat, Calls.Register, Calls.MarkDead),
            c => c.Sequence > marked.Sequence);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-045")]
    public async Task Drain_FencedInstance_MarksItsRowFenced()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        var instanceId = plane.State.InstanceId;
        // The database refuses to mark or register, so the instance stays fenced with its old row.
        plane.Control.OnRegister = _ => throw new FakeDbException();
        plane.Control.OnMarkDead = (_, _) => throw new FakeDbException();
        plane.Provider.OnHeartbeat = _ => 0;
        await plane.RunUntilAsync(() => plane.State.IsFenced, TimeSpan.FromSeconds(10), "the fence");
        plane.Drain.BeginDrain();
        await plane.RunUntilMoreAsync(Calls.CancelAndFailAll, 1);
        await plane.RunForAsync(TimeSpan.FromSeconds(1));

        plane.Control.OnMarkDead = (_, _) => { };
        await plane.RunUntilAsync(
            () => plane.Drain.Completion.IsCompleted, TimeSpan.FromSeconds(10), "the drain to complete");

        var marked = Assert.Single(plane.Control.Marked);
        Assert.Equal((instanceId, InstanceDeadReason.Fenced), (marked.InstanceId, marked.Reason));
        Assert.False(plane.State.IsActive);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-045")]
    public async Task Drain_NeverRegistered_CompletesWithoutMarkingOrRegisteringFurther()
    {
        await using var plane = new ControlPlaneHarness();
        plane.Control.OnRegister = _ => throw new FakeDbException();
        await plane.StartAsync();
        await plane.RunForAsync(TimeSpan.FromSeconds(12));
        plane.Drain.BeginDrain();
        await RunUntilMarkedAsync(plane);
        var registrations = plane.Log.Count(Calls.Register);

        await plane.RunForAsync(TimeSpan.FromSeconds(20));

        Assert.Empty(plane.Log.Of(Calls.MarkDead));
        Assert.Equal(registrations, plane.Log.Count(Calls.Register));
        Assert.False(plane.State.IsActive);
    }
}
