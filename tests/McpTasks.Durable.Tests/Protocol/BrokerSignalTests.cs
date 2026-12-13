using System.Text.Json.Nodes;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.Tests.Protocol;

/// <summary>Protocol in broker mode: the announcements and signals it sends (PRO-072…075).</summary>
public sealed class BrokerSignalTests
{
    private const string SignalFailedMessage = "The instance running the task could not be told. Retry the request.";

    private static readonly JsonObject Decline = new() { ["action"] = "decline" };

    /// <summary>A harness with a fake publisher registered through its services hook.</summary>
    private static (ProtocolHarness Harness, FakeSignalPublisher Publisher) Create(bool enabled = true)
    {
        FakeSignalPublisher? publisher = null;
        var harness = new ProtocolHarness(
            services: services => services.AddSingleton<ISignalPublisher>(_ => publisher!));
        publisher = new FakeSignalPublisher(harness.Log, enabled);
        return (harness, publisher);
    }

    /// <summary>An active task of the default owner, run by <paramref name="instanceId"/> (none: queued).</summary>
    private static void PutActive(ProtocolHarness harness, Guid taskId, ActiveTaskStatus status, Guid? instanceId)
    {
        var claimed = instanceId is null ? (DateTimeOffset?)null : Snapshots.Created.AddSeconds(3);
        var row = new ActiveTaskRow(
            taskId,
            FakeOwnerResolver.Default.Issuer,
            FakeOwnerResolver.Default.Subject,
            status,
            instanceId,
            ProtocolHarness.ToolName,
            "1",
            new byte[] { 1 },
            null,
            Snapshots.Created,
            claimed,
            Snapshots.Created,
            Snapshots.Created + Snapshots.Ttl);
        harness.Reader.Put(
            taskId,
            FakeOwnerResolver.Default.Issuer,
            FakeOwnerResolver.Default.Subject,
            new ActiveTaskSnapshot(row) { RunningTime = claimed is null ? null : TimeSpan.FromSeconds(1) });
    }

    private static FinishedTaskSnapshot Finished(Guid taskId, TaskTerminalStatus status, Guid? instanceId) =>
        new(new FinishedTaskRow(
            taskId,
            FakeOwnerResolver.Default.Issuer,
            FakeOwnerResolver.Default.Subject,
            instanceId,
            ProtocolHarness.ToolName,
            status,
            TaskTerminalReason.None,
            null,
            Snapshots.Created,
            1000,
            instanceId is null ? null : 2000,
            Snapshots.Created.AddSeconds(30),
            null,
            Snapshots.Created + Snapshots.Ttl,
            Snapshots.Created + Snapshots.Ttl))
        {
            ResultLifetimeRemaining = TimeSpan.FromHours(1),
        };

    private static void AssertAcknowledged(McpReply reply) =>
        Assert.Equal("complete", reply.Success["resultType"]!.GetValue<string>());

    private static void AssertSignalFailed(McpReply reply)
    {
        Assert.Equal(-32603, reply.Code);
        Assert.Equal(SignalFailedMessage, reply.Message);
        Assert.Equal("signal_failed", reply.Data!["reason"]!.GetValue<string>());
        Assert.Equal(5, reply.Data!["retryAfterSeconds"]!.GetValue<int>());
    }

    private static bool WarningNames(ProtocolHarness harness, Guid taskId) =>
        harness.Logs.Entries.Any(e => e.Level == LogLevel.Warning
            && (e.Message.Contains(taskId.ToString("N"), StringComparison.OrdinalIgnoreCase)
                || e.Message.Contains(taskId.ToString("D"), StringComparison.OrdinalIgnoreCase)));

    /// <summary>Moves the fake clock in steps until the condition holds; at most a minute of fake time.</summary>
    private static async Task AdvanceUntilAsync(ProtocolHarness harness, Func<bool> condition, string what)
    {
        for (var i = 0; i < 60 && !condition(); i++)
        {
            harness.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        await ProtocolHarness.UntilAsync(condition, what);
    }

    // PRO-072

    [Fact]
    [Trait("Req", "PRO-072")]
    public async Task Call_Admitted_AnnouncesItsToolOnceAfterTheInsert()
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;

        _ = (await harness.CallToolAsync()).Success;
        await ProtocolHarness.UntilAsync(() => publisher.Announced.Count == 1, "the announcement");
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Equal(ProtocolHarness.ToolName, Assert.Single(publisher.Announced));
        var insert = Assert.Single(harness.Log.Of(Calls.Enqueue));
        Assert.True(insert.Sequence < Assert.Single(harness.Log.Of(FakeSignalPublisher.Announce)).Sequence);
    }

