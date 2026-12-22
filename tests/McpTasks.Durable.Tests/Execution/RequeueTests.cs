using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.Tests.Execution;

/// <summary>
/// An abandoned task whose tool was never started here goes back to the queue (EXE-041); one whose
/// tool was started here is failed instead (EXE-040, in <see cref="AbandonedTaskTests"/>).
/// </summary>
public sealed class RequeueTests
{
    private static readonly TimeSpan _quiet = TimeSpan.FromSeconds(60);

    [Fact]
    [Trait("Req", "EXE-041")]
    [Trait("Req", "EXE-039")]
    public async Task TryFailAbandoned_TaskNeverStartedHere_RequeuesItOnTheDataPlaneAndMakesNoMove()
    {
        await using var harness = new ExecutionHarness();
        var taskId = StorageIds.NewTaskId();
        var instance = harness.State.InstanceId;

        Assert.True(harness.Executor.TryFailAbandoned(taskId, instance));
        await harness.WaitForAsync(() => harness.Statements.Requeues.Count == 1, "the requeue");
        await harness.RunForAsync(_quiet);

        var requeue = Assert.Single(harness.Statements.Requeues);
        Assert.Equal((taskId, instance, ConnectionPlane.Data), requeue);
        Assert.Empty(harness.Moves);
        Assert.Empty(harness.Metrics.Terminals);
        Assert.Empty(harness.Callback.Contexts);
        Assert.Empty(harness.Invoker.Runs);
        Assert.Equal(0, harness.Slots.RunningCount);
    }

