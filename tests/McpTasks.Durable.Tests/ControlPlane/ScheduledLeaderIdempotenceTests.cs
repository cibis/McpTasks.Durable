using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

/// <summary>
/// The leader's handler of the leader channel is idempotent per signal (CTL-072): a signal delivered again, also
/// long after the first time, neither throws nor adds a timer nor runs a reaper step more than the timer does.
/// </summary>
public sealed class ScheduledLeaderIdempotenceTests
{
    private const int _timeout = 120_000;

    private static readonly TimeSpan _second = TimeSpan.FromSeconds(1);

    private static readonly Guid _lowest = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private static int Count(LeaderDatabase db, string name) => db.Plane.Log.Count(name);

    private static McpTaskSignal Queued(UnfinishedTask task) =>
        new(McpTaskSignalKind.TaskQueued, task.TaskId, ToolName: task.ToolName, ExpiresAt: task.ExpiresAt);

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-072")]
    [Trait("Req", "CTL-062")]
    public async Task TaskQueued_SameSignalThreeTimesAtDifferentTimes_GivesOneDeadlineAndOneReaperRun()
    {
        await using var db = new LeaderDatabase();
        await db.StartLeadingAsync();
        await db.FullCheckReapedAsync();
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(3));
        var expiries = Count(db, Calls.Expire);
        var task = db.SetTask(Guid.NewGuid(), queued: true, TimeSpan.FromSeconds(60), tool: "report");