    [Fact]
    [Trait("Req", "PRO-072")]
    [Trait("Req", "PRO-075")]
    public async Task Call_AnnouncementHangs_ReplyDoesNotWaitAndTheTimeoutIsLoggedAsWarning()
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        var token = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        publisher.OnAnnounce = (_, cancellationToken) =>
        {
            token.TrySetResult(cancellationToken);
            return FakeSignalPublisher.HangAsync(cancellationToken);
        };

        var reply = await harness.CallToolAsync();

        Assert.Equal("task", reply.Success["resultType"]!.GetValue<string>());
        var taskId = Assert.Single(harness.Enqueued).TaskId;
        var given = await token.Task.WaitAsync(ProtocolHarness.RealLimit, TestContext.Current.CancellationToken);
        Assert.False(given.IsCancellationRequested);
        await AdvanceUntilAsync(harness, () => WarningNames(harness, taskId), "the warning naming the task");
        Assert.True(given.IsCancellationRequested);
        Assert.Single(publisher.Announced);
    }

    [Fact]
    [Trait("Req", "PRO-072")]
    public async Task Call_AnnouncementThrows_StillReturnsTheTaskAndLogsAWarning()
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        publisher.OnAnnounce = (_, _) => throw new InvalidOperationException("broker refused");

        var reply = await harness.CallToolAsync();

        Assert.Equal("task", reply.Success["resultType"]!.GetValue<string>());
        var taskId = Assert.Single(harness.Enqueued).TaskId;
        await ProtocolHarness.UntilAsync(() => WarningNames(harness, taskId), "the warning naming the task");
        Assert.Empty(harness.Metrics.Rejections);
    }

    [Fact]
    [Trait("Req", "PRO-072")]
    public async Task Call_Refused_AnnouncesNothing()
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        harness.State.Fence();

        _ = (await harness.CallToolAsync()).Failure;
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Empty(harness.Enqueued);
        Assert.Empty(publisher.Announced);
    }

    [Fact]
    [Trait("Req", "PRO-072")]
    public async Task Call_InsertFails_AnnouncesNothing()
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        harness.Provider.OnEnqueue = _ => throw new FakeDbException();

        _ = (await harness.CallToolAsync()).Failure;
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Empty(publisher.Announced);
    }

    [Fact]
    [Trait("Req", "PRO-072")]
    [Trait("Req", "PRO-073")]
    [Trait("Req", "PRO-074")]
    public async Task DisabledPublisher_CallCancelAndAnswer_AreNotSent()
    {
        var (harness, publisher) = Create(enabled: false);
        await using var disposal = harness;
        var elsewhere = Guid.NewGuid();
        var running = Guid.NewGuid();
        var waiting = Guid.NewGuid();
        PutActive(harness, running, ActiveTaskStatus.Working, elsewhere);
        PutActive(harness, waiting, ActiveTaskStatus.InputRequired, elsewhere);

        _ = (await harness.CallToolAsync()).Success;
        AssertAcknowledged(await harness.CancelAsync(running.ToString("N")));
        AssertAcknowledged(await harness.UpdateAsync(
            waiting.ToString("N"), new JsonObject { [Guid.NewGuid().ToString("N")] = Decline.DeepClone() }));
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Empty(harness.Log.Of(FakeSignalPublisher.Announce, FakeSignalPublisher.Notify));
    }

    // PRO-076

    [Theory]
    [Trait("Req", "PRO-076")]
    [Trait("Req", "CTL-067")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Call_Admitted_CallsTaskEnqueuedOnceBeforeTheReplyInBothModes(bool enabled)
    {
        var (harness, publisher) = Create(enabled);
        await using var disposal = harness;

        var reply = await harness.CallToolAsync();
        var atReply = publisher.EnqueuedCalls;
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Equal("task", reply.Success["resultType"]!.GetValue<string>());
        Assert.Equal(1, atReply);
        Assert.Equal(1, publisher.EnqueuedCalls);
        Assert.True(Assert.Single(harness.Log.Of(Calls.Enqueue)).Sequence
            < Assert.Single(harness.Log.Of(FakeSignalPublisher.Enqueued)).Sequence);
    }

    [Fact]
    [Trait("Req", "PRO-076")]
    public async Task Call_Admitted_SendsTaskQueuedToTheLeaderWithTheStoredExpiry()
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;

        _ = (await harness.CallToolAsync()).Success;
        await ProtocolHarness.UntilAsync(() => publisher.SentToLeader.Count == 1, "the TaskQueued signal");
        await Task.Delay(100, TestContext.Current.CancellationToken);

        var task = Assert.Single(harness.Enqueued);
        var signal = Assert.Single(publisher.SentToLeader);
        Assert.Equal(McpTaskSignalKind.TaskQueued, signal.Kind);
        Assert.Equal(task.TaskId, signal.TaskId);
        Assert.Equal(ProtocolHarness.ToolName, signal.ToolName);
        Assert.Equal(ProtocolHarness.StoredCreatedAt + task.Ttl, signal.ExpiresAt);
        Assert.Null(signal.RequestId);
    }

    [Theory]
    [Trait("Req", "PRO-076")]
    [InlineData("fails")]
    [InlineData("finds nothing")]
    [InlineData("finds it ended")]
    public async Task Call_ReadBackDidNotFindTheTaskActive_SendsNoTaskQueued(string readBack)
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        switch (readBack)
        {
            case "fails":
                harness.Reader.Failure = new FakeDbException();
                break;
            case "finds nothing":
                harness.Reader.OnGet = _ => Task.FromResult<TaskSnapshot?>(null);
                break;
            default:
                harness.Reader.OnGet = _ => Task.FromResult<TaskSnapshot?>(
                    Finished(Guid.NewGuid(), TaskTerminalStatus.Completed, Guid.NewGuid()));
                break;
        }

        var reply = await harness.CallToolAsync();
        await Task.Delay(200, TestContext.Current.CancellationToken);

        Assert.Equal("task", reply.Success["resultType"]!.GetValue<string>());
        Assert.Empty(publisher.SentToLeader);
        Assert.Equal(1, publisher.EnqueuedCalls);
    }

    [Theory]
    [Trait("Req", "PRO-076")]
    [Trait("Req", "PRO-075")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Call_TaskQueuedSendFailsOrHangs_IsOnlyLoggedAndTheReplyIsUnchanged(bool hangs)
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        var token = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        publisher.OnSendToLeader = (_, cancellationToken) =>
        {
            token.TrySetResult(cancellationToken);
            return hangs
                ? FakeSignalPublisher.HangAsync(cancellationToken)
                : throw new InvalidOperationException("broker refused");
        };

        var reply = await harness.CallToolAsync();

        var result = reply.Success;
        Assert.Equal("task", result["resultType"]!.GetValue<string>());
        Assert.Equal("working", result["status"]!.GetValue<string>());
        var taskId = Assert.Single(harness.Enqueued).TaskId;
        var given = await token.Task.WaitAsync(ProtocolHarness.RealLimit, TestContext.Current.CancellationToken);
        if (hangs)
        {
            await AdvanceUntilAsync(harness, () => given.IsCancellationRequested, "the 5 s deadline");
        }

        await ProtocolHarness.UntilAsync(() => WarningNames(harness, taskId), "the warning naming the task");
        Assert.Empty(harness.Metrics.Rejections);
    }

    [Fact]
    [Trait("Req", "PRO-076")]
    public async Task Call_Refused_NeitherNudgesNorSends()
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        harness.State.Fence();

        _ = (await harness.CallToolAsync()).Failure;
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Equal(0, publisher.EnqueuedCalls);
        Assert.Empty(publisher.SentToLeader);
    }

    [Fact]
    [Trait("Req", "PRO-076")]
    public async Task Call_DisabledPublisher_SendsNoTaskQueued()
    {
        var (harness, publisher) = Create(enabled: false);
        await using var disposal = harness;

        _ = (await harness.CallToolAsync()).Success;
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Empty(publisher.SentToLeader);
    }

    // PRO-073

    [Fact]
    [Trait("Req", "PRO-073")]
    public async Task Cancel_TaskRunningOnAnotherInstance_SendsCancelledAfterTheRegistryCancel()
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        var taskId = Guid.NewGuid();
        var elsewhere = Guid.NewGuid();
        PutActive(harness, taskId, ActiveTaskStatus.Working, elsewhere);

        AssertAcknowledged(await harness.CancelAsync(taskId.ToString("N")));

        var sent = Assert.Single(publisher.Notified);
        Assert.Equal(elsewhere, sent.InstanceId);
        Assert.Equal(new McpTaskSignal(McpTaskSignalKind.Cancelled, taskId), sent.Signal);
        var notify = Assert.Single(harness.Log.Of(FakeSignalPublisher.Notify));
        Assert.True(Assert.Single(harness.Log.Of(Calls.Move)).Sequence < notify.Sequence);
        Assert.True(Assert.Single(harness.Log.Of(Calls.Cancel)).Sequence < notify.Sequence);
        Assert.True(Assert.Single(harness.Log.Of(Calls.TaskTerminal)).Sequence < notify.Sequence);
    }

    [Fact]
    [Trait("Req", "PRO-073")]
    public async Task Cancel_TaskRunningOnThisInstance_SendsNothing()
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        var taskId = Guid.NewGuid();
        PutActive(harness, taskId, ActiveTaskStatus.Working, harness.State.InstanceId);

        AssertAcknowledged(await harness.CancelAsync(taskId.ToString("N")));

        Assert.Empty(publisher.Notified);
        Assert.Equal(taskId, Assert.Single(harness.Registry.Cancelled));
    }

    [Fact]
    [Trait("Req", "PRO-073")]
    public async Task Cancel_QueuedTaskClaimedMeanwhile_ReadsTheFinishedRowAfterTheMoveAndSignalsItsInstance()
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        var taskId = Guid.NewGuid();
        var claimer = Guid.NewGuid();
        PutActive(harness, taskId, ActiveTaskStatus.Queued, null);
        harness.Provider.OnRead = (id, _, _) => Finished(id, TaskTerminalStatus.Cancelled, claimer);

        AssertAcknowledged(await harness.CancelAsync(taskId.ToString("N")));

        var move = Assert.Single(harness.Log.Of(Calls.Move));
        var read = Assert.Single(harness.Log.Of(Calls.Read));
        Assert.True(move.Sequence < read.Sequence);
        Assert.Equal(taskId, read.Argument<Guid>(1));
        var sent = Assert.Single(publisher.Notified);
        Assert.Equal((claimer, new McpTaskSignal(McpTaskSignalKind.Cancelled, taskId)), sent);
        Assert.True(read.Sequence < Assert.Single(harness.Log.Of(FakeSignalPublisher.Notify)).Sequence);
    }

    [Fact]
    [Trait("Req", "PRO-073")]
    public async Task Cancel_QueuedTaskNeverClaimed_SendsNothing()
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        var taskId = Guid.NewGuid();
        PutActive(harness, taskId, ActiveTaskStatus.Queued, null);
        harness.Provider.OnRead = (id, _, _) => Finished(id, TaskTerminalStatus.Cancelled, null);

        AssertAcknowledged(await harness.CancelAsync(taskId.ToString("N")));

        Assert.Empty(publisher.Notified);
    }

    [Fact]
    [Trait("Req", "PRO-073")]
    [Trait("Req", "PRO-075")]
    public async Task Cancel_QueuedTaskAndTheReadAfterTheMoveFails_EndsWithSignalFailed()
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        var taskId = Guid.NewGuid();
        PutActive(harness, taskId, ActiveTaskStatus.Queued, null);
        harness.Provider.OnRead = (_, _, _) => throw new FakeDbException();

        var reply = await harness.CancelAsync(taskId.ToString("N"));

        AssertSignalFailed(reply);
        Assert.Single(harness.Log.Of(Calls.Move));
        Assert.Empty(publisher.Notified);
    }

    [Fact]
    [Trait("Req", "PRO-073")]
    [Trait("Req", "PRO-041")]
    public async Task Cancel_TaskAlreadyCancelled_SignalsTheFinishedRowsInstanceAgainAndChangesNothing()
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        var taskId = Guid.NewGuid();
        var elsewhere = Guid.NewGuid();
        var finished = Finished(taskId, TaskTerminalStatus.Cancelled, elsewhere);
        harness.Reader.Put(taskId, FakeOwnerResolver.Default.Issuer, FakeOwnerResolver.Default.Subject, finished);
        harness.Provider.OnRead = (_, _, _) => finished;
        harness.Provider.OnMove = (_, _) => Task.FromResult(MoveOutcome.AlreadyEnded);

        AssertAcknowledged(await harness.CancelAsync(taskId.ToString("N")));
        AssertAcknowledged(await harness.CancelAsync(taskId.ToString("N")));

        Assert.Equal(
            [(elsewhere, new McpTaskSignal(McpTaskSignalKind.Cancelled, taskId)),
             (elsewhere, new McpTaskSignal(McpTaskSignalKind.Cancelled, taskId))],
            publisher.Notified);
        Assert.Empty(harness.Registry.Cancelled);
        Assert.Equal(0, harness.Log.Count(Calls.TaskTerminal));
    }

    [Fact]
    [Trait("Req", "PRO-073")]
    [Trait("Req", "PRO-041")]
    public async Task Cancel_TaskAlreadyCompleted_SendsNothing()
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        var taskId = Guid.NewGuid();
        var finished = Finished(taskId, TaskTerminalStatus.Completed, Guid.NewGuid());
        harness.Reader.Put(taskId, FakeOwnerResolver.Default.Issuer, FakeOwnerResolver.Default.Subject, finished);
        harness.Provider.OnRead = (_, _, _) => finished;
        harness.Provider.OnMove = (_, _) => Task.FromResult(MoveOutcome.AlreadyEnded);

        AssertAcknowledged(await harness.CancelAsync(taskId.ToString("N")));

        Assert.Empty(publisher.Notified);
    }

    // PRO-074

    [Theory]
    [Trait("Req", "PRO-074")]
    [InlineData(AnswerWriteOutcome.Written)]
    [InlineData(AnswerWriteOutcome.AlreadyAnswered)]
    public async Task Update_AnswerForATaskOnAnotherInstance_SendsAnsweredAfterTheWrite(object outcome)
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var elsewhere = Guid.NewGuid();
        PutActive(harness, taskId, ActiveTaskStatus.InputRequired, elsewhere);
        harness.Provider.OnWriteAnswer = _ => (AnswerWriteOutcome)outcome;

        AssertAcknowledged(await harness.UpdateAsync(
            taskId.ToString("N"), new JsonObject { [requestId.ToString("N")] = Decline.DeepClone() }));

        var sent = Assert.Single(publisher.Notified);
        Assert.Equal((elsewhere, new McpTaskSignal(McpTaskSignalKind.Answered, taskId, requestId)), sent);
        Assert.True(Assert.Single(harness.Log.Of(Calls.WriteAnswer)).Sequence
            < Assert.Single(harness.Log.Of(FakeSignalPublisher.Notify)).Sequence);
    }

    [Fact]
    [Trait("Req", "PRO-074")]
    public async Task Update_RepeatedAnswer_RepeatsTheSend()
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var elsewhere = Guid.NewGuid();
        PutActive(harness, taskId, ActiveTaskStatus.InputRequired, elsewhere);
        var answers = new JsonObject { [requestId.ToString("N")] = Decline.DeepClone() };

        AssertAcknowledged(await harness.UpdateAsync(taskId.ToString("N"), (JsonObject)answers.DeepClone()));
        harness.Provider.OnWriteAnswer = _ => AnswerWriteOutcome.AlreadyAnswered;
        AssertAcknowledged(await harness.UpdateAsync(taskId.ToString("N"), (JsonObject)answers.DeepClone()));

        Assert.Equal(2, publisher.Notified.Count);
        Assert.All(publisher.Notified, n => Assert.Equal(elsewhere, n.InstanceId));
    }

    [Fact]
    [Trait("Req", "PRO-074")]
    public async Task Update_AnswerForATaskOnThisInstance_SendsNothing()
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        var taskId = Guid.NewGuid();
        PutActive(harness, taskId, ActiveTaskStatus.InputRequired, harness.State.InstanceId);

        AssertAcknowledged(await harness.UpdateAsync(
            taskId.ToString("N"), new JsonObject { [Guid.NewGuid().ToString("N")] = Decline.DeepClone() }));

        Assert.Empty(publisher.Notified);
        Assert.Single(harness.Log.Of(Calls.TryDeliverAnswer));
    }

    [Fact]
    [Trait("Req", "PRO-074")]
    public async Task Update_AnswerNotWrittenBecauseTheTaskEnded_SendsNothing()
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        var taskId = Guid.NewGuid();
        PutActive(harness, taskId, ActiveTaskStatus.InputRequired, Guid.NewGuid());
        harness.Provider.OnWriteAnswer = _ => AnswerWriteOutcome.TaskNotActive;

        AssertAcknowledged(await harness.UpdateAsync(
            taskId.ToString("N"), new JsonObject { [Guid.NewGuid().ToString("N")] = Decline.DeepClone() }));

        Assert.Empty(publisher.Notified);
    }

    // PRO-075

    [Theory]
    [Trait("Req", "PRO-075")]
    [Trait("Req", "PRO-073")]
    [Trait("Req", "PRO-074")]
    [InlineData("cancel")]
    [InlineData("update")]
    public async Task Send_Throws_EndsTheCallWithSignalFailedAfterTheWrite(string method)
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        var taskId = Guid.NewGuid();
        var failure = new InvalidOperationException("broker refused");
        PutActive(
            harness,
            taskId,
            method == "cancel" ? ActiveTaskStatus.Working : ActiveTaskStatus.InputRequired,
            Guid.NewGuid());
        publisher.OnNotify = (_, _, _) => throw failure;

        var reply = method == "cancel"
            ? await harness.CancelAsync(taskId.ToString("N"))
            : await harness.UpdateAsync(
                taskId.ToString("N"), new JsonObject { [Guid.NewGuid().ToString("N")] = Decline.DeepClone() });

        AssertSignalFailed(reply);
        Assert.DoesNotContain("broker refused", reply.Failure.ToJsonString(), StringComparison.Ordinal);
        Assert.Single(harness.Log.Of(method == "cancel" ? Calls.Move : Calls.WriteAnswer));
        Assert.Empty(harness.Metrics.Rejections);
        Assert.Contains(harness.Logs.Entries, e => e.Level == LogLevel.Warning);
    }

    [Theory]
    [Trait("Req", "PRO-075")]
    [InlineData("cancel")]
    [InlineData("update")]
    public async Task Send_NotDoneWithinFiveSeconds_IsCancelledAndEndsTheCallWithSignalFailed(string method)
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        var taskId = Guid.NewGuid();
        PutActive(
            harness,
            taskId,
            method == "cancel" ? ActiveTaskStatus.Working : ActiveTaskStatus.InputRequired,
            Guid.NewGuid());
        var token = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        publisher.OnNotify = (_, _, cancellationToken) =>
        {
            token.TrySetResult(cancellationToken);
            return FakeSignalPublisher.HangAsync(cancellationToken);
        };

        var call = method == "cancel"
            ? harness.CancelAsync(taskId.ToString("N"))
            : harness.UpdateAsync(
                taskId.ToString("N"), new JsonObject { [Guid.NewGuid().ToString("N")] = Decline.DeepClone() });
        var given = await token.Task.WaitAsync(ProtocolHarness.RealLimit, TestContext.Current.CancellationToken);

        harness.Time.Advance(TimeSpan.FromSeconds(4.9));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(given.IsCancellationRequested);
        Assert.False(call.IsCompleted);
        harness.Time.Advance(TimeSpan.FromSeconds(0.2));

        AssertSignalFailed(await call);
        Assert.True(given.IsCancellationRequested);
        Assert.Empty(harness.Metrics.Rejections);
    }

    [Fact]
    [Trait("Req", "PRO-075")]
    public async Task Send_ClientCancelsTheRequest_SendIsCancelledAndTheCallDoesNotEndWithSignalFailed()
    {
        var (harness, publisher) = Create();
        await using var disposal = harness;
        var taskId = Guid.NewGuid();
        PutActive(harness, taskId, ActiveTaskStatus.Working, Guid.NewGuid());
        var token = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        publisher.OnNotify = (_, _, cancellationToken) =>
        {
            token.TrySetResult(cancellationToken);
            return FakeSignalPublisher.HangAsync(cancellationToken);
        };

        var call = harness.CancelAsync(taskId.ToString("N"));
        var given = await token.Task.WaitAsync(ProtocolHarness.RealLimit, TestContext.Current.CancellationToken);
        await harness.Connection.CancelRequestAsync(harness.Connection.LastRequestId);
        await ProtocolHarness.UntilAsync(() => given.IsCancellationRequested, "the send to be cancelled");

        var first = await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
        if (first == call)
        {
            var reply = await call;
            Assert.NotEqual("signal_failed", reply.Error?["data"]?["reason"]?.GetValue<string>());
        }
    }
}
