using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Execution;

public sealed class DrainDeadlineTests
{
    [Fact]
    [Trait("Req", "EXE-034")]
    [Trait("Req", "EXE-005")]
    public async Task DrainDeadline_RemainingTasks_AreCancelledAndFailedAsDrainedByTheOwner()
    {
        await using var harness = new ExecutionHarness();
        var first = await harness.StartRunningAsync();
        var second = await harness.StartRunningAsync();
        var tokens = new[] { first.Token, second.Token };

        // Neither tool observes its token.
        await DrainedAsync(harness.DrainAsync(TestContext.Current.CancellationToken));

        Assert.All(tokens, token => Assert.True(token.IsCancellationRequested));
        Assert.Equal(2, harness.Moves.Count);
        AssertDrained(harness, first.Task.TaskId);
        AssertDrained(harness, second.Task.TaskId);
    }

    [Fact]
    [Trait("Req", "EXE-034")]
    public async Task DrainDeadline_TaskWaitingForASlot_IsFailedAsDrainedWithoutRunning()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var first = await harness.StartRunningAsync();
        var second = harness.Start();
        var token = first.Token;

        var drain = harness.DrainAsync(TestContext.Current.CancellationToken);
        await harness.WaitForAsync(() => token.IsCancellationRequested, "the cancellation");
        first.Throw(new OperationCanceledException(token));
        await DrainedAsync(drain);
        await harness.RunForAsync(TimeSpan.FromSeconds(5));

