using System.Text;
using System.Text.Json.Nodes;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.Tests.Protocol;

public sealed class UpdateAndCancelTests
{
    private static JsonObject Accept(string name) => new()
    {
        ["action"] = "accept",
        ["content"] = new JsonObject { ["name"] = name },
    };

    private static void AssertEmptyAcknowledgement(McpReply reply)
    {
        var result = reply.Success;
        Assert.Equal("complete", result["resultType"]!.GetValue<string>());
        Assert.Empty(result.Select(p => p.Key).Except(["resultType", "_meta"]));
    }

    [Fact]
    [Trait("Req", "PRO-030")]
    [Trait("Req", "PRO-056")]
    public async Task Update_Answer_IsWrittenForTheOwnerAsPlainJson()
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, requestId);

        var reply = await harness.UpdateAsync(
            taskId.ToString("N"),
            new JsonObject { [requestId.ToString("N")] = Accept("Ada") });

        AssertEmptyAcknowledgement(reply);
        var write = Assert.Single(harness.Log.Of(Calls.WriteAnswer));
        Assert.Equal(taskId, write.Argument<Guid>(0));
        Assert.Equal(requestId, write.Argument<Guid>(1));
        Assert.Equal(FakeOwnerResolver.Default.Issuer, write.Argument<string>(2));
        Assert.Equal(FakeOwnerResolver.Default.Subject, write.Argument<string>(3));
        var stored = JsonNode.Parse(Encoding.UTF8.GetString(write.Argument<byte[]>(4)));
        Assert.True(JsonNode.DeepEquals(Accept("Ada"), stored), stored!.ToJsonString());
        Assert.Equal(ConnectionPlane.Data, write.Argument<ConnectionPlane>(5));
    }

    [Theory]
    [Trait("Req", "PRO-033")]
    [InlineData(AnswerWriteOutcome.Written, true)]
    [InlineData(AnswerWriteOutcome.AlreadyAnswered, true)]
    [InlineData(AnswerWriteOutcome.TaskNotActive, false)]
    public async Task Update_AnsweredRequest_IsHandedToExecution(object outcome, bool delivered)
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, requestId);
        harness.Provider.OnWriteAnswer = _ => (AnswerWriteOutcome)outcome;
        harness.Executor.OnTryDeliverAnswer = (_, _) => false;

        var reply = await harness.UpdateAsync(
            taskId.ToString("N"),
            new JsonObject { [requestId.ToString("N")] = Accept("Ada") });

        AssertEmptyAcknowledgement(reply);
        var handed = harness.Log.Of(Calls.TryDeliverAnswer);
        if (delivered)
        {
            var call = Assert.Single(handed);
            Assert.Equal(taskId, call.Argument<Guid>(0));
            Assert.Equal(requestId, call.Argument<Guid>(1));
        }
        else
        {
            Assert.Empty(handed);
        }
    }

    [Fact]
    [Trait("Req", "PRO-032")]
    [Trait("Req", "PRO-033")]
    public async Task Update_SeveralAnswersWithAnUnknownKey_WritesAndDeliversTheOthers()
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, first, second);
        harness.Provider.OnWriteAnswer = id =>
            id == first || id == second ? AnswerWriteOutcome.Written : AnswerWriteOutcome.TaskNotActive;

        var reply = await harness.UpdateAsync(
            taskId.ToString("N"),
            new JsonObject
            {
                [first.ToString("N")] = Accept("Ada"),
                ["not-a-request"] = Accept("x"),
                [Guid.NewGuid().ToString("N")] = Accept("y"),
                [second.ToString("N")] = Accept("Bob"),
            });

        AssertEmptyAcknowledgement(reply);
        Assert.Equal(
            new[] { first, second }.Order(),
            harness.Log.Of(Calls.TryDeliverAnswer).Select(c => c.Argument<Guid>(1)).Order());
    }

    [Fact]
    [Trait("Req", "PRO-030")]
    [Trait("Req", "PRO-032")]
    public async Task Update_FinishedTask_IsAcknowledged()
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        Snapshots.PutFinished(harness, taskId, TaskTerminalStatus.Cancelled);
        harness.Provider.OnWriteAnswer = _ => AnswerWriteOutcome.TaskNotActive;

        var reply = await harness.UpdateAsync(
            taskId.ToString("N"),
            new JsonObject { [Guid.NewGuid().ToString("N")] = Accept("late") });

        AssertEmptyAcknowledgement(reply);
        Assert.Equal(0, harness.Log.Count(Calls.TryDeliverAnswer));
    }

    [Fact]
    [Trait("Req", "PRO-040")]
    public async Task Cancel_ActiveTask_MovesItForAnyOwningInstance()
    {
        await using var harness = new ProtocolHarness(o =>
        {
            o.TaskTtl = TimeSpan.FromHours(3);
            o.FinishedRetention = TimeSpan.FromHours(30);
        });
        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Working);

        var reply = await harness.CancelAsync(taskId.ToString("N"));

        AssertEmptyAcknowledgement(reply);
        var move = Assert.Single(harness.Log.Of(Calls.Move));
        var request = move.Argument<MoveRequest>(1);
        Assert.Equal(taskId, request.TaskId);
        Assert.Equal(TaskTerminalStatus.Cancelled, request.Status);
        Assert.Equal(TaskTerminalReason.None, request.Reason);
        Assert.Null(request.OwnerInstanceId);
        Assert.Null(request.Result);
        Assert.Equal(TimeSpan.FromHours(3), request.TaskTtl);
        Assert.Equal(TimeSpan.FromHours(30), request.FinishedRetention);
        Assert.Equal(
            ConnectionPlane.Data, move.Argument<FakeDbConnection>(0).Plane);
    }

    [Fact]
    [Trait("Req", "PRO-043")]
    [Trait("Req", "HST-031")]
    public async Task Cancel_MoveWon_CountsAndRunsTheCallbackWithTheStoredData()
    {
        await using var harness = new ProtocolHarness(withCallback: true);
        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Working);

        _ = (await harness.CancelAsync(taskId.ToString("N"))).Success;

        await ProtocolHarness.UntilAsync(() => harness.Callback.Contexts.Count > 0, "the terminal callback");
        var counted = Assert.Single(harness.Log.Of(Calls.TaskTerminal));
        Assert.Equal(TaskTerminalStatus.Cancelled, counted.Argument<TaskTerminalStatus>(0));
        var context = Assert.Single(harness.Callback.Contexts);
        var summary = FakeTaskStatements.DefaultSummary;
        Assert.Equal(taskId, context.TaskId);
        Assert.Equal(TaskTerminalStatus.Cancelled, context.Status);
        Assert.Equal(TaskTerminalReason.None, context.Reason);
        Assert.Equal(new McpTaskOwner(summary.OwnerIssuer, summary.OwnerSubject), context.Owner);
        Assert.Equal(summary.ToolName, context.ToolName);
        Assert.Equal(summary.QueuedDuration, context.QueuedDuration);
        Assert.Equal(summary.RunDuration, context.RunDuration);
        Assert.Equal(summary.EndedAt, context.EndedAt);
        var move = Assert.Single(harness.Log.Of(Calls.Move));
        Assert.True(move.Sequence < Assert.Single(harness.Log.Of(Calls.TerminalCallback)).Sequence);
    }

    [Fact]
    [Trait("Req", "PRO-041")]
    [Trait("Req", "PRO-043")]
    [Trait("Req", "PRO-044")]
    [Trait("Req", "HST-031")]
    public async Task Cancel_TaskEndedWhileTheCallRan_IsAcknowledgedAndDoesNothingMore()
    {
        await using var harness = new ProtocolHarness(withCallback: true);
        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Working);
        harness.Provider.OnMove = (_, _) => Task.FromResult(MoveOutcome.AlreadyEnded);

        var reply = await harness.CancelAsync(taskId.ToString("N"));
        await Task.Delay(100, TestContext.Current.CancellationToken);

        AssertEmptyAcknowledgement(reply);
        Assert.Equal(0, harness.Log.Count(Calls.TaskTerminal));
        Assert.Empty(harness.Callback.Contexts);
        Assert.Empty(harness.Registry.Cancelled);
    }

    [Fact]
    [Trait("Req", "PRO-041")]
    public async Task Cancel_FinishedTask_IsAcknowledgedAndCountsNothing()
    {
        await using var harness = new ProtocolHarness(withCallback: true);
        var taskId = Guid.NewGuid();
        Snapshots.PutFinished(harness, taskId, TaskTerminalStatus.Completed, result: """{"content":[]}""");
        harness.Provider.OnMove = (_, _) => Task.FromResult(MoveOutcome.AlreadyEnded);

        var reply = await harness.CancelAsync(taskId.ToString("N"));

        AssertEmptyAcknowledgement(reply);
        Assert.Equal(0, harness.Log.Count(Calls.TaskTerminal));
        Assert.Empty(harness.Callback.Contexts);
    }

    [Fact]
    [Trait("Req", "PRO-043")]
    [Trait("Req", "HST-031")]
    public async Task Cancel_CallbackStillRunning_DoesNotDelayTheAcknowledgement()
    {
        await using var harness = new ProtocolHarness(withCallback: true);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Callback.OnEnded = _ => release.Task;
        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Working);

        var reply = await harness.CancelAsync(taskId.ToString("N"));

        AssertEmptyAcknowledgement(reply);
        await ProtocolHarness.UntilAsync(() => harness.Callback.Contexts.Count == 1, "the terminal callback");
        release.SetResult();
    }

    [Theory]
    [Trait("Req", "PRO-043")]
    [Trait("Req", "HST-031")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancel_ReadOrCallbackFails_IsLoggedAndDropped(bool readFails)
    {
        await using var harness = new ProtocolHarness(withCallback: true);
        var failure = new FakeDbException("callback-failure");
        if (readFails)
        {
            harness.Statements.OnReadEndedTask = _ => Task.FromException<EndedTaskSummary?>(failure);
        }
        else
        {
            harness.Callback.OnEnded = _ => throw failure;
        }

        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Working);

        var reply = await harness.CancelAsync(taskId.ToString("N"));

        AssertEmptyAcknowledgement(reply);
        await ProtocolHarness.UntilAsync(
            () => harness.Logs.Entries.Any(e => e.Level >= LogLevel.Warning && e.Exception == failure),
            "the failure in the log");
        Assert.Equal(readFails ? 0 : 1, harness.Callback.Contexts.Count);
    }

    [Fact]
    [Trait("Req", "PRO-044")]
    public async Task Cancel_MoveWon_CancelsThroughTheRegistryBeforeTheAcknowledgement()
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Working);
        var release = new TaskCompletionSource<MoveOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Provider.OnMove = (_, _) => release.Task;

        var call = harness.CancelAsync(taskId.ToString("N"));
        await ProtocolHarness.UntilAsync(() => harness.Log.Count(Calls.Move) == 1, "the move");
        var beforeTheMoveWasWon = harness.Registry.Cancelled.Count;
        release.SetResult(MoveOutcome.Moved);
        _ = (await call).Success;

        Assert.Equal(0, beforeTheMoveWasWon);
        Assert.Equal(taskId, Assert.Single(harness.Registry.Cancelled));
    }

    [Fact]
    [Trait("Req", "PRO-044")]
    [Trait("Req", "PRO-053")]
    public async Task Cancel_ToolRunningHere_IsStoppedThroughTheRegistryWithoutWaitingForIt()
    {
        using var invokerToken = new CancellationTokenSource();
        var registry = new CancellingRegistry(invokerToken);
        await using var harness = new ProtocolHarness(
            services: services => Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions
                .AddSingleton<ICancellationRegistry>(services, registry));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registryAskedFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Tool = async (_, _, _, cancellationToken) =>
        {
            await using var registration = cancellationToken.Register(
                () => registryAskedFirst.TrySetResult(registry.Cancelled.Count > 0));
            started.SetResult();
            await release.Task;
            return ProtocolHarness.TextResult("late");
        };
        var claimed = await harness.AdmitAsync();
        var run = harness.InvokeAsync(claimed, invokerToken: invokerToken.Token);
        await started.Task.WaitAsync(ProtocolHarness.RealLimit, TestContext.Current.CancellationToken);

        var reply = await harness.CancelAsync(claimed.TaskId.ToString("N"));

        AssertEmptyAcknowledgement(reply);
        Assert.Equal(claimed.TaskId, Assert.Single(registry.Cancelled));
        Assert.True(await registryAskedFirst.Task.WaitAsync(
            ProtocolHarness.RealLimit, TestContext.Current.CancellationToken));
        Assert.True(invokerToken.IsCancellationRequested);
        Assert.False(run.IsCompleted);
        release.SetResult();
        try
        {
            _ = await run;
        }
        catch (OperationCanceledException)
        {
            // Once the token is cancelled the invoker may return or throw.
        }
    }

    /// <summary>A registry holding one run: cancelling a task cancels that run's token.</summary>
    private sealed class CancellingRegistry(CancellationTokenSource run) : ICancellationRegistry
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Guid> _cancelled = new();

        public IReadOnlyList<Guid> Cancelled => [.. _cancelled];

        public IReadOnlyList<CancellationRegistryEntry> Snapshot() => [];

        public void Cancel(Guid taskId)
        {
            _cancelled.Enqueue(taskId);
            run.Cancel();
        }

        public void CancelAll() => run.Cancel();
    }
}
