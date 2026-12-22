using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Execution;

/// <summary>What counts as running here (EXE-038) and ending a task that is not (EXE-039).</summary>
public sealed class AbandonedTaskTests
{
    [Fact]
    [Trait("Req", "EXE-038")]
    public async Task Start_OfARunningTask_ThrowsAndLeavesThatRunIntact()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 2);
        var run = await harness.StartRunningAsync();
        var token = run.Token;

        Assert.ThrowsAny<Exception>(() => harness.Executor.Start(run.Task));
        await harness.RunForAsync(TimeSpan.FromSeconds(2));

        Assert.Single(harness.Invoker.Runs);
        Assert.False(token.IsCancellationRequested);
        Assert.True(harness.HasEntry(run.Task.TaskId));
        Assert.Equal(1, harness.Slots.RunningCount);
        run.Return("done"u8.ToArray());
        var move = await harness.MoveOfAsync(run.Task.TaskId);
        Assert.Equal(TaskTerminalStatus.Completed, move.Status);
        await harness.WaitForAsync(() => harness.Slots.RunningCount == 0, "the slot to be freed");
    }

    [Fact]
    [Trait("Req", "EXE-038")]
    public async Task Start_Succeeding_HasItsEntryWhenItReturns()
    {
        await using var harness = new ExecutionHarness();

        var task = harness.Start();

        Assert.True(harness.HasEntry(task.TaskId));
    }

    [Fact]
    [Trait("Req", "EXE-038")]
    [Trait("Req", "EXE-039")]
    [Trait("Req", "EXE-002")]
    public async Task DrainMove_RetriedAfterTheToolExited_KeepsTheEntryUntilTheDrainCompletes()
    {
        await using var harness = new ExecutionHarness();
        var down = true;
        harness.Provider.OnMove = (_, _) => Volatile.Read(ref down)
            ? Task.FromException<MoveOutcome>(new FakeDbException())
            : Task.FromResult(MoveOutcome.Moved);
        var run = await harness.StartRunningAsync();
        var token = run.Token;

        var drain = harness.DrainAsync(TestContext.Current.CancellationToken);
        await harness.WaitForAsync(() => token.IsCancellationRequested, "the cancellation");
        run.Throw(new OperationCanceledException(token));
        await harness.RunForAsync(TimeSpan.FromSeconds(5));

        Assert.False(drain.IsCompleted);
        Assert.True(harness.HasEntry(run.Task.TaskId), "The entry went while the drain move was pending.");
        Assert.False(harness.Executor.TryFailAbandoned(run.Task.TaskId, harness.State.InstanceId));

        Volatile.Write(ref down, false);
        await harness.RunUntilAsync(() => drain.IsCompleted, TimeSpan.FromSeconds(20), "the drain");
        await drain;
        await harness.EndedAsync(run.Task.TaskId);

        Assert.All(harness.Moves, move => Assert.Equal(TaskTerminalReason.Drained, move.Reason));
    }

    [Fact]
    [Trait("Req", "EXE-038")]
    [Trait("Req", "EXE-039")]
    public async Task OutcomeMove_PendingAfterTheToolExited_CountsAsRunning()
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

        Assert.True(harness.HasEntry(run.Task.TaskId));
        Assert.False(harness.Executor.TryFailAbandoned(run.Task.TaskId, harness.State.InstanceId));
        Assert.ThrowsAny<Exception>(() => harness.Executor.Start(run.Task));
        await harness.SettleAsync();
        Assert.Single(harness.Moves);

        commit.SetResult();
        await harness.EndedAsync(run.Task.TaskId);
    }

    /// <summary>
    /// A task whose tool ran here and whose end could not be stored: its outcome move fails with an
    /// error that is not retried, so it is left abandoned (EXE-037, EXE-040). Leaves the move hook as
    /// it was; returns the task and the number of moves made so far.
    /// </summary>
    private static async Task<(Guid TaskId, int Made)> LeaveAbandonedAsync(ExecutionHarness harness)
    {
        var before = harness.Provider.OnMove;
        harness.Provider.OnMove = static (_, _) => Task.FromException<MoveOutcome>(new NotSupportedException());
        var run = await harness.StartRunningAsync();
        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);
        Assert.Empty(harness.Metrics.Terminals);
        harness.Provider.OnMove = before;
        return (run.Task.TaskId, harness.Moves.Count);
    }

    [Fact]
    [Trait("Req", "EXE-039")]
    [Trait("Req", "EXE-040")]
    [Trait("Req", "EXE-035")]
    public async Task FailAbandoned_TaskWhoseToolRanHere_MovesItAsTheOwnerCountsItAndRunsTheCallback()
    {
        await using var harness = new ExecutionHarness();
        var (taskId, made) = await LeaveAbandonedAsync(harness);

        Assert.True(harness.Executor.TryFailAbandoned(taskId, harness.State.InstanceId));
        await harness.WaitForAsync(() => harness.Callback.Contexts.Count == 1, "the terminal callback");
        await harness.RunForAsync(TimeSpan.FromSeconds(10));

        var move = Assert.Single(harness.Moves.Skip(made));
        Assert.Equal(taskId, move.TaskId);
        Assert.Equal(
            (TaskTerminalStatus.Failed, TaskTerminalReason.ToolError), (move.Status, move.Reason));
        Assert.Equal(harness.State.InstanceId, move.OwnerInstanceId);
        Assert.Null(move.Result);
        Assert.False(string.IsNullOrWhiteSpace(move.StatusMessage));
        Assert.Equal(
            [(TaskTerminalStatus.Failed, TaskTerminalReason.ToolError)], harness.Metrics.Terminals);
        Assert.Equal(taskId, Assert.Single(harness.Callback.Contexts).TaskId);
        Assert.Equal(0, harness.Slots.RunningCount);
        Assert.Empty(harness.Statements.Requeues);
    }

    [Fact]
    [Trait("Req", "EXE-039")]
    public async Task FailAbandoned_DatabaseDoesNotAnswer_ReturnsAtOnceAndRefusesWhilePending()
    {
        await using var harness = new ExecutionHarness();
        var (taskId, made) = await LeaveAbandonedAsync(harness);
        var gate = harness.NewGate();
        // Blocks the thread that opens the connection.
        harness.Provider.OnOpenConnection = _ => gate.Wait();
        var instance = harness.State.InstanceId;

        var first = await Task.Run(
                () => harness.Executor.TryFailAbandoned(taskId, instance), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var second = harness.Executor.TryFailAbandoned(taskId, instance);

        Assert.Equal((true, false), (first, second));
        gate.Release();
        await harness.WaitForAsync(() => harness.Moves.Count == made + 1, "the move");
        await harness.RunForAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(made + 1, harness.Moves.Count);
    }

    [Fact]
    [Trait("Req", "EXE-039")]
    [Trait("Req", "EXE-033")]
    public async Task FailAbandoned_DatabaseUnavailable_RetriesTheMoveAndRefusesMeanwhile()
    {
        await using var harness = new ExecutionHarness();
        var (taskId, made) = await LeaveAbandonedAsync(harness);
        var attempts = 0;
        harness.Provider.OnMove = (_, _) => Interlocked.Increment(ref attempts) <= 3
            ? Task.FromException<MoveOutcome>(new FakeDbException())
            : Task.FromResult(MoveOutcome.Moved);

        Assert.True(harness.Executor.TryFailAbandoned(taskId, harness.State.InstanceId));
        await harness.WaitForAsync(() => harness.Moves.Count == made + 1, "the first attempt");
        Assert.False(harness.Executor.TryFailAbandoned(taskId, harness.State.InstanceId));
        await harness.RunUntilAsync(
            () => harness.Moves.Count == made + 4, TimeSpan.FromSeconds(20), "the fourth attempt");
        await harness.WaitForAsync(() => harness.Callback.Contexts.Count == 1, "the terminal callback");
        await harness.RunForAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(made + 4, harness.Moves.Count);
        Assert.All(harness.Moves.Skip(made), move =>
        {
            Assert.Equal(
                (taskId, TaskTerminalStatus.Failed, TaskTerminalReason.ToolError),
                (move.TaskId, move.Status, move.Reason));
            Assert.Null(move.Result);
        });
        Assert.Single(harness.Metrics.Terminals);
    }

    [Theory]
    [Trait("Req", "EXE-039")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailAbandoned_MoveNoLongerRetried_ALaterRequestStartsItAgain(bool timeLimit)
    {
        await using var harness = new ExecutionHarness();
        var (taskId, before) = await LeaveAbandonedAsync(harness);
        var down = true;
        harness.Provider.OnMove = (_, _) => Volatile.Read(ref down)
            ? Task.FromException<MoveOutcome>(timeLimit ? new FakeDbException() : new NotSupportedException())
            : Task.FromResult(MoveOutcome.Moved);
        var instance = harness.State.InstanceId;
        Assert.True(harness.Executor.TryFailAbandoned(taskId, instance));
        await harness.WaitForAsync(() => harness.Moves.Count == before + 1, "the first attempt");
        await harness.RunForAsync(TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(1));
        var made = harness.Moves.Count;
        await harness.RunForAsync(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(1));
        Assert.Equal(made, harness.Moves.Count);
        if (!timeLimit)
        {
            Assert.Equal(before + 1, made);
        }

        Assert.Empty(harness.Metrics.Terminals);
        Volatile.Write(ref down, false);

        Assert.True(harness.Executor.TryFailAbandoned(taskId, instance));

        await harness.WaitForAsync(() => harness.Callback.Contexts.Count == 1, "the terminal callback");
        Assert.Equal(made + 1, harness.Moves.Count);
    }

    [Fact]
    [Trait("Req", "EXE-039")]
    public async Task FailAbandoned_RunningTask_IsRefusedAndWritesNothing()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var running = await harness.StartRunningAsync();
        // Claimed and started, its tool waiting for a slot.
        var waiting = harness.Start();

        Assert.False(harness.Executor.TryFailAbandoned(running.Task.TaskId, harness.State.InstanceId));
        Assert.False(harness.Executor.TryFailAbandoned(waiting.TaskId, harness.State.InstanceId));
        await harness.RunForAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(harness.Moves);
        Assert.False(running.Token.IsCancellationRequested);
    }

    [Theory]
    [Trait("Req", "EXE-039")]
    [InlineData("another registration")]
    [InlineData("fenced")]
    [InlineData("registered anew")]
    [InlineData("drain requested")]
    public async Task FailAbandoned_NotUnderTheCurrentRegistrationOrAfterTheDrain_IsRefused(string why)
    {
        await using var harness = new ExecutionHarness();
        var instance = harness.State.InstanceId;
        switch (why)
        {
            case "another registration":
                instance = StorageIds.NewInstanceId();
                break;
            case "fenced":
                harness.State.Fence();
                break;
            case "registered anew":
                harness.State.Fence();
                harness.State.RegisterAnew();
                break;
            default:
                await harness.DrainAsync(TestContext.Current.CancellationToken)
                    .WaitAsync(ExecutionHarness.RealLimit, TestContext.Current.CancellationToken);
                break;
        }

        Assert.False(harness.Executor.TryFailAbandoned(StorageIds.NewTaskId(), instance));
        await harness.RunForAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(harness.Moves);
        Assert.Empty(harness.Statements.Requeues);
    }

    [Fact]
    [Trait("Req", "EXE-039")]
    [Trait("Req", "EXE-033")]
    public async Task FailAbandoned_InstanceFencedWhileRetrying_MakesNoFurtherAttempt()
    {
        await using var harness = new ExecutionHarness();
        var (taskId, made) = await LeaveAbandonedAsync(harness);
        harness.Provider.OnMove = static (_, _) => Task.FromException<MoveOutcome>(new FakeDbException());
        Assert.True(harness.Executor.TryFailAbandoned(taskId, harness.State.InstanceId));
        await harness.WaitForAsync(() => harness.Moves.Count == made + 1, "the first attempt");
        await harness.SettleAsync();

        harness.State.Fence();
        harness.State.RegisterAnew();
        harness.Provider.OnMove = static (_, _) => Task.FromResult(MoveOutcome.Moved);
        await harness.RunForAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(made + 1, harness.Moves.Count);
    }
}
