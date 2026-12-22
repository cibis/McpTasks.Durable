using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

/// <summary>
/// The scheduled leader of broker mode (CTL-057, CTL-059…066): timers on database times instead of the
/// 5 s cycle, the reads of STO-056…059 and the leader channel (HST-049, HST-050).
/// </summary>
public sealed class ScheduledLeaderTests
{
    private const int _timeout = 120_000;
    private const int _longTimeout = 240_000;

    private static readonly TimeSpan _second = TimeSpan.FromSeconds(1);

    /// <summary>An instance id below every <see cref="Guid.NewGuid"/> in practice: it leads where it is live.</summary>
    private static readonly Guid _lowest = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private static int Count(LeaderDatabase db, string name) => db.Plane.Log.Count(name);

    private static IReadOnlyList<Call> Of(LeaderDatabase db, string name) => db.Plane.Log.Of(name);

    // CTL-059, CTL-060, CTL-065

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-059")]
    [Trait("Req", "CTL-060")]
    [Trait("Req", "CTL-065")]
    public async Task Registration_ReadNamesThisInstance_RunsTheFullCheckThenSubscribesToTheLeaderChannel()
    {
        await using var db = new LeaderDatabase();
        db.SetTask(Guid.NewGuid(), queued: false, TimeSpan.FromHours(1));
        int? subscriptionsAtPageRead = null;
        db.OnPageRead = () => subscriptionsAtPageRead ??= db.Broker.LeaderSubscriptions;

        await db.StartLeadingAsync();
        await db.FullCheckReapedAsync();
        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.MarkDeadInstances) >= 1 && Count(db, Calls.DeleteDeadInstances) >= 1,
            TimeSpan.FromSeconds(30),
            "reaper steps 1 and 4");

        // The read that named it and the full check's own read (which it may share).
        Assert.True(db.Plane.State.IsLeader);
        Assert.InRange(Count(db, Calls.ReadLiveInstances), 1, 2);
        Assert.Equal(1, Count(db, Calls.ReadUnfinishedTasks));
        Assert.Equal(1, Count(db, Calls.ReadEarliestDeleteAfter));
        Assert.Equal(0, subscriptionsAtPageRead);
        Assert.Equal(1, db.Broker.LeaderSubscribeCalls);
        Assert.Equal(0, Count(db, Calls.IsLeader));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-059")]
    [Trait("Req", "CTL-060")]
    public async Task Follower_ReadNamesAnotherLeader_ReadsAgainOnlyAtItsLeaseEndPlusTwoSeconds()
    {
        await using var db = new LeaderDatabase();
        var leaseEnd = db.SetOther(_lowest, TimeSpan.FromSeconds(20), leads: true);
        await db.Plane.StartActiveAsync();
        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.ReadLiveInstances) >= 1, TimeSpan.FromSeconds(5), "the first read");

        // Up to just before the leader's lease end + 2 s: no further read, nothing of a leader.
        await db.Plane.RunToAsync(db.FiresAt(leaseEnd) - db.Plane.After(0, TimeSpan.FromMilliseconds(500)));
        Assert.Equal(1, Count(db, Calls.ReadLiveInstances));
        Assert.False(db.Plane.State.IsLeader);
        Assert.Equal(0, db.Broker.LeaderSubscribeCalls);
        Assert.Equal(0, Count(db, Calls.ReadUnfinishedTasks));

        // The leader renewed its lease: read at the old end + 2 s, then again at the new end + 2 s.
        var renewed = db.SetOther(_lowest, TimeSpan.FromSeconds(20), leads: true);
        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.ReadLiveInstances) >= 2, TimeSpan.FromSeconds(2), "the read at the lease end");
        Assert.InRange(Of(db, Calls.ReadLiveInstances)[1].At, db.FiresAt(leaseEnd), db.FiresAt(leaseEnd) + ControlPlaneHarness.Step.Ticks);

        // The leader is gone at its new lease end: the next read names this instance.
        db.RemoveOther(_lowest);
        await db.Plane.RunUntilAsync(
            () => db.Plane.State.IsLeader && db.Broker.LeaderSubscriptions == 1,
            TimeSpan.FromSeconds(25),
            "this instance to lead");
        // The read that named it, then possibly the full check's own read.
        Assert.InRange(Count(db, Calls.ReadLiveInstances), 3, 4);
        Assert.True(Of(db, Calls.ReadLiveInstances)[2].At >= db.FiresAt(renewed));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-059")]
    public async Task Follower_ReadNamesNoLeader_ReadsAgainAfterTheReaperInterval()
    {
        await using var db = new LeaderDatabase();
        db.SelfLive = false;
        await db.Plane.StartActiveAsync();

        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.ReadLiveInstances) >= 4, TimeSpan.FromSeconds(30), "four reads");

        var reads = Of(db, Calls.ReadLiveInstances);
        for (var i = 1; i < reads.Count; i++)
        {
            Assert.InRange(
                db.Plane.Between(reads[i - 1].At, reads[i].At),
                TimeSpan.FromSeconds(3.75),
                TimeSpan.FromSeconds(6.25));
        }

        Assert.False(db.Plane.State.IsLeader);
        Assert.Equal(0, db.Broker.LeaderSubscribeCalls);
    }

    // CTL-061

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-061")]
    public async Task LeaseCheck_InstanceRenewedItsLease_IsCheckedAgainAtTheNewEndWithoutReaping()
    {
        await using var db = new LeaderDatabase();
        var other = Guid.NewGuid();
        var leaseEnd = db.SetOther(other, TimeSpan.FromSeconds(30));
        await db.StartLeadingAsync();
        await db.FullCheckReapedAsync();
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(3));
        var reads = Count(db, Calls.ReadLiveInstances);
        var sweeps = Count(db, Calls.Sweep);

        await db.Plane.RunToAsync(db.FiresAt(leaseEnd) - db.Plane.After(0, TimeSpan.FromMilliseconds(500)));
        Assert.Equal(reads, Count(db, Calls.ReadLiveInstances));
        var renewed = db.SetOther(other, TimeSpan.FromSeconds(30));
        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.ReadLiveInstances) > reads, TimeSpan.FromSeconds(2), "the lease check");
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(reads + 1, Count(db, Calls.ReadLiveInstances));
        Assert.InRange(Of(db, Calls.ReadLiveInstances)[reads].At, db.FiresAt(leaseEnd), db.FiresAt(leaseEnd) + ControlPlaneHarness.Step.Ticks);
        Assert.Equal(sweeps, Count(db, Calls.Sweep));

        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.ReadLiveInstances) > reads + 1, TimeSpan.FromSeconds(25), "the next lease check");
        Assert.True(Of(db, Calls.ReadLiveInstances)[reads + 1].At >= db.FiresAt(renewed));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-061")]
    public async Task LeaseCheck_InstanceGone_RunsTheReaperSteps()
    {
        await using var db = new LeaderDatabase();
        var other = Guid.NewGuid();
        var leaseEnd = db.SetOther(other, TimeSpan.FromSeconds(30));
        await db.StartLeadingAsync();
        await db.FullCheckReapedAsync();
        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.MarkDeadInstances) >= 1 && Count(db, Calls.DeleteDeadInstances) >= 1,
            TimeSpan.FromSeconds(20),
            "reaper steps 1 and 4");
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(2));
        string[] steps = [Calls.MarkDeadInstances, Calls.Sweep, Calls.Expire, Calls.DeleteDeadInstances];
        var before = steps.Select(s => Count(db, s)).ToArray();

        await db.Plane.RunToAsync(db.At(leaseEnd));
        db.RemoveOther(other);
        await db.Plane.RunUntilAsync(
            () => steps.Select(s => Count(db, s)).Zip(before).All(p => p.First > p.Second),
            TimeSpan.FromSeconds(20),
            "the reaper steps after the lease check");

        Assert.True(Of(db, Calls.Sweep)[before[1]].At >= db.FiresAt(leaseEnd));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-060")]
    [Trait("Req", "CTL-061")]
    [Trait("Req", "HST-050")]
    public async Task LeaderChannel_InstanceRegistered_ChecksItsLeaseAtOnceAndAgainAtItsLeaseEnd()
    {
        await using var db = new LeaderDatabase();
        await db.StartLeadingAsync();
        var reads = Count(db, Calls.ReadLiveInstances);
        var other = Guid.NewGuid();
        var leaseEnd = db.SetOther(other, TimeSpan.FromSeconds(20));

        await db.SendToLeaderAsync(new McpTaskSignal(McpTaskSignalKind.InstanceRegistered, other));
        await db.Plane.WaitForAsync(() => Count(db, Calls.ReadLiveInstances) > reads, "the lease check");
        await db.Plane.RunToAsync(db.FiresAt(leaseEnd) - db.Plane.After(0, TimeSpan.FromMilliseconds(500)));
        Assert.Equal(reads + 1, Count(db, Calls.ReadLiveInstances));

        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.ReadLiveInstances) > reads + 1, TimeSpan.FromSeconds(2), "the check at its lease end");
    }

    // CTL-062, CTL-063

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-062")]
    [Trait("Req", "CTL-065")]
    public async Task Deadline_OfATaskReadInTheFullCheck_RunsTheTtlStepAtItsExpiryPlusTwoSeconds()
    {
        await using var db = new LeaderDatabase();
        var task = db.SetTask(Guid.NewGuid(), queued: false, TimeSpan.FromSeconds(40));
        await db.StartLeadingAsync();
        await db.FullCheckReapedAsync();
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(3));
        var expiries = Count(db, Calls.Expire);

        await db.Plane.RunToAsync(db.FiresAt(task.ExpiresAt) - db.Plane.After(0, TimeSpan.FromMilliseconds(500)));
        Assert.Equal(expiries, Count(db, Calls.Expire));
        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.Expire) > expiries, TimeSpan.FromSeconds(8), "the TTL step at the deadline");

        Assert.True(Of(db, Calls.Expire)[expiries].At >= db.FiresAt(task.ExpiresAt));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-063")]
    public async Task WakeUpCheck_NoneBeforeTenSeconds_ThenEveryTenSecondsOnOneReadAnnouncingEachReturnedTool()
    {
        await using var db = new LeaderDatabase();
        db.StaleTools = ["alpha", "beta"];
        await db.StartLeadingAsync();
        var read = Assert.Single(Of(db, Calls.ReadUnfinishedTasks)).At;

        // Nothing before 10 s after the full check (which ends at or after its task read).
        await db.Plane.RunToAsync(db.Plane.After(read, TimeSpan.FromSeconds(9.5)), _second);
        Assert.Empty(db.Broker.Announced);
        Assert.Equal(0, Count(db, Calls.ReadStaleQueuedTools));
        await db.Plane.RunUntilAsync(() => db.Broker.Announced.Count >= 2, TimeSpan.FromSeconds(6), "the first check");
        await db.Plane.RunUntilAsync(() => db.Broker.Announced.Count >= 6, TimeSpan.FromSeconds(25), "three checks");

        var checks = Of(db, Calls.ReadStaleQueuedTools);
        Assert.InRange(checks.Count, 3, 4);
        Assert.True(checks[0].At >= db.Plane.After(read, TimeSpan.FromSeconds(10)));
        Assert.All(checks, c => Assert.Equal(TimeSpan.FromSeconds(30), c.Argument<TimeSpan>(1)));
        for (var i = 1; i < checks.Count; i++)
        {
            Assert.InRange(
                db.Plane.Between(checks[i - 1].At, checks[i].At),
                TimeSpan.FromSeconds(9.5),
                TimeSpan.FromSeconds(10.75));
        }

        // One wake-up per tool and check, however many tasks a tool has.
        var perTool = db.Broker.Announced.GroupBy(w => w.ToolName).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(["alpha", "beta"], perTool.Keys.Order());
        Assert.Equal(perTool["alpha"], perTool["beta"]);
        Assert.InRange(perTool["alpha"], 3, 4);
        Assert.Equal(0, Count(db, Calls.ReadUnfinishedTask));
        Assert.Equal(1, Count(db, Calls.ReadUnfinishedTasks));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-063")]
    public async Task WakeUpCheck_NothingStale_ReadsAndAnnouncesNothing()
    {
        await using var db = new LeaderDatabase();
        await db.StartLeadingAsync();

        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.ReadStaleQueuedTools) >= 2, TimeSpan.FromSeconds(30), "two checks", _second);

        Assert.Empty(db.Broker.Announced);
        Assert.True(db.Plane.State.IsLeader);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-063")]
    public async Task WakeUpCheck_AnnounceFails_IsOnlyLoggedAndTheOtherToolsAreAnnounced()
    {
        await using var db = new LeaderDatabase();
        db.StaleTools = ["alpha", "beta", "gamma"];
        var failures = 0;
        db.Broker.BeforeAnnounce = (_, _) =>
            Interlocked.Increment(ref failures) == 1 ? throw new BrokerOutageException() : Task.CompletedTask;
        await db.StartLeadingAsync();

        await db.Plane.RunUntilAsync(
            () => db.Broker.Announced.Count >= 2, TimeSpan.FromSeconds(15), "the announces of the first check", _second);

        Assert.Equal(1, Count(db, Calls.ReadStaleQueuedTools));
        Assert.True(db.Plane.State.IsLeader);
        Assert.Equal(1, db.Broker.LeaderSubscribeCalls);
        Assert.Equal(1, Count(db, Calls.ReadUnfinishedTasks));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-063")]
    public async Task WakeUpCheck_ReadFails_IsOnlyLoggedAndTriedAgainAtTheNextCheck()
    {
        await using var db = new LeaderDatabase();
        db.StaleTools = ["alpha"];
        var failures = 0;
        db.OnStaleRead = () =>
        {
            if (Interlocked.Increment(ref failures) == 1)
            {
                throw new FakeDbException();
            }
        };
        await db.StartLeadingAsync();

        await db.Plane.RunUntilAsync(
            () => db.Broker.Announced.Count >= 1, TimeSpan.FromSeconds(30), "the check after the failed one", _second);

        var checks = Of(db, Calls.ReadStaleQueuedTools);
        Assert.Equal(2, checks.Count);
        Assert.InRange(
            db.Plane.Between(checks[0].At, checks[1].At), TimeSpan.FromSeconds(9.5), TimeSpan.FromSeconds(10.75));
        Assert.Equal(new McpTaskWork("alpha"), Assert.Single(db.Broker.Announced));
        Assert.True(db.Plane.State.IsLeader);
        Assert.Equal(1, db.Broker.LeaderSubscribeCalls);
        Assert.Equal(1, Count(db, Calls.ReadUnfinishedTasks));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-063")]
    [Trait("Req", "CTL-060")]
    public async Task WakeUpCheck_LeadershipEnds_StopsTheChecks()
    {
        await using var db = new LeaderDatabase();
        db.StaleTools = ["alpha"];
        await db.StartLeadingAsync();
        await db.Plane.RunUntilAsync(
            () => db.Broker.Announced.Count >= 1, TimeSpan.FromSeconds(15), "the first check", _second);
        db.SetOther(_lowest, TimeSpan.FromMinutes(10), leads: true);

        await db.SendToLeaderAsync(new McpTaskSignal(McpTaskSignalKind.InstanceRegistered, _lowest));
        await db.Plane.RunUntilAsync(
            () => !db.Plane.State.IsLeader && db.Broker.LeaderSubscriptions == 0,
            TimeSpan.FromSeconds(2),
            "the instance to stop leading");
        var reads = Count(db, Calls.ReadStaleQueuedTools);
        var announced = db.Broker.Announced.Count;
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(60), _second);

        Assert.Equal(reads, Count(db, Calls.ReadStaleQueuedTools));
        Assert.Equal(announced, db.Broker.Announced.Count);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-063")]
    [Trait("Req", "CTL-060")]
    [Trait("Req", "CTL-065")]
    public async Task WakeUpCheck_LeaderRestarts_IsScheduledAnewTenSecondsAfterTheFullCheck()
    {
        await using var db = new LeaderDatabase();
        db.EarliestDeleteAfter = db.Now + TimeSpan.FromSeconds(40);
        var fail = 1;
        db.Plane.Control.OnDeleteDueFinishedTasks = size =>
            Interlocked.Exchange(ref fail, 0) == 1 ? throw new FakeDbException() : size;
        await db.StartLeadingAsync();
        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.DeleteDueFinishedTasks) >= 1, TimeSpan.FromSeconds(60), "the failing step", _second);
        var failed = Of(db, Calls.DeleteDueFinishedTasks)[0].At;
        var checksBefore = Count(db, Calls.ReadStaleQueuedTools);

        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.ReadUnfinishedTasks) >= 2 && db.Plane.State.IsLeader,
            TimeSpan.FromSeconds(15),
            "the instance to lead again");
        var again = Of(db, Calls.ReadUnfinishedTasks)[1].At;
        Assert.Equal(checksBefore, Count(db, Calls.ReadStaleQueuedTools));
        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.ReadStaleQueuedTools) > checksBefore, TimeSpan.FromSeconds(15), "the first check", _second);

        Assert.True(failed < again);
        Assert.True(Of(db, Calls.ReadStaleQueuedTools)[checksBefore].At >= db.Plane.After(again, TimeSpan.FromSeconds(10)));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-060")]
    [Trait("Req", "CTL-062")]
    [Trait("Req", "CTL-063")]
    [Trait("Req", "HST-050")]
    public async Task LeaderChannel_TaskQueued_SetsOnlyItsDeadlineAndNoWakeUpCheck()
    {
        await using var db = new LeaderDatabase();
        await db.StartLeadingAsync();
        await db.FullCheckReapedAsync();
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(3));
        var expiries = Count(db, Calls.Expire);
        var task = db.SetTask(Guid.NewGuid(), queued: true, TimeSpan.FromSeconds(45), tool: "report");

        await db.SendToLeaderAsync(
            new McpTaskSignal(McpTaskSignalKind.TaskQueued, task.TaskId, ToolName: "report", ExpiresAt: task.ExpiresAt));
        await db.Plane.RunToAsync(db.FiresAt(task.ExpiresAt) - db.Plane.After(0, TimeSpan.FromMilliseconds(500)), _second);
        Assert.Equal(expiries, Count(db, Calls.Expire));
        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.Expire) > expiries, TimeSpan.FromSeconds(8), "the deadline", _second);

        Assert.True(Of(db, Calls.Expire)[expiries].At >= db.FiresAt(task.ExpiresAt));
        Assert.Empty(db.Broker.Announced);
        Assert.Equal(0, Count(db, Calls.ReadUnfinishedTask));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-061")]
    [Trait("Req", "CTL-060")]
    public async Task LeaderChannel_DuplicatedSignals_KeepOneLeaseCheckPerInstanceAndNoTaskRead()
    {
        await using var db = new LeaderDatabase();
        await db.StartLeadingAsync();
        db.Broker.DuplicateSignals = true;
        var task = db.SetTask(Guid.NewGuid(), queued: true, TimeSpan.FromHours(1));
        var other = Guid.NewGuid();
        var leaseEnd = db.SetOther(other, TimeSpan.FromSeconds(40));

        await db.SendToLeaderAsync(
            new McpTaskSignal(McpTaskSignalKind.TaskQueued, task.TaskId, ToolName: "echo", ExpiresAt: task.ExpiresAt));
        await db.SendToLeaderAsync(new McpTaskSignal(McpTaskSignalKind.InstanceRegistered, other));
        await db.Plane.RunToAsync(db.FiresAt(leaseEnd) + db.Plane.After(0, TimeSpan.FromSeconds(1)), _second);

        Assert.Equal(0, Count(db, Calls.ReadUnfinishedTask));
        var atLeaseEnd = Of(db, Calls.ReadLiveInstances).Count(c => c.At >= db.FiresAt(leaseEnd));
        Assert.Equal(1, atLeaseEnd);
    }

    // CTL-064

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-064")]
    public async Task Cleaner_RunsAtTheEarliestDeleteAfterPlusTwoSecondsAndThenReadsItAgain()
    {
        await using var db = new LeaderDatabase();
        var due = db.Now + TimeSpan.FromSeconds(60);
        db.EarliestDeleteAfter = due;
        await db.StartLeadingAsync();

        await db.Plane.RunToAsync(db.FiresAt(due) - db.Plane.After(0, TimeSpan.FromMilliseconds(500)), _second);
        Assert.Equal(0, Count(db, Calls.DeleteDueFinishedTasks));
        Assert.Equal(1, Count(db, Calls.ReadEarliestDeleteAfter));
        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.DeleteDueFinishedTasks) >= 1 && Count(db, Calls.ReadEarliestDeleteAfter) >= 2,
            TimeSpan.FromSeconds(10),
            "the cleaner run and the read after it");

        var run = Of(db, Calls.DeleteDueFinishedTasks)[0];
        Assert.True(run.At >= db.FiresAt(due));
        Assert.True(Of(db, Calls.ReadEarliestDeleteAfter)[1].Sequence > run.Sequence);
    }

    [Fact(Timeout = _longTimeout)]
    [Trait("Req", "CTL-064")]
    public async Task Cleaner_NothingFinished_RunsAtLeastEveryTenMinutes()
    {
        await using var db = new LeaderDatabase();
        await db.StartLeadingAsync();
        var start = db.Plane.Now;

        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.DeleteDueFinishedTasks) >= 2,
            TimeSpan.FromMinutes(21),
            "two cleaner runs",
            TimeSpan.FromSeconds(2.5));

        var runs = Of(db, Calls.DeleteDueFinishedTasks);
        Assert.True(db.Plane.Between(start, runs[0].At) <= TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(5));
        Assert.True(db.Plane.Between(runs[0].At, runs[1].At) <= TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(5));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-064")]
    [Trait("Req", "CTL-062")]
    public async Task Cleaner_ADeadlineFallsDueDuringABatch_RunsBeforeTheNextBatch()
    {
        await using var db = new LeaderDatabase(o => o.CleanerTimeBudget = TimeSpan.FromMinutes(5));
        var plane = db.Plane;
        var due = db.Now + TimeSpan.FromSeconds(20);
        db.EarliestDeleteAfter = due;
        var task = db.SetTask(Guid.NewGuid(), queued: false, TimeSpan.FromSeconds(35));
        var holds = new List<TaskCompletionSource>();
        plane.Control.OnDeleteDueFinishedTasks = static size => size;
        plane.Control.HoldDeleteDueFinishedTasks = _ =>
        {
            var hold = plane.NewPendingTask();
            lock (holds)
            {
                holds.Add(hold);
            }

            return hold.Task;
        };
        await db.StartLeadingAsync();
        await db.FullCheckReapedAsync();
        var expiries = Count(db, Calls.Expire);

        // The first batch is under way when the deadline falls due.
        await plane.RunUntilAsync(
            () => Count(db, Calls.DeleteDueFinishedTasks) >= 1, TimeSpan.FromSeconds(30), "the first batch");
        await plane.RunToAsync(db.FiresAt(task.ExpiresAt) + plane.After(0, TimeSpan.FromSeconds(1)));
        Assert.Equal(expiries, Count(db, Calls.Expire));
        Assert.Equal(1, Count(db, Calls.DeleteDueFinishedTasks));
        lock (holds)
        {
            holds[0].SetResult();
        }

        // A second batch would be held as well: the deadline must come first.
        await plane.WaitForAsync(
            () => Count(db, Calls.Expire) > expiries || Count(db, Calls.DeleteDueFinishedTasks) >= 2,
            "the deadline or the next batch");
        await plane.SettleAsync();

        Assert.True(Count(db, Calls.Expire) > expiries, "The deadline was held back by more than one batch.");
        var expire = Of(db, Calls.Expire)[expiries];
        var batches = Of(db, Calls.DeleteDueFinishedTasks);
        Assert.True(batches.Count < 2 || expire.Sequence < batches[1].Sequence);
    }

    // CTL-065

    [Fact(Timeout = _longTimeout)]
    [Trait("Req", "CTL-065")]
    public async Task SafetyScan_EveryThirtyMinutes_ReadsInstancesAndTasksAgainAndReaps()
    {
        await using var db = new LeaderDatabase();
        await db.StartLeadingAsync();
        await db.FullCheckReapedAsync();
        var start = Assert.Single(Of(db, Calls.ReadUnfinishedTasks)).At;

        await db.Plane.RunToAsync(db.Plane.After(start, TimeSpan.FromMinutes(29.9)), TimeSpan.FromSeconds(2.5));
        Assert.Equal(1, Count(db, Calls.ReadUnfinishedTasks));
        var reads = Count(db, Calls.ReadLiveInstances);
        var sweeps = Count(db, Calls.Sweep);
        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.ReadUnfinishedTasks) >= 2 && Count(db, Calls.Sweep) > sweeps,
            TimeSpan.FromSeconds(30),
            "the safety scan");

        Assert.True(Count(db, Calls.ReadLiveInstances) > reads);
        Assert.InRange(
            db.Plane.Between(start, Of(db, Calls.ReadUnfinishedTasks)[1].At),
            TimeSpan.FromMinutes(29.9),
            TimeSpan.FromMinutes(30.2));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-065")]
    [Trait("Req", "STO-057")]
    public async Task FullCheck_ManyUnfinishedTasks_ReadsEveryPageFromWhereTheLastEnded()
    {
        await using var db = new LeaderDatabase();
        var ids = Enumerable.Range(0, 2_500).Select(_ => Guid.NewGuid()).Order().ToArray();
        foreach (var id in ids)
        {
            db.SetTask(id, queued: false, TimeSpan.FromHours(1));
        }

        await db.StartLeadingAsync();

        // Each page starts after the last task of the one before; the short page is the last.
        var pages = Of(db, Calls.ReadUnfinishedTasks);
        var size = pages[0].Argument<int>(2);
        Assert.InRange(size, 1, 1_000);
        Assert.Equal((ids.Length / size) + 1, pages.Count);
        Assert.Equal(
            Enumerable.Range(0, pages.Count).Select(i => i == 0 ? (Guid?)null : ids[(i * size) - 1]),
            pages.Select(p => (Guid?)p.Arguments[1]));
        Assert.All(pages, p => Assert.Equal(size, p.Argument<int>(2)));
    }

    // CTL-060: losing leadership

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-060")]
    public async Task Leader_ReadNamesAnotherLeader_StopsLeadingAndDropsEveryTimer()
    {
        await using var db = new LeaderDatabase();
        var task = db.SetTask(Guid.NewGuid(), queued: true, TimeSpan.FromSeconds(50));
        db.StaleTools = ["echo"];
        db.EarliestDeleteAfter = db.Now + TimeSpan.FromSeconds(40);
        await db.StartLeadingAsync();
        await db.FullCheckReapedAsync();
        var expiries = Count(db, Calls.Expire);
        var leaseEnd = db.SetOther(_lowest, TimeSpan.FromMinutes(10), leads: true);

        // The lease check this signal causes reads the other leader.
        await db.SendToLeaderAsync(new McpTaskSignal(McpTaskSignalKind.InstanceRegistered, _lowest));
        await db.Plane.RunUntilAsync(
            () => !db.Plane.State.IsLeader && db.Broker.LeaderSubscriptions == 0,
            TimeSpan.FromSeconds(2),
            "the instance to stop leading");
        var reads = Count(db, Calls.ReadLiveInstances);
        var announced = db.Broker.Announced.Count;
        var checks = Count(db, Calls.ReadStaleQueuedTools);
        await db.Plane.RunToAsync(db.FiresAt(task.ExpiresAt) + db.Plane.After(0, TimeSpan.FromSeconds(30)), _second);

        Assert.Equal(announced, db.Broker.Announced.Count);
        Assert.Equal(checks, Count(db, Calls.ReadStaleQueuedTools));
        Assert.Equal(0, Count(db, Calls.ReadUnfinishedTask));
        Assert.Equal(expiries, Count(db, Calls.Expire));
        Assert.Equal(0, Count(db, Calls.DeleteDueFinishedTasks));
        Assert.Equal(reads, Count(db, Calls.ReadLiveInstances));
        Assert.True(db.Plane.Now < db.FiresAt(leaseEnd));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-060")]
    public async Task Leader_StepFails_StopsLeadingAndLooksForTheLeaderAfterTheReaperInterval()
    {
        await using var db = new LeaderDatabase();
        db.EarliestDeleteAfter = db.Now + TimeSpan.FromSeconds(40);
        var fail = 1;
        db.Plane.Control.OnDeleteDueFinishedTasks = size =>
            Interlocked.Exchange(ref fail, 0) == 1 ? throw new FakeDbException() : size;
        await db.StartLeadingAsync();
        var reads = Count(db, Calls.ReadLiveInstances);

        await db.Plane.RunUntilAsync(
            () => Count(db, Calls.DeleteDueFinishedTasks) >= 1, TimeSpan.FromSeconds(60), "the failing step", _second);
        var failed = Of(db, Calls.DeleteDueFinishedTasks)[0].At;
        await db.Plane.RunUntilAsync(
            () => db.Broker.LeaderSubscribeCalls >= 2 && db.Plane.State.IsLeader,
            TimeSpan.FromSeconds(15),
            "the instance to lead again");

        // The first subscription was disposed: one of the two is left.
        var again = Of(db, Calls.ReadLiveInstances)[reads].At;
        Assert.InRange(db.Plane.Between(failed, again), TimeSpan.FromSeconds(3.75), TimeSpan.FromSeconds(6.5));
        Assert.Equal(2, Count(db, Calls.ReadUnfinishedTasks));
        Assert.Equal(1, db.Broker.LeaderSubscriptions);
    }

    // CTL-066

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-066")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Registration_SendsInstanceRegisteredWithItsIdOnce(bool leads)
    {
        await using var db = new LeaderDatabase();
        if (!leads)
        {
            db.SetOther(_lowest, TimeSpan.FromHours(1), leads: true);
        }

        await db.Plane.StartActiveAsync();
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(40), _second);

        var sent = Assert.Single(db.Broker.LeaderSent);
        Assert.Equal(new McpTaskSignal(McpTaskSignalKind.InstanceRegistered, db.Plane.State.InstanceId), sent);
        Assert.Equal(leads, db.Plane.State.IsLeader);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-066")]
    public async Task Registration_InstanceRegisteredFails_IsOnlyLoggedAndNotRepeated()
    {
        await using var db = new LeaderDatabase();
        db.Broker.BeforeSend = (instance, _, _) =>
            instance == Guid.Empty ? throw new BrokerOutageException() : Task.CompletedTask;

        await db.StartLeadingAsync();
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(40), _second);

        Assert.Single(db.Broker.LeaderSent);
        Assert.True(db.Plane.State.IsActive);
        Assert.True(db.Plane.State.IsLeader);
        Assert.Equal(1, db.Broker.LeaderSubscribeCalls);
    }

    // CTL-057

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-057")]
    [Trait("Req", "STO-055")]
    public async Task Reaper_MovedTasksWithAReportedOwner_SendEndedToTheOwnerAfterTheHandOver()
    {
        var owner = Guid.NewGuid();
        var otherOwner = Guid.NewGuid();
        var swept = Reaped.One(TaskTerminalReason.InstanceDead) with { InstanceId = owner };
        var unowned = Reaped.One(TaskTerminalReason.InstanceDead);
        var expired = Reaped.One(TaskTerminalReason.Ttl) with { InstanceId = otherOwner };
        var sweeps = 0;
        var expiries = 0;
        await using var db = new LeaderDatabase();
        db.Plane.Provider.OnSweep = _ =>
            new SweepResult(Interlocked.Increment(ref sweeps) == 1 ? [swept, unowned] : []);
        db.Plane.Provider.OnExpire = _ => Interlocked.Increment(ref expiries) == 1 ? [expired] : [];
        var handedOverAtSend = new List<bool>();
        db.Broker.BeforeSend = (instance, signal, _) =>
        {
            if (instance == Guid.Empty)
            {
                // The leader channel (InstanceRegistered, CTL-066).
                return Task.CompletedTask;
            }

            lock (handedOverAtSend)
            {
                handedOverAtSend.Add(db.Plane.Notifier.Notified.Any(n => n.Task.TaskId == signal.TaskId));
            }

            return Task.CompletedTask;
        };

        await db.StartLeadingAsync();
        await db.Plane.RunUntilAsync(() => db.Broker.Sent.Count >= 2, TimeSpan.FromSeconds(30), "the Ended signals");
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            new[]
            {
                (owner, new McpTaskSignal(McpTaskSignalKind.Ended, swept.TaskId)),
                (otherOwner, new McpTaskSignal(McpTaskSignalKind.Ended, expired.TaskId)),
            }.OrderBy(s => s.Item2.TaskId),
            db.Broker.Sent.OrderBy(s => s.Signal.TaskId));
        Assert.Equal([true, true], handedOverAtSend);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-057")]
    public async Task Reaper_EndedSendFails_IsOnlyLoggedAndNotRepeated()
    {
        var owner = Guid.NewGuid();
        var swept = Reaped.One(TaskTerminalReason.InstanceDead) with { InstanceId = owner };
        var sweeps = 0;
        await using var db = new LeaderDatabase();
        db.Plane.Provider.OnSweep = _ =>
            new SweepResult(Interlocked.Increment(ref sweeps) == 1 ? [swept] : []);
        db.Broker.BeforeSend = (_, _, _) => throw new BrokerOutageException();

        await db.StartLeadingAsync();
        await db.Plane.RunUntilAsync(() => db.Broker.Sent.Count >= 1, TimeSpan.FromSeconds(30), "the Ended signal");
        await db.Plane.RunForAsync(TimeSpan.FromSeconds(40), _second);

        Assert.Single(db.Broker.Sent);
        Assert.True(db.Plane.State.IsLeader);
        Assert.Equal(1, db.Broker.LeaderSubscribeCalls);
        Assert.Single(db.Plane.Notifier.Notified);
    }
}
