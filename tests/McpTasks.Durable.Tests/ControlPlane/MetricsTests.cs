using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

/// <summary>The restarts, queue waits and ended tasks the control plane counts.</summary>
public sealed class MetricsTests
{
    private const int _timeout = 60_000;

    private static ClaimedTask Task_(TimeSpan? queuedFor) =>
        new(Guid.NewGuid(), new byte[] { 1 }, "echo", "1") { QueuedFor = queuedFor };

    /// <summary>The next heartbeat updates zero rows; later ones succeed again.</summary>
    private static async Task FenceOnceAsync(ControlPlaneHarness plane)
    {
        var armed = 1;
        var fences = plane.Metrics.FenceEvents.Count;
        plane.Provider.OnHeartbeat = _ => Interlocked.Exchange(ref armed, 0) == 1 ? 0 : 1;
        await plane.RunUntilAsync(
            () => plane.Metrics.FenceEvents.Count > fences, TimeSpan.FromSeconds(10), "the fence");
        await plane.SettleAsync();
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-017")]
    public async Task Restarts_FirstRegistration_CountsNone()
    {
        await using var plane = new ControlPlaneHarness();
        var attempts = 0;
        plane.Control.OnRegister = _ =>
        {
            // A first registration that needs a retry is still the first.
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new FakeDbException();
            }
        };
        await plane.StartActiveAsync();

        await plane.RunForAsync(TimeSpan.FromSeconds(20));

        Assert.Empty(plane.Metrics.Restarts);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-017")]
    public async Task Restarts_EachRegistrationAfterAFence_CountsOneFence()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();

        for (var fence = 1; fence <= 2; fence++)
        {
            await FenceOnceAsync(plane);
            await plane.RunUntilAsync(() => plane.State.IsActive, TimeSpan.FromSeconds(20), "the new registration");
            await plane.RunForAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(fence + 1, plane.Log.Count(Calls.Register));
            Assert.Equal(Enumerable.Repeat("fence", fence), plane.Metrics.Restarts);
        }
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-017")]
    public async Task Restarts_FenceNotYetFollowedByARegistration_CountsOnlyOnceOneSucceeds()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        plane.Control.OnRegister = _ => throw new FakeDbException();
        await FenceOnceAsync(plane);

        await plane.RunForAsync(TimeSpan.FromSeconds(30));
        Assert.True(plane.Log.Count(Calls.Register) > 2, "No registration was retried.");
        Assert.Empty(plane.Metrics.Restarts);

        plane.Control.OnRegister = static _ => { };
        await plane.RunUntilAsync(() => plane.State.IsActive, TimeSpan.FromSeconds(20), "the new registration");
        await plane.RunForAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["fence"], plane.Metrics.Restarts);
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-046")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restarts_DrainBegunRepeatedly_CountsOneDrain(bool begunByTheHost)
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        await plane.RunForAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(plane.Metrics.Restarts);

        if (begunByTheHost)
        {
            await plane.StoppingAsync();
        }
        else
        {
            plane.Drain.BeginDrain();
        }

        await plane.WaitForAsync(() => plane.Metrics.Restarts.Count > 0, "the drain to be counted");
        // At the start of the drain, not at its end.
        Assert.False(plane.Drain.Completion.IsCompleted);
        plane.Drain.BeginDrain();
        await plane.StoppingAsync();
        var stop = plane.StopAsync(TestContext.Current.CancellationToken);
        await plane.RunUntilAsync(() => stop.IsCompleted, TimeSpan.FromSeconds(40), "the stop");
        await stop;
        plane.Drain.BeginDrain();
        await plane.SettleAsync();

        Assert.Equal(["drain"], plane.Metrics.Restarts);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-046")]
    [Trait("Req", "CTL-017")]
    public async Task Restarts_FenceThenDrain_CountsOneOfEach()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        await FenceOnceAsync(plane);
        await plane.RunUntilAsync(() => plane.State.IsActive, TimeSpan.FromSeconds(20), "the new registration");

        plane.Drain.BeginDrain();
        await plane.RunUntilAsync(
            () => plane.Drain.Completion.IsCompleted, TimeSpan.FromSeconds(40), "the drain to complete");

