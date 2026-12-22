using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

/// <summary>Broker mode: the broker coordinator in place of the instance loop (CTL-051…055).</summary>
public sealed class BrokerCoordinatorTests
{
    private const int _timeout = 90_000;

    private static readonly string[] _tools = ["echo", "report"];

    private static ControlPlaneHarness NewPlane(Action<DurableTasksOptions>? configure = null) =>
        new(configure, broker: time => new InMemorySignalBroker(time));

    /// <summary>
    /// An instance that is never the leader (no read names it, CTL-059), so that only the coordinator
    /// and the readers of the statistics act.
    /// </summary>
    private static ControlPlaneHarness NewFollower()
    {
        var plane = NewPlane();
        plane.Control.OnIsLeader = static () => false;
        plane.Control.OnReadLiveInstances = static () => new LiveInstances([], null, DateTimeOffset.UnixEpoch);
        return plane;
    }

    /// <summary>
    /// Starts and waits until the registration's subscription and its poll are done, then moves the
    /// clock one step. A registry entry added before that poll ends, and absent from its result, is
    /// reconciled away (CTL-021, CTL-053), after which a signal for it may rightly do nothing.
    /// </summary>
    private static async Task StartPolledAsync(ControlPlaneHarness plane)
    {
        await plane.StartActiveAsync();
        await plane.RunUntilAsync(
            () => plane.InMemoryBroker.IsSubscribed(plane.State.InstanceId) && plane.Log.Count(Calls.Poll) >= 1,
            TimeSpan.FromSeconds(10),
            "the subscription and the poll");
        await plane.AdvanceAsync(ControlPlaneHarness.Step);
    }

    private static ClaimResult Tasks(int count) =>
        new(true, [.. Enumerable.Range(0, count).Select(i => new ClaimedTask(Guid.NewGuid(), new byte[] { 1 }, "echo", "1"))]);

    private static QueueStatistics Queued(long depth, TimeSpan? oldest = null) =>
        new(depth, depth > 0 ? oldest ?? TimeSpan.FromSeconds(1) : null, 10, 10, DateTimeOffset.UnixEpoch);

    private static Task SignalAsync(ControlPlaneHarness plane, McpTaskSignal signal) =>
        plane.InMemoryBroker.SendAsync(plane.State.InstanceId, signal, TestContext.Current.CancellationToken);

    private static Task WakeAsync(ControlPlaneHarness plane, string tool = "echo") =>
        plane.InMemoryBroker.AnnounceWorkAsync(new McpTaskWork(tool), TestContext.Current.CancellationToken);

