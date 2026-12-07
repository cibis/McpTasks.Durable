using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

/// <summary>The tasks of the reaper's moves, handed to Execution for the terminal callback.</summary>
public sealed class ReapedTaskHandOverTests
{
    private const int _timeout = 60_000;

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-049")]
    [Trait("Req", "HST-031")]
    public async Task Reaper_SweepAndTtlBatches_HandsEveryMovedTaskOverOnceWithItsOwnInstanceId()
    {
        await using var plane = new ControlPlaneHarness();
        var moved = new List<ReapedTask>();
        var sweeps = 0;
        var expiries = 0;
        IReadOnlyList<ReapedTask> Keep(IReadOnlyList<ReapedTask> tasks)
        {
            lock (moved)
            {
                moved.AddRange(tasks);
            }

            return tasks;
        }

        // A full batch and its repeat, then a later run with one task.
        plane.Provider.OnSweep = request => new SweepResult(Keep(Interlocked.Increment(ref sweeps) switch
        {
            1 => Reaped.Many(TaskTerminalReason.InstanceDead, request.BatchSize),
            2 => Reaped.Sweep(1, 1, 1).Tasks,
            3 => Reaped.Many(TaskTerminalReason.Drained, 1),
            _ => [],
        }));
        plane.Provider.OnExpire = request => Keep(Interlocked.Increment(ref expiries) switch
        {
            1 => Reaped.Many(TaskTerminalReason.Ttl, request.BatchSize),
            2 => Reaped.Many(TaskTerminalReason.Ttl, 2),
            3 => Reaped.Many(TaskTerminalReason.Ttl, 1),
            _ => [],
        });
        await plane.StartActiveAsync();

        await plane.RunUntilAsync(
            () => Volatile.Read(ref sweeps) >= 5 && Volatile.Read(ref expiries) >= 5,
            TimeSpan.FromSeconds(60),
            "five calls of each");

        var handedOver = plane.Notifier.Notified;
        lock (moved)
        {
            Assert.Equal(
                moved.OrderBy(task => task.TaskId), handedOver.Select(n => n.Task).OrderBy(task => task.TaskId));
        }

        Assert.All(handedOver, n => Assert.Equal(plane.State.InstanceId, n.InstanceId));
        Assert.Empty(plane.Log.Of(Calls.Read, Calls.ReadEndedTask, Calls.ReaderGet));
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-049")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reaper_BatchBeforeAFailingCall_IsHandedOverAndTheFailedCallHandsOverNothing(bool ttl)
    {
        await using var plane = new ControlPlaneHarness();
        var calls = 0;
        IReadOnlyList<ReapedTask> first = [];
        IReadOnlyList<ReapedTask> Move(int batchSize)
        {
            if (Interlocked.Increment(ref calls) > 1)
            {
                throw new FakeDbException();
            }

            first = Reaped.Many(ttl ? TaskTerminalReason.Ttl : TaskTerminalReason.Fenced, batchSize);
            return first;
        }

        if (ttl)
        {
            plane.Provider.OnExpire = request => Move(request.BatchSize);
        }
        else
        {
            plane.Provider.OnSweep = request => new SweepResult(Move(request.BatchSize));
        }

        await plane.StartActiveAsync();

        await plane.RunUntilAsync(() => Volatile.Read(ref calls) >= 3, TimeSpan.FromSeconds(60), "two failed calls");
        await plane.SettleAsync();

        Assert.Equal(
            first.Select(task => task.TaskId).Order(),
            plane.Notifier.Notified.Select(n => n.Task.TaskId).Order());
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-049")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reaper_InstanceFencedAndRegisteredAnewDuringTheCall_HandsOverWithTheLeadersId(bool ttl)
    {
        await using var plane = new ControlPlaneHarness();
        var gate = plane.NewGate();
        var armed = 1;
        var entered = 0;
        var tasks = Reaped.Many(ttl ? TaskTerminalReason.Ttl : TaskTerminalReason.InstanceDead, 3);
        IReadOnlyList<ReapedTask> Move()
        {
            if (Interlocked.Exchange(ref armed, 0) != 1)
            {
                return [];
            }

            Volatile.Write(ref entered, 1);
            gate.Wait();
            return tasks;
        }

        if (ttl)
        {
            plane.Provider.OnExpire = _ => Move();
        }
        else
        {
            plane.Provider.OnSweep = _ => new SweepResult(Move());
        }

        await plane.StartActiveAsync();
        var leader = plane.State.InstanceId;
        await plane.RunUntilAsync(() => Volatile.Read(ref entered) == 1, TimeSpan.FromSeconds(30), "the reaper call");
        var fenceOnce = 1;
        plane.Provider.OnHeartbeat = _ => Interlocked.Exchange(ref fenceOnce, 0) == 1 ? 0 : 1;
        await plane.RunUntilAsync(
            () => plane.State.InstanceId != leader && plane.State.IsActive,
            TimeSpan.FromSeconds(30),
            "the new registration");
        Assert.Empty(plane.Notifier.Notified);

        gate.Release();
        await plane.WaitForAsync(() => plane.Notifier.Notified.Count >= 3, "the hand over");
        await plane.RunForAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            tasks.Select(task => (task.TaskId, leader)).Order(),
            plane.Notifier.Notified.Select(n => (n.Task.TaskId, n.InstanceId)).Order());
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-049")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostStop_AskedForWhileAReaperCallRuns_StillHandsItsTasksOver(bool ttl)
    {
        await using var plane = new ControlPlaneHarness(o => o.TerminationGracePeriodSeconds = 0);
        var gate = plane.NewGate();
        var armed = 1;
        var entered = 0;
        var tasks = Reaped.Many(ttl ? TaskTerminalReason.Ttl : TaskTerminalReason.Fenced, 3);
        IReadOnlyList<ReapedTask> Move()
        {
            if (Interlocked.Exchange(ref armed, 0) != 1)
            {
                return [];
            }

            Volatile.Write(ref entered, 1);
            gate.Wait();
            return tasks;
        }

        if (ttl)
        {
            plane.Provider.OnExpire = _ => Move();
        }
        else
        {
            plane.Provider.OnSweep = _ => new SweepResult(Move());
        }

        await plane.StartActiveAsync();
        await plane.RunUntilAsync(() => Volatile.Read(ref entered) == 1, TimeSpan.FromSeconds(30), "the reaper call");

        // The stop waits, in real time, up to the control statement timeout (2 s) for the step.
        var stop = plane.StopAsync(TestContext.Current.CancellationToken);
        await plane.WaitForAsync(() => plane.Control.Marked.Count == 1, "the row to be marked");
        await plane.SettleAsync();
        gate.Release();
        await stop;

        await plane.WaitForAsync(() => plane.Notifier.Notified.Count >= 3, "the hand over");
        Assert.Equal(
            tasks.Select(task => task.TaskId).Order(),
            plane.Notifier.Notified.Select(n => n.Task.TaskId).Order());
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-049")]
    [Trait("Req", "EXE-036")]
    [InlineData("never ends")]
    [InlineData("blocks its thread")]
    [InlineData("throws")]
    public async Task Reaper_CallbackThatIsSlowOrFails_NeitherDelaysNorStopsTheReaper(string behaviour)
    {
        var gate = new Gate();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeTerminalCallback? callback = null;
        await using var plane = new ControlPlaneHarness(callback: log => callback = new FakeTerminalCallback(log)
        {
            OnEnded = _ =>
            {
                switch (behaviour)
                {
                    case "never ends":
                        return pending.Task;
                    case "blocks its thread":
                        gate.Wait();
                        return Task.CompletedTask;
                    default:
                        throw new InvalidDataException("reaper callback");
                }
            },
        });
        var sweeps = 0;
        // More tasks than callbacks may run at once.
        plane.Provider.OnSweep = _ => Interlocked.Increment(ref sweeps) == 1
            ? Reaped.Sweep(10, 10, 0)
            : new SweepResult([]);
        try
        {
            await plane.StartActiveAsync();
            await plane.RunUntilAsync(() => Volatile.Read(ref sweeps) >= 1, TimeSpan.FromSeconds(30), "the sweep");
            var from = plane.Now;

            await plane.RunUntilAsync(
                () => Volatile.Read(ref sweeps) >= 3, TimeSpan.FromSeconds(20), "two further reaper runs");

            Assert.True(plane.Between(from, plane.Now) < TimeSpan.FromSeconds(15));
            await plane.WaitForAsync(() => callback!.Contexts.Count > 0, "a callback");
        }
        finally
        {
            gate.Release();
            pending.TrySetResult();
        }
    }
}
