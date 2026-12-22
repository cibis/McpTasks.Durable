using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.Extensions.Logging;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

/// <summary>
/// Broker mode: the periodic poll of an instance that has a task of its own (CTL-071). The interval is
/// 30 s, jittered within 20 %: a poll is due 24 s to 36 s after the previous one.
/// </summary>
public sealed class BrokerPeriodicCheckTests
{
    private const int _timeout = 90_000;

    private static readonly TimeSpan _earliest = TimeSpan.FromSeconds(24);

    /// <summary>The longest interval (30 s + 20 %) plus a margin for the fake clock's steps.</summary>
    private static readonly TimeSpan _latest = TimeSpan.FromSeconds(40);

    private static ControlPlaneHarness NewPlane() =>
        new(broker: time => new InMemorySignalBroker(time));

    /// <summary>Starts, waits for the subscription and the first poll, and moves the clock one step.</summary>
    private static async Task StartPolledAsync(ControlPlaneHarness plane)
    {
        await plane.StartActiveAsync();
        await plane.RunUntilAsync(
            () => plane.InMemoryBroker.IsSubscribed(plane.State.InstanceId) && plane.Log.Count(Calls.Poll) >= 1,
            TimeSpan.FromSeconds(10),
            "the subscription and the poll");
        await plane.AdvanceAsync(ControlPlaneHarness.Step);
    }