        Assert.Equal(["fence", "drain"], plane.Metrics.Restarts);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-029")]
    public async Task QueueWait_ClaimedTasks_RecordsEachReportedDurationOnce()
    {
        await using var plane = new ControlPlaneHarness();
        var armed = 1;
        plane.Provider.OnClaim = _ => Interlocked.Exchange(ref armed, 0) == 1
            ? new ClaimResult(
                true,
                [Task_(TimeSpan.FromSeconds(3)), Task_(null), Task_(TimeSpan.Zero), Task_(TimeSpan.FromSeconds(3))])
            : new ClaimResult(true, []);
        await plane.StartActiveAsync();

        await plane.RunUntilMoreAsync(Calls.Claim, 4);

        // The task without a reported duration records nothing; zero is a duration.
        Assert.Equal(
            [TimeSpan.Zero, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3)],
            plane.Metrics.QueueWaits.Order());
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-029")]
    [Trait("Req", "CTL-025")]
    public async Task QueueWait_TaskNotStartedBecauseItsRegistrationEnded_IsStillRecorded()
    {
        await using var plane = new ControlPlaneHarness();
        var gate = plane.NewGate();
        var armed = 1;
        plane.Provider.OnClaim = _ =>
        {
            if (Interlocked.Exchange(ref armed, 0) != 1)
            {
                return new ClaimResult(true, []);
            }

            gate.Wait();
            return new ClaimResult(true, [Task_(TimeSpan.FromSeconds(7))]);
        };
        await plane.StartActiveAsync();
        // The first claim stays under way until the gate is released.
        await plane.RunUntilAsync(
            () => plane.Log.Count(Calls.Claim) == 1, TimeSpan.FromSeconds(10), "the claim");
        plane.Control.OnRegister = _ => throw new FakeDbException();
        plane.Provider.OnHeartbeat = _ => 0;
        await plane.RunUntilAsync(() => plane.State.IsFenced, TimeSpan.FromSeconds(10), "the fence");
        Assert.Empty(plane.Metrics.QueueWaits);

        gate.Release();
        await plane.WaitForAsync(() => plane.Metrics.QueueWaits.Count > 0, "the queue wait");
        await plane.RunForAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([TimeSpan.FromSeconds(7)], plane.Metrics.QueueWaits);
        Assert.Empty(plane.Log.Of(Calls.Start));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-038")]
    public async Task Terminal_TtlBatches_CountEveryMovedTaskOnce()
    {
        await using var plane = new ControlPlaneHarness();
        var calls = 0;
        var expected = 0;
        plane.Provider.OnExpire = request =>
        {
            var moved = Interlocked.Increment(ref calls) switch
            {
                1 => request.BatchSize,
                2 => 3,
                _ => 0,
            };
            Interlocked.Add(ref expected, moved);
            return Reaped.Many(TaskTerminalReason.Ttl, moved);
        };
        await plane.StartActiveAsync();

        await plane.RunUntilAsync(() => Volatile.Read(ref calls) >= 4, TimeSpan.FromSeconds(60), "four TTL batches");

        Assert.Equal(
            Enumerable.Repeat((TaskTerminalStatus.Failed, TaskTerminalReason.Ttl), expected),
            plane.Metrics.Terminals);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-038")]
    public async Task Terminal_TtlBatchBeforeAFailingOne_IsAlreadyCounted()
    {
        await using var plane = new ControlPlaneHarness();
        var calls = 0;
        var batch = 0;
        plane.Provider.OnExpire = request =>
        {
            if (Interlocked.Increment(ref calls) > 1)
            {
                throw new FakeDbException();
            }

            Volatile.Write(ref batch, request.BatchSize);
            return Reaped.Many(TaskTerminalReason.Ttl, request.BatchSize);
        };
        await plane.StartActiveAsync();

        await plane.RunUntilAsync(() => Volatile.Read(ref calls) >= 2, TimeSpan.FromSeconds(60), "the failing batch");
        await plane.SettleAsync();

        Assert.Equal(batch, plane.Metrics.Terminals.Count);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-047")]
    public async Task Terminal_SweepBatchFullOverTheThreeReasons_CountsByReasonAndSweepsAgain()
    {
        await using var plane = new ControlPlaneHarness();
        var calls = 0;
        var batch = 0;
        plane.Provider.OnSweep = request =>
        {
            switch (Interlocked.Increment(ref calls))
            {
                case 1:
                    Volatile.Write(ref batch, request.BatchSize);
                    return Reaped.Sweep(request.BatchSize - 5, 3, 2);
                case 2:
                    return Reaped.Sweep(1, 0, 4);
                default:
                    return new SweepResult([]);
            }
        };
        await plane.StartActiveAsync();

        await plane.RunUntilAsync(() => Volatile.Read(ref calls) >= 3, TimeSpan.FromSeconds(60), "three sweeps");

        var counted = plane.Metrics.Terminals;
        Assert.All(counted, c => Assert.Equal(TaskTerminalStatus.Failed, c.Status));
        Assert.Equal(batch - 4, counted.Count(c => c.Reason == TaskTerminalReason.InstanceDead));
        Assert.Equal(3, counted.Count(c => c.Reason == TaskTerminalReason.Fenced));
        Assert.Equal(6, counted.Count(c => c.Reason == TaskTerminalReason.Drained));
        Assert.Equal(batch + 5, counted.Count);
        var sweeps = plane.Log.Of(Calls.Sweep);
        // The full batch is followed within the run, the partial one only by the next run.
        Assert.True(plane.Between(sweeps[0].At, sweeps[1].At) < TimeSpan.FromSeconds(1));
        Assert.True(plane.Between(sweeps[1].At, sweeps[2].At) >= TimeSpan.FromSeconds(3.75));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-047")]
    public async Task Terminal_SweepBatchBeforeAFailingOne_IsAlreadyCounted()
    {
        await using var plane = new ControlPlaneHarness();
        var calls = 0;
        var batch = 0;
        plane.Provider.OnSweep = request =>
        {
            if (Interlocked.Increment(ref calls) > 1)
            {
                throw new FakeDbException();
            }

            Volatile.Write(ref batch, request.BatchSize);
            return Reaped.Sweep(0, request.BatchSize, 0);
        };
        await plane.StartActiveAsync();

        await plane.RunUntilAsync(() => Volatile.Read(ref calls) >= 2, TimeSpan.FromSeconds(60), "the failing batch");
        await plane.SettleAsync();

        Assert.Equal(
            Enumerable.Repeat((TaskTerminalStatus.Failed, TaskTerminalReason.Fenced), batch),
            plane.Metrics.Terminals);
    }
}