        await db.SendToLeaderAsync(Queued(task));
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(10), _second);
        await db.SendToLeaderAsync(Queued(task));
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(20), _second);
        await db.SendToLeaderAsync(Queued(task));

        // Nothing before the deadline, whatever the signals did.
        await db.Plane.RunToAsync(db.FiresAt(task.ExpiresAt) - db.Plane.After(0, TimeSpan.FromMilliseconds(500)), _second);
        Assert.Equal(expiries, Count(db, Calls.Expire));
        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.Expire) > expiries, TimeSpan.FromSeconds(8), "the deadline", _second);
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(30), _second);

        Assert.Equal(expiries + 1, Count(db, Calls.Expire));
        Assert.Equal(0, Count(db, Calls.ReadUnfinishedTask));
        Assert.True(db.Plane.State.IsLeader);
        Assert.Equal(1, db.Broker.LeaderSubscribeCalls);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-072")]
    [Trait("Req", "CTL-062")]
    public async Task TaskQueued_DeliveredTwiceByTheBroker_GivesOneDeadlineAndOneReaperRun()
    {
        await using var db = new LeaderDatabase();
        await db.StartLeadingAsync();
        await db.FullCheckReapedAsync();
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(3));
        db.Broker.DuplicateSignals = true;
        var expiries = Count(db, Calls.Expire);
        var task = db.SetTask(Guid.NewGuid(), queued: true, TimeSpan.FromSeconds(40));

        await db.SendToLeaderAsync(Queued(task));
        await db.Plane.RunToAsync(db.FiresAt(task.ExpiresAt) + db.Plane.After(0, TimeSpan.FromSeconds(10)), _second);

        Assert.Equal(expiries + 1, Count(db, Calls.Expire));
        Assert.True(db.Plane.State.IsLeader);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-072")]
    [Trait("Req", "CTL-061")]
    public async Task InstanceRegistered_SameSignalTwice_GivesOneLeaseCheckAtTheLeaseEndAndNoReaping()
    {
        await using var db = new LeaderDatabase();
        await db.StartLeadingAsync();
        await db.FullCheckReapedAsync();
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(3));
        var other = Guid.NewGuid();
        var leaseEnd = db.SetOther(other, TimeSpan.FromSeconds(40));
        var signal = new McpTaskSignal(McpTaskSignalKind.InstanceRegistered, other);
        var sweeps = Count(db, Calls.Sweep);

        await db.SendToLeaderAsync(signal);
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(10), _second);
        await db.SendToLeaderAsync(signal);
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(3), _second);
        var readsBefore = Count(db, Calls.ReadLiveInstances);

        // From here to the lease end there is no read: the instance has one check, not two.
        await db.Plane.RunToAsync(db.FiresAt(leaseEnd) - db.Plane.After(0, TimeSpan.FromMilliseconds(500)), _second);
        Assert.Equal(readsBefore, Count(db, Calls.ReadLiveInstances));

        db.SetOther(other, TimeSpan.FromSeconds(300));
        await db.Plane.RunToAsync(db.FiresAt(leaseEnd) + db.Plane.After(0, TimeSpan.FromSeconds(5)), _second);

        Assert.Equal(readsBefore + 1, Count(db, Calls.ReadLiveInstances));
        Assert.Equal(sweeps, Count(db, Calls.Sweep));
        Assert.True(db.Plane.State.IsLeader);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-072")]
    [Trait("Req", "CTL-061")]
    public async Task InstanceRegistered_OfAnInstanceThatIsGone_RunsTheReaperStepsOnceForEachSignalCopy()
    {
        await using var db = new LeaderDatabase();
        await db.StartLeadingAsync();
        await db.FullCheckReapedAsync();
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(3));
        var other = Guid.NewGuid();
        var signal = new McpTaskSignal(McpTaskSignalKind.InstanceRegistered, other);

        // The instance is not live when the leader looks: it never has a lease check of its own.
        await db.SendToLeaderAsync(signal);
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(30), _second);
        var sweeps = Count(db, Calls.Sweep);
        await db.SendToLeaderAsync(signal);
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(30), _second);

        Assert.True(db.Plane.State.IsLeader);
        Assert.Equal(1, db.Broker.LeaderSubscribeCalls);
        // A late copy may run the reaper once more, never more than once for one copy.
        Assert.InRange(Count(db, Calls.Sweep) - sweeps, 0, 1);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-072")]
    [Trait("Req", "CTL-062")]
    public async Task TaskQueued_ExpiryPlusTwoSecondsAlreadyPast_FiresOnTheNextLoopWithoutThrowing()
    {
        await using var db = new LeaderDatabase();
        await db.StartLeadingAsync();
        await db.FullCheckReapedAsync();
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(3));
        var expiries = Count(db, Calls.Expire);
        var late = db.SetTask(Guid.NewGuid(), queued: true, -TimeSpan.FromSeconds(10));

        await db.SendToLeaderAsync(Queued(late));
        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.Expire) > expiries, TimeSpan.FromSeconds(5), "the deadline set at once", _second);
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(30), _second);

        Assert.Equal(expiries + 1, Count(db, Calls.Expire));
        Assert.True(db.Plane.State.IsLeader);
        Assert.Equal(1, db.Broker.LeaderSubscribeCalls);
        Assert.Equal(0, Count(db, Calls.ReadUnfinishedTask));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-072")]
    [Trait("Req", "CTL-062")]
    public async Task TaskQueued_RepeatedForATaskThatWasAlreadyReaped_ChangesNothing()
    {
        var reaped = Reaped.One(TaskTerminalReason.Ttl);
        var expiries = 0;
        await using var db = new LeaderDatabase();
        db.Plane.Provider.OnExpire = _ => Interlocked.Increment(ref expiries) == 1 ? [reaped] : [];
        var task = db.SetTask(reaped.TaskId, queued: false, TimeSpan.FromSeconds(30));
        await db.StartLeadingAsync();
        await db.FullCheckReapedAsync();
        var firstRuns = Count(db, Calls.Expire);

        // The deadline fires and reaps the task (the first Expire call of the full check returned it already, or the timer's).
        await db.Plane.RunToAsync(db.FiresAt(task.ExpiresAt) + db.Plane.After(0, TimeSpan.FromSeconds(3)), _second);
        await db.Plane.WaitForAsync(() => db.Plane.Notifier.Notified.Any(n => n.Task.TaskId == reaped.TaskId), "the reaped task");
        db.RemoveTask(reaped.TaskId);
        var notified = db.Plane.Notifier.Notified.Count;
        var runs = Count(db, Calls.Expire);
        Assert.True(runs >= firstRuns);

        // The same signal again, long after: the task is gone, nothing more is moved or notified.
        await db.SendToLeaderAsync(Queued(task));
        await db.SendToLeaderAsync(Queued(task));
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(30), _second);

        Assert.Equal(notified, db.Plane.Notifier.Notified.Count);
        Assert.InRange(Count(db, Calls.Expire) - runs, 0, 1);
        Assert.True(db.Plane.State.IsLeader);
        Assert.Equal(1, db.Broker.LeaderSubscribeCalls);
        Assert.Equal(1, db.Broker.LeaderSubscriptions);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-072")]
    [Trait("Req", "CTL-060")]
    public async Task LeaderSignals_AfterTheInstanceStoppedLeading_AreDropped()
    {
        await using var db = new LeaderDatabase();
        await db.StartLeadingAsync();
        await db.FullCheckReapedAsync();
        db.SetOther(_lowest, TimeSpan.FromMinutes(10), leads: true);
        await db.SendToLeaderAsync(new McpTaskSignal(McpTaskSignalKind.InstanceRegistered, _lowest));
        await db.Plane.RunUntilAsync(
            () => !db.Plane.State.IsLeader && db.Broker.LeaderSubscriptions == 0,
            TimeSpan.FromSeconds(2),
            "the instance to stop leading");
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(3), _second);
        var expiries = Count(db, Calls.Expire);
        var sweeps = Count(db, Calls.Sweep);
        var reads = Count(db, Calls.ReadLiveInstances);
        var late = db.SetTask(Guid.NewGuid(), queued: true, -TimeSpan.FromSeconds(10));

        await db.SendToLeaderAsync(Queued(late));
        await db.SendToLeaderAsync(new McpTaskSignal(McpTaskSignalKind.InstanceRegistered, Guid.NewGuid()));
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(20), _second);

        Assert.Equal(expiries, Count(db, Calls.Expire));
        Assert.Equal(sweeps, Count(db, Calls.Sweep));
        Assert.Equal(reads, Count(db, Calls.ReadLiveInstances));
        Assert.False(db.Plane.State.IsLeader);
        Assert.Equal(0, db.Broker.LeaderSubscriptions);
    }
}