    private static Task SignalAsync(ControlPlaneHarness plane, McpTaskSignal signal) =>
        plane.InMemoryBroker.SendAsync(plane.State.InstanceId, signal, TestContext.Current.CancellationToken);

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-071")]
    public async Task Check_TaskOfItsOwnAndLostCancelledSignal_CancelsTheEntryAbsentFromThePoll()
    {
        var taskId = Guid.NewGuid();
        await using var plane = NewPlane();
        await StartPolledAsync(plane);
        plane.Registry.Add(taskId);
        plane.InMemoryBroker.DropSignals(1);

        await SignalAsync(plane, new McpTaskSignal(McpTaskSignalKind.Cancelled, taskId));
        await plane.RunForAsync(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(taskId, plane.Registry.Cancelled);

        await plane.RunUntilAsync(() => plane.Registry.Cancelled.Contains(taskId), _latest, "the cancel by the periodic poll");
        Assert.Equal(2, plane.Log.Count(Calls.Poll));
        Assert.Equal(plane.State.InstanceId, plane.Log.Of(Calls.Poll)[1].Argument<Guid>(1));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-071")]
    public async Task Check_HeldWaitAndLostAnsweredSignal_HandsOverThePendingAnswer()
    {
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        await using var plane = NewPlane();
        await StartPolledAsync(plane);
        plane.Slots.WaitingCount = 1;
        plane.Provider.OnPoll = _ => [new InstancePollRow(taskId, requestId)];
        plane.InMemoryBroker.DropSignals(1);

        await SignalAsync(plane, new McpTaskSignal(McpTaskSignalKind.Answered, taskId, requestId));
        await plane.RunForAsync(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(plane.Log.Of(Calls.TryDeliverAnswer), c => c.Argument<Guid>(0) == taskId);

        await plane.RunUntilAsync(
            () => plane.Log.Of(Calls.TryDeliverAnswer)
                .Any(c => c.Argument<Guid>(0) == taskId && c.Argument<Guid>(1) == requestId),
            _latest,
            "the answer handed over by the periodic poll");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-071")]
    public async Task Check_NoTaskOfItsOwn_RunsNoPeriodicPoll()
    {
        await using var plane = NewPlane();
        await StartPolledAsync(plane);

        await plane.RunForAsync(TimeSpan.FromSeconds(150), TimeSpan.FromSeconds(1));

        Assert.Equal(1, plane.Log.Count(Calls.Poll));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-071")]
    public async Task Check_TaskOfItsOwnHasEnded_StopsPollingPeriodically()
    {
        var taskId = Guid.NewGuid();
        await using var plane = NewPlane();
        await StartPolledAsync(plane);
        plane.Registry.Add(taskId);
        await plane.RunUntilAsync(() => plane.Log.Count(Calls.Poll) >= 2, _latest, "the periodic poll");

        plane.Registry.Remove(taskId);
        await plane.RunForAsync(TimeSpan.FromSeconds(1));
        var polls = plane.Log.Count(Calls.Poll);
        await plane.RunForAsync(TimeSpan.FromSeconds(150), TimeSpan.FromSeconds(1));

        Assert.Equal(polls, plane.Log.Count(Calls.Poll));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-071")]
    public async Task Check_BrokerCallsFailAfterStartup_StillRunsAndActsOnThePoll()
    {
        var taskId = Guid.NewGuid();
        await using var plane = NewPlane();
        await StartPolledAsync(plane);
        plane.Registry.Add(taskId);
        plane.InMemoryBroker.Outage = true;

        await plane.RunUntilAsync(() => plane.Registry.Cancelled.Contains(taskId), _latest, "the cancel during the outage");

        Assert.NotEmpty(plane.InMemoryBroker.Failures);
        Assert.Equal(2, plane.Log.Count(Calls.Poll));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-071")]
    [Trait("Req", "CTL-055")]
    public async Task Check_SubscribeKeepsFailing_StillRunsAndActsOnThePoll()
    {
        var taskId = Guid.NewGuid();
        await using var plane = NewPlane();
        plane.InMemoryBroker.Outage = true;
        plane.Registry.Add(taskId);
        plane.Time.Advance(TimeSpan.FromSeconds(1));
        await plane.StartActiveAsync();

        await plane.RunUntilAsync(() => plane.Registry.Cancelled.Contains(taskId), _latest, "the cancel while subscribe fails");

        Assert.False(plane.InMemoryBroker.IsSubscribed(plane.State.InstanceId));
        Assert.Contains(plane.Log.Of(Calls.Poll), c => c.Argument<Guid>(1) == plane.State.InstanceId);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-071")]
    public async Task Check_WakeUpTakenDuringTheInterval_ClaimsAtOnceAndEveryClaimStillHappens()
    {
        await using var plane = NewPlane();
        await StartPolledAsync(plane);
        plane.Registry.Add(Guid.NewGuid());

        // One wake-up every 5 s across more than the longest interval: each one claims within 2 s,
        // whether or not the periodic poll falls between them.
        for (var i = 1; i <= 9; i++)
        {
            var claims = plane.Log.Count(Calls.Claim);
            await plane.InMemoryBroker.AnnounceWorkAsync(new McpTaskWork("echo"), TestContext.Current.CancellationToken);
            await plane.RunUntilAsync(() => plane.Log.Count(Calls.Claim) > claims, TimeSpan.FromSeconds(2), $"claim {i}");
            await plane.RunForAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(9, plane.Log.Count(Calls.Claim));
        Assert.Equal(9, plane.InMemoryBroker.Taken.Count);
        Assert.True(plane.Log.Count(Calls.Poll) >= 2, "the periodic poll did not run");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-071")]
    public async Task Check_NoFreeRunningSlot_StillRuns()
    {
        var taskId = Guid.NewGuid();
        await using var plane = NewPlane();
        plane.Options.MaxConcurrentTasks = 1;
        plane.Slots.RunningCount = 1;
        await StartPolledAsync(plane);
        plane.Registry.Add(taskId);

        await plane.RunUntilAsync(() => plane.Registry.Cancelled.Contains(taskId), _latest, "the cancel without a free slot");

        Assert.Equal(0, plane.Log.Count(Calls.Claim));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-071")]
    public async Task Check_EmptyToolCatalog_StillRuns()
    {
        var taskId = Guid.NewGuid();
        await using var plane = NewPlane();
        plane.Catalog.ToolNames = [];
        await StartPolledAsync(plane);
        plane.Registry.Add(taskId);

        await plane.RunUntilAsync(() => plane.Registry.Cancelled.Contains(taskId), _latest, "the cancel with no tools");

        Assert.Equal(0, plane.Log.Count(Calls.Claim));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-071")]
    public async Task Check_PollFails_IsLoggedAndRetriedOnlyAfterTheInterval()
    {
        var taskId = Guid.NewGuid();
        var fail = 0;
        await using var plane = NewPlane();
        await StartPolledAsync(plane);
        plane.Registry.Add(taskId);
        plane.Provider.OnPoll = _ => Volatile.Read(ref fail) == 1
            ? throw new InvalidOperationException("poll failed")
            : [];
        Volatile.Write(ref fail, 1);

        await plane.RunUntilAsync(() => plane.Log.Count(Calls.Poll) >= 2, _latest, "the failing poll");
        var failedAt = plane.Log.Of(Calls.Poll)[1].At;

        await plane.WaitForAsync(
            () => plane.Logs.Entries.Any(e => e.Level >= LogLevel.Warning),
            "the failure to be logged");
        await plane.RunForAsync(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1));
        Assert.Equal(2, plane.Log.Count(Calls.Poll));
        Assert.True(plane.State.IsActive);
        Assert.DoesNotContain(taskId, plane.Registry.Cancelled);

        Volatile.Write(ref fail, 0);
        await plane.RunUntilAsync(() => plane.Log.Count(Calls.Poll) >= 3, _latest, "the retry");

        Assert.True(plane.Between(failedAt, plane.Log.Of(Calls.Poll)[2].At) >= _earliest);
        await plane.WaitForAsync(() => plane.Registry.Cancelled.Contains(taskId), "the cancel by the retry");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-071")]
    [Trait("Req", "CTL-021")]
    public async Task Check_EntryCreatedAfterThePollBegan_IsNotCancelledByThatPoll()
    {
        var early = Guid.NewGuid();
        var late = Guid.NewGuid();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var plane = NewPlane();
        var gate = plane.NewGate();
        await StartPolledAsync(plane);
        plane.Registry.Add(early);
        plane.Provider.OnPoll = _ =>
        {
            entered.TrySetResult();
            gate.Wait();
            return [];
        };

        await plane.RunUntilAsync(() => entered.Task.IsCompleted, _latest, "the periodic poll to begin");
        plane.Time.Advance(TimeSpan.FromSeconds(1));
        plane.Registry.Add(late);
        gate.Release();

        await plane.WaitForAsync(() => plane.Registry.Cancelled.Contains(early), "the cancel of the earlier entry");
        await plane.SettleAsync();
        Assert.DoesNotContain(late, plane.Registry.Cancelled);
    }
}