        AssertDrained(harness, second.TaskId);
        Assert.Null(harness.Invoker.RunOf(second.TaskId));
    }

    [Theory]
    [Trait("Req", "EXE-034")]
    [Trait("Req", "EXE-031")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DrainDeadline_ToolEndsOnlyOnItsCancelledToken_IsDrainedNotCompleted(bool returns)
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        await using var registration = run.Token.Register(() =>
        {
            if (returns)
            {
                run.Return("too late"u8.ToArray());
            }
            else
            {
                run.Throw(new OperationCanceledException(run.Token));
            }
        });

        await DrainedAsync(harness.DrainAsync(TestContext.Current.CancellationToken));
        await harness.RunForAsync(TimeSpan.FromSeconds(5));

        AssertDrained(harness, run.Task.TaskId);
    }

    [Fact]
    [Trait("Req", "EXE-034")]
    [Trait("Req", "EXE-033")]
    public async Task DrainDeadline_ReturnedResultStillBeingRetried_KeepsItsResult()
    {
        await using var harness = new ExecutionHarness();
        var down = true;
        harness.Provider.OnMove = (_, _) => Volatile.Read(ref down)
            ? Task.FromException<MoveOutcome>(new FakeDbException())
            : Task.FromResult(MoveOutcome.Moved);
        var run = await harness.StartRunningAsync();
        run.Return("kept"u8.ToArray());
        await harness.WaitForAsync(() => harness.Moves.Count == 1, "the first attempt");
        await harness.SettleAsync();

        var drain = harness.DrainAsync(TestContext.Current.CancellationToken);
        await harness.SettleAsync();
        Volatile.Write(ref down, false);
        await harness.RunUntilAsync(
            () => !harness.HasEntry(run.Task.TaskId), TimeSpan.FromSeconds(20), "the task to end");
        await DrainedAsync(drain);

        Assert.True(harness.Moves.Count >= 2);
        Assert.All(harness.Moves, move =>
        {
            Assert.Equal(TaskTerminalStatus.Completed, move.Status);
            Assert.NotNull(move.Result);
            Assert.Equal("kept"u8.ToArray(), move.Result.Value.ToArray());
        });
    }

    [Fact]
    [Trait("Req", "EXE-034")]
    public async Task DrainDeadline_MoveOfAReturnedResultInFlight_IsNotReplacedByADrainedMove()
    {
        await using var harness = new ExecutionHarness();
        var commit = harness.NewPendingTask();
        harness.Provider.OnMove = async (_, token) =>
        {
            await commit.Task.WaitAsync(token);
            return MoveOutcome.Moved;
        };
        var run = await harness.StartRunningAsync();
        run.Return("kept"u8.ToArray());
        await harness.WaitForAsync(() => harness.Moves.Count == 1, "the move");

        var drain = harness.DrainAsync(TestContext.Current.CancellationToken);
        await harness.RunForAsync(TimeSpan.FromSeconds(2));
        commit.SetResult();
        await DrainedAsync(drain);
        await harness.EndedAsync(run.Task.TaskId);

        Assert.Equal(TaskTerminalStatus.Completed, Assert.Single(harness.Moves).Status);
    }

    [Fact]
    [Trait("Req", "EXE-034")]
    [Trait("Req", "EXE-033")]
    public async Task DrainDeadline_DatabaseBrieflyUnavailable_RetriesTheDrainedMove()
    {
        await using var harness = new ExecutionHarness();
        var attempts = 0;
        harness.Provider.OnMove = (_, _) => Interlocked.Increment(ref attempts) == 1
            ? Task.FromException<MoveOutcome>(new FakeDbException())
            : Task.FromResult(MoveOutcome.Moved);
        var run = await harness.StartRunningAsync();

        var drain = harness.DrainAsync(TestContext.Current.CancellationToken);
        await harness.RunUntilAsync(() => harness.Moves.Count == 2, TimeSpan.FromSeconds(10), "the retry");
        await DrainedAsync(drain);

        Assert.All(harness.Moves, move => Assert.Equal(TaskTerminalReason.Drained, move.Reason));
        Assert.Equal(run.Task.TaskId, harness.Moves[1].TaskId);
    }

    [Theory]
    [Trait("Req", "EXE-034")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DrainDeadline_CancelledWhileMovesCannotSucceed_Ends(bool moveHangs)
    {
        await using var harness = new ExecutionHarness();
        var never = harness.NewPendingTask();
        harness.Provider.OnMove = moveHangs
            ? async (_, token) =>
            {
                await never.Task.WaitAsync(token);
                return MoveOutcome.Moved;
            }
        : static (_, _) => Task.FromException<MoveOutcome>(new FakeDbException());
        await harness.StartRunningAsync();
        using var deadline = new CancellationTokenSource();

        var drain = harness.DrainAsync(deadline.Token);
        await harness.WaitForAsync(() => harness.Moves.Count >= 1, "the drained move");
        await harness.SettleAsync();
        await deadline.CancelAsync();

        await DrainedAsync(drain);
    }

    [Fact]
    [Trait("Req", "EXE-034")]
    public async Task Start_AfterTheDrainRequest_DoesNotRunTheTool()
    {
        await using var harness = new ExecutionHarness();
        await DrainedAsync(harness.DrainAsync(TestContext.Current.CancellationToken));

        var task = harness.Start();
        await harness.RunForAsync(TimeSpan.FromSeconds(5));

        Assert.Null(harness.Invoker.RunOf(task.TaskId));
    }

    [Fact]
    [Trait("Req", "EXE-034")]
    public async Task Start_WhileTheDrainIsStillMoving_DoesNotRunTheTool()
    {
        await using var harness = new ExecutionHarness();
        var commit = harness.NewPendingTask();
        harness.Provider.OnMove = async (_, token) =>
        {
            await commit.Task.WaitAsync(token);
            return MoveOutcome.Moved;
        };
        await harness.StartRunningAsync();
        var drain = harness.DrainAsync(TestContext.Current.CancellationToken);
        await harness.WaitForAsync(() => harness.Moves.Count == 1, "the drained move");

        var late = harness.Start();
        await harness.RunForAsync(TimeSpan.FromSeconds(2));
        commit.SetResult();
        await DrainedAsync(drain);
        await harness.RunForAsync(TimeSpan.FromSeconds(2));

        Assert.Null(harness.Invoker.RunOf(late.TaskId));
    }

    /// <summary>Waits for the drain; ending with its own cancellation is an end too.</summary>
    private static async Task DrainedAsync(Task drain)
    {
        try
        {
            await drain.WaitAsync(ExecutionHarness.RealLimit, TestContext.Current.CancellationToken);
        }
        catch (OperationCanceledException) when (drain.IsCanceled)
        {
        }
    }

    private static void AssertDrained(ExecutionHarness harness, Guid taskId)
    {
        var move = Assert.Single(harness.MovesOf(taskId));
        Assert.Equal(TaskTerminalStatus.Failed, move.Status);
        Assert.Equal(TaskTerminalReason.Drained, move.Reason);
        Assert.Equal(harness.State.InstanceId, move.OwnerInstanceId);
        Assert.Null(move.Result);
    }
}
