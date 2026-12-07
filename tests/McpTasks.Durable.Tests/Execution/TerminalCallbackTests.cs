using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Execution;

public sealed class TerminalCallbackTests
{
    [Fact]
    [Trait("Req", "EXE-035")]
    public async Task WonMove_Completed_RunsTheCallbackWithTheDataReadAfterTheMove()
    {
        await using var harness = new ExecutionHarness();
        var summary = new EndedTaskSummary(
            "the issuer",
            "the subject",
            "the tool",
            TimeSpan.FromMilliseconds(1234),
            TimeSpan.FromMilliseconds(5678),
            new DateTimeOffset(2026, 5, 4, 3, 2, 1, TimeSpan.Zero));
        harness.Statements.OnReadEndedTask = _ => Task.FromResult<EndedTaskSummary?>(summary);
        var run = await harness.StartRunningAsync();

        run.Return("done"u8.ToArray());
        await CallbacksAsync(harness, 1);

        Assert.Equal(
            new TerminalTaskContext
            {
                TaskId = run.Task.TaskId,
                Owner = new McpTaskOwner("the issuer", "the subject"),
                ToolName = "the tool",
                Status = TaskTerminalStatus.Completed,
                Reason = TaskTerminalReason.None,
                QueuedDuration = summary.QueuedDuration,
                RunDuration = summary.RunDuration,
                EndedAt = summary.EndedAt,
                InstanceId = harness.State.InstanceId,
            },
            Assert.Single(harness.Callback.Contexts));
        var order = harness.Log.Of(Calls.Move, Calls.ReadEndedTask, Calls.TerminalCallback).Select(c => c.Name);
        Assert.Equal([Calls.Move, Calls.ReadEndedTask, Calls.TerminalCallback], order);
    }

    [Fact]
    [Trait("Req", "EXE-035")]
    public async Task WonMove_FailedTool_TellsTheCallbackTheStatusAndReason()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();

        run.Return(new ToolOutcome("error"u8.ToArray(), Failed: true));
        await CallbacksAsync(harness, 1);

