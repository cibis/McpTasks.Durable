using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Tests.Execution;

public sealed class ExecutorAndRegistryTests
{
    [Fact]
    [Trait("Req", "EXE-001")]
    public async Task Start_ClaimedTask_InvokesTheToolWithThatTask()
    {
        await using var harness = new ExecutionHarness();

        var task = harness.Start();
        var run = await harness.RunOfAsync(task.TaskId);

        Assert.Equal(task, run.Task);
    }

    [Fact]
    [Trait("Req", "EXE-001")]
    [Trait("Req", "EXE-002")]
    public async Task Start_ClaimedTask_HasARegistryEntryWhenItReturns()
    {
        await using var harness = new ExecutionHarness();

        var task = harness.Start();

        Assert.Equal(task.TaskId, Assert.Single(harness.Registry.Snapshot()).TaskId);
    }

    [Fact]
    [Trait("Req", "EXE-001")]
    [Trait("Req", "EXE-002")]
    public async Task Cancel_RunningTask_CancelsTheTokenTheToolWasGiven()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        Assert.False(run.Token.IsCancellationRequested);

        harness.Registry.Cancel(run.Task.TaskId);

        await harness.WaitForAsync(() => run.Token.IsCancellationRequested, "the tool's token to be cancelled");
    }

    [Fact]
    [Trait("Req", "EXE-002")]
    public async Task Cancel_OneOfTwoTasks_LeavesTheOtherTokenAlone()
    {
        await using var harness = new ExecutionHarness();
        var first = await harness.StartRunningAsync();
        var second = await harness.StartRunningAsync();

        harness.Registry.Cancel(first.Task.TaskId);
        await harness.SettleAsync();

        Assert.True(first.Token.IsCancellationRequested);
        Assert.False(second.Token.IsCancellationRequested);
    }

    [Fact]
    [Trait("Req", "EXE-002")]
    public async Task Cancel_UnknownTask_IsIgnored()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();

        harness.Registry.Cancel(StorageIds.NewTaskId());
        await harness.SettleAsync();

        Assert.False(run.Token.IsCancellationRequested);
        Assert.True(harness.HasEntry(run.Task.TaskId));
    }

    [Fact]
    [Trait("Req", "EXE-001")]
    public async Task Start_ToolBlocksItsThread_ReturnsWithoutWaitingForIt()
    {
        await using var harness = new ExecutionHarness();
        var gate = harness.NewGate();
        harness.Invoker.OnInvoke = run =>
        {
            gate.Wait();
            return run.Completion;
        };

        var start = Task.Run(harness.Start, TestContext.Current.CancellationToken);

        await start.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("Req", "EXE-001")]
    public async Task Start_NoRunningSlotFree_ToolWaitsForOne()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var first = await harness.StartRunningAsync();

        var second = harness.Start();
        await harness.RunForAsync(TimeSpan.FromSeconds(5));

        Assert.Null(harness.Invoker.RunOf(second.TaskId));
        Assert.True(harness.HasEntry(second.TaskId));

        first.Return("done"u8.ToArray());

        await harness.RunOfAsync(second.TaskId);
    }

    [Fact]
    [Trait("Req", "EXE-002")]
    public async Task Registry_ToolStillRunning_KeepsTheEntry()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();

        await harness.RunForAsync(TimeSpan.FromSeconds(30));

        Assert.True(harness.HasEntry(run.Task.TaskId));
    }

    [Fact]
    [Trait("Req", "EXE-002")]
    public async Task Registry_FinalMoveStillPending_KeepsTheEntry()
    {
        await using var harness = new ExecutionHarness();
        var move = harness.NewPendingTask();
        harness.Provider.OnMove = async (_, token) =>
        {
            await move.Task.WaitAsync(token);
            return MoveOutcome.Moved;
        };
        var run = await harness.StartRunningAsync();

        run.Return("done"u8.ToArray());
        await harness.WaitForAsync(() => harness.Moves.Count == 1, "the move");
        await harness.SettleAsync();

        Assert.True(harness.HasEntry(run.Task.TaskId));

        move.SetResult();

        await harness.EndedAsync(run.Task.TaskId);
    }

    [Fact]
    [Trait("Req", "EXE-002")]
    public async Task Registry_TaskEnded_RemovesAndDisposesTheEntry()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        var token = run.Token;

        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);

        Assert.Empty(harness.Registry.Snapshot());

        // The wait handle of a token is out of reach once its source is disposed.
        await harness.WaitForAsync(() => IsDisposed(token), "the entry's token source to be disposed");
    }

    [Fact]
    [Trait("Req", "EXE-002")]
    public async Task Registry_CancelledToolExits_RemovesTheEntry()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();

        harness.Registry.Cancel(run.Task.TaskId);
        run.Throw(new OperationCanceledException(run.Token));

        await harness.EndedAsync(run.Task.TaskId);
        Assert.Empty(harness.Registry.Snapshot());
    }

    [Fact]
    [Trait("Req", "EXE-003")]
    public async Task Snapshot_AfterStart_CarriesTheMonotonicCreationTime()
    {
        await using var harness = new ExecutionHarness();
        var firstAt = harness.Now;
        var first = harness.Start();
        await harness.AdvanceAsync(TimeSpan.FromSeconds(3));
        harness.Time.JumpWallClock(TimeSpan.FromHours(-5));
        var secondAt = harness.Now;
        var second = harness.Start();

        var entries = harness.Registry.Snapshot().ToDictionary(e => e.TaskId, e => e.CreatedAt);

        Assert.Equal(firstAt, entries[first.TaskId]);
        Assert.Equal(secondAt, entries[second.TaskId]);
    }

    [Fact]
    [Trait("Req", "EXE-003")]
    public async Task Snapshot_TaskThatWaitedForASlot_KeepsTheTimeOfItsStart()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var first = await harness.StartRunningAsync();
        var startedAt = harness.Now;
        var second = harness.Start();
        await harness.RunForAsync(TimeSpan.FromSeconds(5));

        first.Return("done"u8.ToArray());
        await harness.RunOfAsync(second.TaskId);

        var entry = Assert.Single(harness.Registry.Snapshot(), e => e.TaskId == second.TaskId);
        Assert.Equal(startedAt, entry.CreatedAt);
    }

    [Fact]
    [Trait("Req", "EXE-003")]
    public async Task Snapshot_TakenBeforeAChange_IsNotAffectedByIt()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        var snapshot = harness.Registry.Snapshot();

        harness.Start();
        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);

        Assert.Equal(run.Task.TaskId, Assert.Single(snapshot).TaskId);
    }

    [Fact]
    [Trait("Req", "EXE-004")]
    public async Task CancelAll_RunningTasks_CancelsEveryTokenWithoutWaitingForTheTools()
    {
        await using var harness = new ExecutionHarness();
        var first = await harness.StartRunningAsync();
        var second = await harness.StartRunningAsync();

        // Neither tool ever observes its token.
        await Task.Run(harness.Registry.CancelAll, TestContext.Current.CancellationToken)
            .WaitAsync(ExecutionHarness.RealLimit, TestContext.Current.CancellationToken);

        Assert.True(first.Token.IsCancellationRequested);
        Assert.True(second.Token.IsCancellationRequested);
    }

    [Fact]
    [Trait("Req", "EXE-004")]
    public async Task CancelAll_TaskWaitingForASlot_IsCancelledToo()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var first = await harness.StartRunningAsync();
        var second = harness.Start();

        harness.Registry.CancelAll();
        first.Throw(new OperationCanceledException(first.Token));
        await harness.EndedAsync(first.Task.TaskId);

        // Cancelled while waiting: either its tool never runs, or it runs with a cancelled token.
        var run = harness.Invoker.RunOf(second.TaskId);
        Assert.True(run is null || run.Token.IsCancellationRequested);
        Assert.Empty(harness.MovesOf(second.TaskId));
    }

    private static bool IsDisposed(CancellationToken token)
    {
        try
        {
            _ = token.WaitHandle;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }
}