    [Theory]
    [Trait("Req", "EXE-041")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Requeue_AnyAnswer_EndsTheRequestWithNothingFurtherDone(bool requeued)
    {
        await using var harness = new ExecutionHarness();
        harness.Statements.OnRequeueTask = (_, _) => requeued;
        var taskId = StorageIds.NewTaskId();

        Assert.True(harness.Executor.TryFailAbandoned(taskId, harness.State.InstanceId));
        await harness.WaitForAsync(() => harness.Statements.Requeues.Count == 1, "the requeue");
        await harness.RunForAsync(_quiet);

        Assert.Single(harness.Statements.Requeues);
        Assert.Empty(harness.Moves);
        Assert.Empty(harness.Metrics.Terminals);
        Assert.Empty(harness.Callback.Contexts);
        Assert.DoesNotContain(harness.Logs.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    [Trait("Req", "EXE-041")]
    [Trait("Req", "EXE-039")]
    public async Task Requeue_Throws_IsLoggedAtWarningNotRetriedAndALaterRequestAsksAgain()
    {
        await using var harness = new ExecutionHarness();
        var fail = true;
        harness.Statements.OnRequeueTaskAsync = (_, _) => Volatile.Read(ref fail)
            ? Task.FromException<bool>(new InvalidOperationException("database says no"))
            : Task.FromResult(true);
        var taskId = StorageIds.NewTaskId();
        var instance = harness.State.InstanceId;

        Assert.True(harness.Executor.TryFailAbandoned(taskId, instance));
        await harness.WaitForAsync(
            () => harness.Logs.Entries.Any(e => e.Level == LogLevel.Warning),
            "the warning");
        await harness.RunForAsync(_quiet);

        Assert.Single(harness.Statements.Requeues);
        Assert.Empty(harness.Moves);
        Assert.Empty(harness.Metrics.Terminals);
        Volatile.Write(ref fail, false);

        Assert.True(harness.Executor.TryFailAbandoned(taskId, instance));
        await harness.WaitForAsync(() => harness.Statements.Requeues.Count == 2, "the second requeue");
        Assert.Empty(harness.Moves);
    }

    [Fact]
    [Trait("Req", "EXE-039")]
    [Trait("Req", "EXE-041")]
    public async Task Requeue_NotAnswered_ReturnsAtOnceAndRefusesWhilePending()
    {
        await using var harness = new ExecutionHarness();
        var answer = harness.NewPendingTask();
        harness.Statements.OnRequeueTaskAsync = async (_, _) =>
        {
            await answer.Task;
            return true;
        };
        var taskId = StorageIds.NewTaskId();
        var instance = harness.State.InstanceId;

        var first = harness.Executor.TryFailAbandoned(taskId, instance);
        await harness.WaitForAsync(() => harness.Statements.Requeues.Count == 1, "the requeue");
        var second = harness.Executor.TryFailAbandoned(taskId, instance);

        Assert.Equal((true, false), (first, second));
        answer.SetResult();
        await harness.RunForAsync(TimeSpan.FromSeconds(5));
        Assert.Single(harness.Statements.Requeues);
        Assert.Empty(harness.Moves);
    }

    [Fact]
    [Trait("Req", "EXE-039")]
    [Trait("Req", "EXE-041")]
    public async Task Requeue_DatabaseDoesNotAnswer_DoesNotBlockTheCaller()
    {
        await using var harness = new ExecutionHarness();
        var gate = harness.NewGate();
        harness.Provider.OnOpenConnection = _ => gate.Wait();

        var result = await Task.Run(
                () => harness.Executor.TryFailAbandoned(StorageIds.NewTaskId(), harness.State.InstanceId),
                TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.True(result);
        gate.Release();
        await harness.WaitForAsync(() => harness.Statements.Requeues.Count == 1, "the requeue");
    }

    [Theory]
    [Trait("Req", "EXE-039")]
    [Trait("Req", "EXE-041")]
    [InlineData("fenced")]
    [InlineData("registered anew")]
    [InlineData("drain requested")]
    public async Task Requeue_InstanceChangesOrDrainIsRequestedAfterTheCall_IsNotIssued(string what)
    {
        await using var harness = new ExecutionHarness();
        var gate = harness.NewGate();
        // Holds the connection open: the request is accepted, the statement not yet issued.
        harness.Provider.OnOpenConnection = _ => gate.Wait();

        Assert.True(harness.Executor.TryFailAbandoned(StorageIds.NewTaskId(), harness.State.InstanceId));
        Task? drain = null;
        switch (what)
        {
            case "fenced":
                harness.State.Fence();
                break;
            case "registered anew":
                harness.State.Fence();
                harness.State.RegisterAnew();
                break;
            default:
                drain = harness.DrainAsync(TestContext.Current.CancellationToken);
                await harness.SettleAsync();
                break;
        }

        gate.Release();
        if (drain is not null)
        {
            await drain.WaitAsync(ExecutionHarness.RealLimit, TestContext.Current.CancellationToken);
        }

        await harness.RunForAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(harness.Statements.Requeues);
        Assert.DoesNotContain(harness.Moves, m => m.Reason == TaskTerminalReason.ToolError);
    }

    [Fact]
    [Trait("Req", "EXE-041")]
    [Trait("Req", "EXE-040")]
    public async Task TryFailAbandoned_TaskStartedUnderAnOlderRegistration_IsRequeuedUnderTheNewOne()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        harness.State.Fence();
        harness.State.RegisterAnew();
        var instance = harness.State.InstanceId;
        run.Throw(new OperationCanceledException());
        await harness.EndedAsync(run.Task.TaskId);

        Assert.True(harness.Executor.TryFailAbandoned(run.Task.TaskId, instance));
        await harness.WaitForAsync(() => harness.Statements.Requeues.Count == 1, "the requeue");

        Assert.Equal(
            (run.Task.TaskId, instance, ConnectionPlane.Data), Assert.Single(harness.Statements.Requeues));
        Assert.Empty(harness.Moves);
        Assert.Empty(harness.Metrics.Terminals);
        Assert.Empty(harness.Callback.Contexts);
    }

    [Theory]
    [Trait("Req", "EXE-040")]
    [Trait("Req", "EXE-041")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryFailAbandoned_AfterTheFinalMoveWasStoredOrFoundTheTaskEnded_RequeuesNotFails(
        bool stored)
    {
        await using var harness = new ExecutionHarness();
        harness.Provider.OnMove = (_, _) => Task.FromResult(stored ? MoveOutcome.Moved : MoveOutcome.AlreadyEnded);
        var run = await harness.StartRunningAsync();
        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);
        var made = harness.Moves.Count;

        Assert.True(harness.Executor.TryFailAbandoned(run.Task.TaskId, harness.State.InstanceId));
        await harness.WaitForAsync(() => harness.Statements.Requeues.Count == 1, "the requeue");
        await harness.RunForAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(made, harness.Moves.Count);
    }
}