        var context = Assert.Single(harness.Callback.Contexts);
        Assert.Equal(TaskTerminalStatus.Failed, context.Status);
        Assert.Equal(TaskTerminalReason.ToolError, context.Reason);
    }

    [Fact]
    [Trait("Req", "EXE-035")]
    [Trait("Req", "EXE-034")]
    public async Task WonMove_Drained_RunsTheCallback()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();

        await harness.DrainAsync(TestContext.Current.CancellationToken)
            .WaitAsync(ExecutionHarness.RealLimit, TestContext.Current.CancellationToken);

        var context = Assert.Single(harness.Callback.Contexts);
        Assert.Equal(run.Task.TaskId, context.TaskId);
        Assert.Equal(TaskTerminalStatus.Failed, context.Status);
        Assert.Equal(TaskTerminalReason.Drained, context.Reason);
    }

    [Fact]
    [Trait("Req", "EXE-035")]
    public async Task LostMove_AnyOutcome_RunsNoCallback()
    {
        await using var harness = new ExecutionHarness();
        harness.Provider.OnMove = static (_, _) => Task.FromResult(MoveOutcome.AlreadyEnded);
        var run = await harness.StartRunningAsync();

        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);
        await harness.RunForAsync(TimeSpan.FromSeconds(2));

        Assert.Empty(harness.Callback.Contexts);
    }

    [Fact]
    [Trait("Req", "EXE-035")]
    public async Task Callback_MoveNotYetCommitted_HasNotRun()
    {
        await using var harness = new ExecutionHarness();
        var commit = harness.NewPendingTask();
        harness.Provider.OnMove = async (_, token) =>
        {
            await commit.Task.WaitAsync(token);
            return MoveOutcome.Moved;
        };
        var run = await harness.StartRunningAsync();

        run.Return("done"u8.ToArray());
        await harness.WaitForAsync(() => harness.Moves.Count == 1, "the move");
        await harness.SettleAsync();
        Assert.Empty(harness.Callback.Contexts);

        commit.SetResult();

        await CallbacksAsync(harness, 1);
    }

    [Fact]
    [Trait("Req", "EXE-035")]
    public async Task Callback_StillRunning_HoldsNoRunningSlot()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var blocked = harness.NewPendingTask();
        harness.Callback.OnEnded = _ => blocked.Task;
        var first = await harness.StartRunningAsync();
        first.Return("done"u8.ToArray());
        await CallbacksAsync(harness, 1);

        await harness.WaitForAsync(() => harness.Slots.RunningCount == 0, "the slot to be freed");
        var second = await harness.StartRunningAsync();

        Assert.NotEqual(first.Task.TaskId, second.Task.TaskId);
    }

    [Fact]
    [Trait("Req", "EXE-035")]
    public async Task NoCallbackRegistered_Task_EndsNormally()
    {
        await using var harness = new ExecutionHarness(withCallback: false);
        var run = await harness.StartRunningAsync();

        run.Return("done"u8.ToArray());
        var move = await harness.MoveOfAsync(run.Task.TaskId);

        Assert.Equal(TaskTerminalStatus.Completed, move.Status);
        await harness.WaitForAsync(() => harness.Slots.RunningCount == 0, "the slot to be freed");
    }

    [Theory]
    [Trait("Req", "EXE-035")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DrainDeadline_CallbackPending_WaitsForIt(bool endedByTheDrain)
    {
        await using var harness = new ExecutionHarness();
        var blocked = harness.NewPendingTask();
        harness.Callback.OnEnded = _ => blocked.Task;
        var run = await harness.StartRunningAsync();
        if (!endedByTheDrain)
        {
            run.Return("done"u8.ToArray());
            await CallbacksAsync(harness, 1);
        }

        var drain = harness.DrainAsync(TestContext.Current.CancellationToken);
        await CallbacksAsync(harness, 1);
        await harness.RunForAsync(TimeSpan.FromSeconds(5));
        Assert.False(drain.IsCompleted, "The drain did not wait for the callback.");

        blocked.SetResult();

        await drain.WaitAsync(ExecutionHarness.RealLimit, TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("Req", "EXE-035")]
    public async Task DrainDeadline_CancelledWhileACallbackIsPending_StopsWaiting()
    {
        await using var harness = new ExecutionHarness();
        var blocked = harness.NewPendingTask();
        harness.Callback.OnEnded = _ => blocked.Task;
        var run = await harness.StartRunningAsync();
        run.Return("done"u8.ToArray());
        await CallbacksAsync(harness, 1);
        using var deadline = new CancellationTokenSource();
        var drain = harness.DrainAsync(deadline.Token);
        await harness.SettleAsync();

        await deadline.CancelAsync();

        try
        {
            await drain.WaitAsync(ExecutionHarness.RealLimit, TestContext.Current.CancellationToken);
        }
        catch (OperationCanceledException) when (drain.IsCanceled)
        {
        }
    }

    [Theory]
    [Trait("Req", "EXE-035")]
    [InlineData("read")]
    [InlineData("callback throws")]
    [InlineData("callback faults")]
    public async Task ReadOrCallback_Fails_IsLoggedAndDropped(string failure)
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var exception = new InvalidDataException("terminal-failure-marker");
        switch (failure)
        {
            case "read":
                harness.Statements.OnReadEndedTask = _ => Task.FromException<EndedTaskSummary?>(exception);
                break;
            case "callback throws":
                harness.Callback.OnEnded = _ => throw exception;
                break;
            default:
                harness.Callback.OnEnded = _ => Task.FromException(exception);
                break;
        }

        var run = await harness.StartRunningAsync();
        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);

        await harness.WaitForAsync(
            () => harness.Logs.Entries.Any(e =>
                ReferenceEquals(e.Exception, exception) || e.Message.Contains(exception.Message, StringComparison.Ordinal)),
            "the failure to be logged");
        await harness.RunForAsync(TimeSpan.FromSeconds(10));

        Assert.Single(harness.Moves);
        Assert.Single(harness.Log.Of(Calls.ReadEndedTask));
        Assert.Equal(failure == "read" ? 0 : 1, harness.Callback.Contexts.Count);
        await harness.StartRunningAsync();
        harness.Callback.OnEnded = static _ => Task.CompletedTask;
        await harness.DrainAsync(TestContext.Current.CancellationToken)
            .WaitAsync(ExecutionHarness.RealLimit, TestContext.Current.CancellationToken);
    }

    private static Task CallbacksAsync(ExecutionHarness harness, int count) =>
        harness.WaitForAsync(() => harness.Callback.Contexts.Count >= count, "the terminal callback");
}