    // CTL-051, CTL-052, HST-046

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-051")]
    [Trait("Req", "HST-046")]
    public async Task Publisher_WithAndWithoutBroker_IsEnabledOnlyWithOne()
    {
        await using var polling = new ControlPlaneHarness();
        await using var broker = NewPlane();

        Assert.False(polling.Publisher.IsEnabled);
        Assert.True(broker.Publisher.IsEnabled);
        await polling.Publisher.AnnounceWorkAsync("echo", TestContext.Current.CancellationToken);
        await polling.Publisher.NotifyAsync(
            Guid.NewGuid(), new McpTaskSignal(McpTaskSignalKind.Cancelled, Guid.NewGuid()), TestContext.Current.CancellationToken);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-051")]
    public async Task Publisher_WithBroker_PassesAnnouncementsAndSignalsAndThrowsWhenNotAccepted()
    {
        await using var plane = NewPlane();
        var instance = Guid.NewGuid();
        var signal = new McpTaskSignal(McpTaskSignalKind.Answered, Guid.NewGuid(), Guid.NewGuid());

        await plane.Publisher.AnnounceWorkAsync("report", TestContext.Current.CancellationToken);
        await plane.Publisher.NotifyAsync(instance, signal, TestContext.Current.CancellationToken);
        plane.InMemoryBroker.Outage = true;

        Assert.Equal(new McpTaskWork("report"), Assert.Single(plane.InMemoryBroker.Announced));
        Assert.Equal((instance, signal), Assert.Single(plane.InMemoryBroker.Sent));
        await Assert.ThrowsAnyAsync<Exception>(
            () => plane.Publisher.NotifyAsync(instance, signal, TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<Exception>(
            () => plane.Publisher.AnnounceWorkAsync("echo", TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-067")]
    public async Task Publisher_SendToLeader_GoesOnTheLeaderChannelAndThrowsWhenNotAccepted()
    {
        await using var plane = NewPlane();
        var signal = new McpTaskSignal(
            McpTaskSignalKind.TaskQueued, Guid.NewGuid(), ToolName: "echo", ExpiresAt: DateTimeOffset.UnixEpoch);

        await plane.Publisher.SendToLeaderAsync(signal, TestContext.Current.CancellationToken);
        plane.InMemoryBroker.Outage = true;

        Assert.Equal(signal, Assert.Single(plane.InMemoryBroker.LeaderSent));
        await Assert.ThrowsAnyAsync<Exception>(
            () => plane.Publisher.SendToLeaderAsync(signal, TestContext.Current.CancellationToken));
        plane.Publisher.TaskEnqueued();
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-067")]
    public async Task Publisher_WithoutBroker_SendToLeaderAndTaskEnqueuedDoNothing()
    {
        await using var plane = new ControlPlaneHarness();

        await plane.Publisher.SendToLeaderAsync(
            new McpTaskSignal(McpTaskSignalKind.InstanceRegistered, Guid.NewGuid()), TestContext.Current.CancellationToken);
        plane.Publisher.TaskEnqueued();
        plane.Publisher.TaskEnqueued();
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-052")]
    [Trait("Req", "HST-046")]
    public async Task BrokerMode_RunsNoPeriodicPoll()
    {
        await using var plane = NewPlane();
        await plane.StartActiveAsync();

        await plane.RunForAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(1, plane.Log.Count(Calls.Poll));
        Assert.True(plane.InMemoryBroker.ReceiveCalls > 0);
    }

    // CTL-053

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-053")]
    public async Task Registration_SubscribesForItsInstanceThenPollsOnce()
    {
        bool? subscribedAtPoll = null;
        await using var plane = NewPlane();
        plane.Provider.OnPoll = id =>
        {
            subscribedAtPoll ??= plane.InMemoryBroker.IsSubscribed(id);
            return [];
        };
        await plane.StartActiveAsync();

        await plane.RunUntilAsync(() => plane.Log.Count(Calls.Poll) >= 1, TimeSpan.FromSeconds(10), "the poll");

        Assert.Equal(plane.State.InstanceId, Assert.Single(plane.InMemoryBroker.Subscribed));
        Assert.Equal(plane.State.InstanceId, Assert.Single(plane.Log.Of(Calls.Poll)).Argument<Guid>(1));
        Assert.True(subscribedAtPoll);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-053")]
    [Trait("Req", "CTL-022")]
    [Trait("Req", "CTL-050")]
    public async Task StartupPoll_PendingAnswersAndUnknownTasks_AreHandedToExecution()
    {
        var answered = (Task: Guid.NewGuid(), Request: Guid.NewGuid());
        var unknown = Guid.NewGuid();
        await using var plane = NewPlane();
        plane.Provider.OnPoll = _ =>
        [
            new InstancePollRow(answered.Task, answered.Request),
            new InstancePollRow(unknown, null),
        ];
        await plane.StartActiveAsync();

        await plane.RunUntilAsync(
            () => plane.Log.Count(Calls.TryFailAbandoned) > 0 && plane.Log.Count(Calls.TryDeliverAnswer) > 0,
            TimeSpan.FromSeconds(10),
            "the poll's effects");

        Assert.Contains(
            plane.Log.Of(Calls.TryDeliverAnswer),
            c => c.Argument<Guid>(0) == answered.Task && c.Argument<Guid>(1) == answered.Request);
        Assert.Contains(plane.Log.Of(Calls.TryFailAbandoned), c => c.Argument<Guid>(0) == unknown);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-053")]
    [Trait("Req", "CTL-021")]
    public async Task StartupPoll_EntryAbsentFromTheResult_IsCancelled()
    {
        var gone = Guid.NewGuid();
        await using var plane = NewPlane();
        plane.Registry.Add(gone);

        // Strictly before the poll starts.
        plane.Time.Advance(TimeSpan.FromSeconds(1));
        await plane.StartActiveAsync();

        await plane.RunUntilAsync(() => plane.Registry.Cancelled.Contains(gone), TimeSpan.FromSeconds(10), "the cancel");
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-053")]
    [InlineData(McpTaskSignalKind.Cancelled)]
    [InlineData(McpTaskSignalKind.Ended)]
    public async Task Signal_CancelledOrEnded_CancelsTheRegistryEntry(McpTaskSignalKind kind)
    {
        var taskId = Guid.NewGuid();
        await using var plane = NewPlane();
        await StartPolledAsync(plane);
        plane.Registry.Add(taskId);

        await SignalAsync(plane, new McpTaskSignal(kind, taskId));

        await plane.WaitForAsync(() => plane.Registry.Cancelled.Contains(taskId), "the cancel");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-053")]
    public async Task Signal_Answered_IsHandedToExecution()
    {
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        await using var plane = NewPlane();
        await StartPolledAsync(plane);
        plane.Registry.Add(taskId);

        await SignalAsync(plane, new McpTaskSignal(McpTaskSignalKind.Answered, taskId, requestId));

        await plane.WaitForAsync(
            () => plane.Log.Of(Calls.TryDeliverAnswer)
                .Any(c => c.Argument<Guid>(0) == taskId && c.Argument<Guid>(1) == requestId),
            "the answer to be handed over");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-053")]
    [Trait("Req", "CTL-054")]
    public async Task Signal_AnsweredWhileTheTaskWaitsForASlot_IsHandedOverAgainOnceASlotIsFreeBeforeAnyClaim()
    {
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var taken = 0;
        await using var plane = NewPlane(o => o.MaxConcurrentTasks = 1);
        plane.Slots.RunningCount = 1;
        plane.Executor.OnTryDeliverAnswer = (task, _) =>
        {
            if (task != taskId)
            {
                return true;
            }

            if (plane.Slots.FreeRunningSlots == 0)
            {
                plane.Slots.AnswersWaitingForSlot = 1;
                return false;
            }

            plane.Slots.AnswersWaitingForSlot = 0;
            Interlocked.Exchange(ref taken, 1);
            return true;
        };
        await StartPolledAsync(plane);
        plane.Registry.Add(taskId);

        await SignalAsync(plane, new McpTaskSignal(McpTaskSignalKind.Answered, taskId, requestId));
        await plane.WaitForAsync(() => plane.Log.Count(Calls.TryDeliverAnswer) >= 1, "the first hand-over");
        await plane.RunForAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, Volatile.Read(ref taken));
        plane.Provider.OnStatistics = () => Queued(5);
        await WakeAsync(plane);
        Assert.Equal(0, plane.Log.Count(Calls.Claim));
        plane.Slots.RunningCount = 0;

        await plane.RunUntilAsync(() => Volatile.Read(ref taken) == 1, TimeSpan.FromSeconds(10), "the answer to be taken");
        await plane.RunUntilAsync(() => plane.Log.Count(Calls.Claim) > 0, TimeSpan.FromSeconds(15), "a claim");

        var delivered = plane.Log.Of(Calls.TryDeliverAnswer).Where(c => c.Argument<Guid>(0) == taskId).ToList();
        Assert.True(delivered.Count >= 2);
        Assert.True(delivered[^1].Sequence < plane.Log.Of(Calls.Claim)[0].Sequence);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-053")]
    [Trait("Req", "CTL-022")]
    public async Task AnswerWithoutSignal_WaitingForASlotWhenOneFrees_IsPolledOnceMoreAndHandedOverBeforeAnyClaim()
    {
        // An answer given on this instance: no signal tells of it (PRO-033, PRO-074).
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var taken = 0;
        await using var plane = NewPlane(o => o.MaxConcurrentTasks = 1);
        plane.Slots.RunningCount = 1;
        plane.Executor.OnTryDeliverAnswer = (task, _) =>
        {
            if (task != taskId || plane.Slots.FreeRunningSlots == 0)
            {
                return task != taskId;
            }

            plane.Slots.AnswersWaitingForSlot = 0;
            Interlocked.Exchange(ref taken, 1);
            return true;
        };
        await StartPolledAsync(plane);
        plane.Registry.Add(taskId);
        plane.Provider.OnPoll = _ => Volatile.Read(ref taken) == 0 ? [new InstancePollRow(taskId, requestId)] : [];
        plane.Slots.AnswersWaitingForSlot = 1;
        plane.Provider.OnStatistics = () => Queued(5);
        await WakeAsync(plane);

        // No slot free yet: no poll and no claim.
        await plane.RunForAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, plane.Log.Count(Calls.Poll));
        Assert.Equal(0, plane.Log.Count(Calls.Claim));
        plane.Slots.RunningCount = 0;

        await plane.RunUntilAsync(() => Volatile.Read(ref taken) == 1, TimeSpan.FromSeconds(10), "the answer to be taken");
        await plane.RunUntilAsync(() => plane.Log.Count(Calls.Claim) > 0, TimeSpan.FromSeconds(15), "a claim");

        var polls = plane.Log.Of(Calls.Poll);
        Assert.Equal(2, polls.Count);
        Assert.Equal(plane.State.InstanceId, polls[1].Argument<Guid>(1));
        var delivered = plane.Log.Of(Calls.TryDeliverAnswer)
            .Last(c => c.Argument<Guid>(0) == taskId && c.Argument<Guid>(1) == requestId);
        Assert.True(polls[1].Sequence < delivered.Sequence);
        Assert.True(delivered.Sequence < plane.Log.Of(Calls.Claim)[0].Sequence);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-053")]
    public async Task SlotFree_NoAnswerWaitsForASlot_RunsNoFurtherPoll()
    {
        await using var plane = NewPlane(o => o.MaxConcurrentTasks = 1);
        plane.Slots.RunningCount = 1;
        await StartPolledAsync(plane);
        await plane.RunForAsync(TimeSpan.FromSeconds(2));
        plane.Slots.RunningCount = 0;
        await WakeAsync(plane);

        await plane.RunUntilAsync(() => plane.Log.Count(Calls.Claim) > 0, TimeSpan.FromSeconds(15), "a claim");
        await plane.RunForAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, plane.Log.Count(Calls.Poll));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-053")]
    public async Task Signal_ForARegistrationThatIsNoLongerCurrent_IsIgnored()
    {
        var taskId = Guid.NewGuid();
        await using var plane = NewPlane();
        await plane.StartActiveAsync();
        var old = plane.State.InstanceId;
        var fenceOnce = 1;
        plane.Provider.OnHeartbeat = _ => Interlocked.Exchange(ref fenceOnce, 0) == 1 ? 0 : 1;
        await plane.RunUntilAsync(
            () => plane.State.InstanceId != old && plane.State.IsActive, TimeSpan.FromSeconds(30), "the new registration");
        await plane.RunUntilAsync(
            () => plane.InMemoryBroker.IsSubscribed(plane.State.InstanceId), TimeSpan.FromSeconds(10), "the new subscription");
        plane.Registry.Add(taskId);

        await plane.InMemoryBroker.SendAsync(
            old, new McpTaskSignal(McpTaskSignalKind.Cancelled, taskId), TestContext.Current.CancellationToken);
        await plane.InMemoryBroker.SendAsync(
            old, new McpTaskSignal(McpTaskSignalKind.Answered, taskId, Guid.NewGuid()), TestContext.Current.CancellationToken);
        await plane.RunForAsync(TimeSpan.FromSeconds(3));

        Assert.DoesNotContain(taskId, plane.Registry.Cancelled);
        Assert.DoesNotContain(plane.Log.Of(Calls.TryDeliverAnswer), c => c.Argument<Guid>(0) == taskId);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-053")]
    [Trait("Req", "HST-045")]
    public async Task Signal_Duplicated_IsHarmless()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await using var plane = NewPlane();
        await StartPolledAsync(plane);
        plane.InMemoryBroker.DuplicateSignals = true;
        plane.Registry.Add(first);
        plane.Registry.Add(second);

        await SignalAsync(plane, new McpTaskSignal(McpTaskSignalKind.Cancelled, first));
        await SignalAsync(plane, new McpTaskSignal(McpTaskSignalKind.Answered, second, Guid.NewGuid()));
        await plane.WaitForAsync(
            () => plane.Registry.Cancelled.Contains(first)
                && plane.Log.Of(Calls.TryDeliverAnswer).Any(c => c.Argument<Guid>(0) == second),
            "both signals");
        var third = Guid.NewGuid();
        plane.Registry.Add(third);
        await SignalAsync(plane, new McpTaskSignal(McpTaskSignalKind.Ended, third));

        await plane.WaitForAsync(() => plane.Registry.Cancelled.Contains(third), "the next signal");
        Assert.True(plane.State.IsActive);
        Assert.Equal(0, plane.Log.Count(Calls.CancelAll));
    }

    // CTL-054

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    public async Task Claim_NothingQueuedAndNoWakeUp_ClaimsNothing_ThenAWakeUpClaims()
    {
        await using var plane = NewPlane();
        await plane.StartActiveAsync();

        await plane.RunForAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, plane.Log.Count(Calls.Claim));
        await WakeAsync(plane);

        await plane.RunUntilAsync(() => plane.Log.Count(Calls.Claim) > 0, TimeSpan.FromSeconds(6), "the claim");
        var claim = plane.Log.Of(Calls.Claim)[0];
        Assert.Equal(plane.State.InstanceId, claim.Argument<Guid>(1));
        Assert.Equal(_tools, claim.Argument<string[]>(2).Order());
        Assert.Equal(new McpTaskWork("echo"), Assert.Single(plane.InMemoryBroker.Taken));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    public async Task Receive_WaitsAtMostFiveSeconds()
    {
        await using var plane = NewPlane();
        await plane.StartActiveAsync();

        await plane.RunForAsync(TimeSpan.FromSeconds(12));

        Assert.NotEmpty(plane.InMemoryBroker.MaxWaits);
        Assert.All(plane.InMemoryBroker.MaxWaits, wait => Assert.InRange(wait, TimeSpan.Zero, TimeSpan.FromSeconds(5)));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    public async Task Claim_LastClaimReturnedAsManyTasksAsAsked_ClaimsAgainAtOnceUntilOneReturnsFewer()
    {
        var claims = 0;
        await using var plane = NewPlane();
        plane.Provider.OnClaim = max => Interlocked.Increment(ref claims) <= 3 ? Tasks(max) : new ClaimResult(true, []);
        await plane.StartActiveAsync();

        await WakeAsync(plane);
        await plane.RunUntilAsync(() => Volatile.Read(ref claims) >= 4, TimeSpan.FromSeconds(2), "four claims");

        var calls = plane.Log.Of(Calls.Claim);
        Assert.Equal(calls[0].At, calls[3].At);
        Assert.Equal(48, plane.Log.Count(Calls.Start));
        await plane.RunForAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(4, plane.Log.Count(Calls.Claim));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    public async Task Claim_StatisticsShowQueuedWork_CauseNoClaim()
    {
        await using var plane = NewPlane();
        plane.Provider.OnStatistics = () => Queued(3);
        await plane.StartActiveAsync();
        _ = plane.Statistics.TryGetLatest(out _, out _);
        await plane.RunUntilAsync(
            () => plane.Statistics.TryGetLatest(out var latest, out _) && latest.Depth == 3,
            TimeSpan.FromSeconds(5),
            "statistics showing queued work");

        await plane.RunForAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(0, plane.Log.Count(Calls.Claim));
    }

    // CTL-068

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-068")]
    public async Task Statistics_NobodyReadsThem_AreNeverRefreshed()
    {
        await using var plane = NewFollower();
        await plane.StartActiveAsync();

        await plane.RunForAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(0, plane.Log.Count(Calls.Statistics));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-068")]
    public async Task Statistics_ReadFindsNone_ReturnsAtOnceAndOneRefreshEndsTheWakeUpWait()
    {
        await using var plane = NewFollower();
        await plane.StartActiveAsync();
        await plane.RunForAsync(TimeSpan.FromSeconds(1));
        Assert.True(plane.Time.HasTimerDueWithin(TimeSpan.FromSeconds(5)), "no wait for a wake-up");

        var found = plane.Statistics.TryGetLatest(out _, out _);
        found |= plane.Statistics.TryGetLatest(out _, out _);

        // Without moving the clock: the wait for a wake-up ends early for the refresh.
        Assert.False(found);
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Statistics) == 1, "the refresh");
        await plane.WaitForAsync(() => plane.Statistics.TryGetLatest(out _, out _), "the refreshed statistics");
        await plane.RunForAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, plane.Log.Count(Calls.Statistics));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-068")]
    public async Task Statistics_FreshRead_CausesNoRefreshAndAStaleReadExactlyOne()
    {
        await using var plane = NewFollower();
        await plane.StartActiveAsync();
        _ = plane.Statistics.TryGetLatest(out _, out _);
        await plane.RunUntilAsync(() => plane.Log.Count(Calls.Statistics) == 1, TimeSpan.FromSeconds(5), "the first refresh");

        await plane.RunForAsync(TimeSpan.FromSeconds(3));
        Assert.True(plane.Statistics.TryGetLatest(out _, out var age));
        Assert.True(age < TimeSpan.FromSeconds(5));
        await plane.RunForAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, plane.Log.Count(Calls.Statistics));

        await plane.RunForAsync(TimeSpan.FromSeconds(2));
        for (var i = 0; i < 3; i++)
        {
            Assert.True(plane.Statistics.TryGetLatest(out _, out var stale));
            Assert.True(stale >= TimeSpan.FromSeconds(5));
        }

        await plane.RunUntilAsync(() => plane.Log.Count(Calls.Statistics) == 2, TimeSpan.FromSeconds(5), "the second refresh");
        await plane.RunForAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(2, plane.Log.Count(Calls.Statistics));
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    [Trait("Req", "CTL-023")]
    [InlineData("running slots full")]
    [InlineData("waiting slots full")]
    [InlineData("answer waits for a slot")]
    [InlineData("no tools")]
    public async Task Claim_NotAllowed_NeitherReceivesNorClaimsEvenWithAWakeUpAndQueuedWork(string reason)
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

        plane.Provider.OnStatistics = () => Queued(3);
        await plane.StartActiveAsync();
        await WakeAsync(plane);

        await plane.RunForAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, plane.Log.Count(Calls.Claim));
        Assert.Equal(0, plane.InMemoryBroker.ReceiveCalls);
        Assert.Equal(1, plane.InMemoryBroker.QueuedWork);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-054")]
    [Trait("Req", "HST-045")]
    public async Task WakeUp_Duplicated_IsHarmless()
    {
        await using var plane = NewPlane();
        plane.InMemoryBroker.DuplicateWork = true;
        await plane.StartActiveAsync();

        await WakeAsync(plane);
        await plane.RunUntilAsync(() => plane.InMemoryBroker.QueuedWork == 0, TimeSpan.FromSeconds(12), "both wake-ups taken");
        await WakeAsync(plane);
        var before = plane.Log.Count(Calls.Claim);

        await plane.RunUntilAsync(() => plane.Log.Count(Calls.Claim) > before, TimeSpan.FromSeconds(12), "a further claim");
        Assert.True(plane.State.IsActive);
    }

    // CTL-055

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-055")]
    [Trait("Req", "HST-021")]
    public async Task Outage_ThirtySeconds_ReportsNotReachableSinceTheFirstFailureAndClaimsNothing()
    {
        await using var plane = NewPlane();
        plane.Provider.OnStatistics = () => Queued(3);
        await StartPolledAsync(plane);
        var running = Guid.NewGuid();
        plane.Registry.Add(running);

        // The periodic check of CTL-071 runs during the outage: the database still shows the task as ours.
        plane.Provider.OnPoll = _ => [new InstancePollRow(running, null)];
        await plane.RunForAsync(TimeSpan.FromSeconds(3));

        plane.InMemoryBroker.Outage = true;
        await plane.RunUntilAsync(() => plane.InMemoryBroker.Failures.Count > 0, TimeSpan.FromSeconds(10), "a failed broker call");
        var firstFailure = plane.InMemoryBroker.Failures[0];
        await plane.RunToAsync(plane.After(firstFailure, TimeSpan.FromSeconds(31)));
        await plane.RunForAsync(TimeSpan.FromSeconds(2));

        Assert.True(plane.State.DatabaseLastReachable <= firstFailure, "reachable after the first failure");
        var claims = plane.Log.Count(Calls.Claim);
        await plane.RunForAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(claims, plane.Log.Count(Calls.Claim));
        Assert.True(plane.State.DatabaseLastReachable <= firstFailure, "reachable during the outage");
        Assert.Equal(0, plane.Log.Count(Calls.CancelAll));
        Assert.Empty(plane.Registry.Cancelled);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-055")]
    [Trait("Req", "CTL-053")]
    public async Task Outage_BrokerAnswersAgain_EndsTheOutageAndPollsOnce()
    {
        await using var plane = NewPlane();
        await plane.StartActiveAsync();
        await plane.RunForAsync(TimeSpan.FromSeconds(1));
        plane.InMemoryBroker.Outage = true;
        await plane.RunUntilAsync(() => plane.InMemoryBroker.Failures.Count > 0, TimeSpan.FromSeconds(10), "a failed broker call");
        var firstFailure = plane.InMemoryBroker.Failures[0];
        await plane.RunToAsync(plane.After(firstFailure, TimeSpan.FromSeconds(35)));
        Assert.True(plane.State.DatabaseLastReachable <= firstFailure);
        var polls = plane.Log.Count(Calls.Poll);

        plane.InMemoryBroker.Outage = false;
        var back = plane.Now;

        await plane.RunUntilAsync(
            () => plane.State.DatabaseLastReachable > back && plane.Log.Count(Calls.Poll) > polls,
            TimeSpan.FromSeconds(20),
            "ready again, after a poll");
        await plane.RunForAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(polls + 1, plane.Log.Count(Calls.Poll));
    }

    // CTL-070

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-070")]
    [Trait("Req", "HST-021")]
    public async Task Readiness_BeforeTheFirstSubscribeSucceeds_ReportsNothingThenReachable()
    {
        await using var plane = NewPlane();
        plane.InMemoryBroker.Outage = true;
        await plane.StartActiveAsync();

        await plane.RunForAsync(TimeSpan.FromSeconds(5));
        Assert.True(plane.State.IsActive);
        Assert.False(plane.InMemoryBroker.IsSubscribed(plane.State.InstanceId));
        Assert.Null(plane.State.DatabaseLastReachable);
        plane.InMemoryBroker.Outage = false;

        await plane.RunUntilAsync(
            () => plane.InMemoryBroker.IsSubscribed(plane.State.InstanceId) && plane.State.DatabaseLastReachable is not null,
            TimeSpan.FromSeconds(20),
            "the subscription and readiness");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-070")]
    public async Task Readiness_NewRegistrationBeforeItsSubscribe_ReportsNothing()
    {
        await using var plane = NewPlane();
        await StartPolledAsync(plane);
        Assert.NotNull(plane.State.DatabaseLastReachable);
        var old = plane.State.InstanceId;
        var fenceOnce = 1;
        plane.InMemoryBroker.Outage = true;
        plane.Provider.OnHeartbeat = _ => Interlocked.Exchange(ref fenceOnce, 0) == 1 ? 0 : 1;

        await plane.RunUntilAsync(
            () => plane.State.InstanceId != old && plane.State.IsActive, TimeSpan.FromSeconds(30), "the new registration");
        await plane.RunForAsync(TimeSpan.FromSeconds(2));

        Assert.False(plane.InMemoryBroker.IsSubscribed(plane.State.InstanceId));
        Assert.Null(plane.State.DatabaseLastReachable);
        plane.InMemoryBroker.Outage = false;
        await plane.RunUntilAsync(
            () => plane.InMemoryBroker.IsSubscribed(plane.State.InstanceId) && plane.State.DatabaseLastReachable is not null,
            TimeSpan.FromSeconds(20),
            "the new subscription and readiness");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-070")]
    public async Task Readiness_PollingMode_IsReachableOnceRegisteredWithoutAnySubscribe()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();

        await plane.RunUntilAsync(
            () => plane.State.DatabaseLastReachable is not null, TimeSpan.FromSeconds(5), "readiness");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-055")]
    public async Task Outage_ShorterThanThirtySeconds_KeepsTheInstanceReachable()
    {
        await using var plane = NewPlane();
        await plane.StartActiveAsync();
        await plane.RunForAsync(TimeSpan.FromSeconds(1));
        plane.InMemoryBroker.Outage = true;
        await plane.RunUntilAsync(() => plane.InMemoryBroker.Failures.Count > 0, TimeSpan.FromSeconds(10), "a failed broker call");
        var firstFailure = plane.InMemoryBroker.Failures[0];

        await plane.RunToAsync(plane.After(firstFailure, TimeSpan.FromSeconds(20)));

        Assert.True(plane.State.DatabaseLastReachable > firstFailure);
    }
}
