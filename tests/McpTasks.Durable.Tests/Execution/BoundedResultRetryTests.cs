using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Execution;

/// <summary>The end of a move that is retried: the time limit, the second move and what is left.</summary>
public sealed class BoundedResultRetryTests
{
    private static readonly TimeSpan _long = TimeSpan.FromSeconds(120);

    [Theory]
    [Trait("Req", "EXE-033")]
    [InlineData(null)]
    [InlineData(20)]
    public async Task FinalMove_DeadlineAlwaysMovingLater_StartsNoAttemptAfterSelfFenceAfter(int? seconds)
    {
        await using var harness = new ExecutionHarness(o =>
        {
            if (seconds is { } value)
            {
                o.SelfFenceAfterSeconds = value;
            }
        });
        var limit = TimeSpan.FromSeconds(seconds ?? 75);
        // The fake's deadline is always 75 s ahead, as with heartbeats that keep succeeding.
        harness.Provider.OnMove = static (_, _) => Task.FromException<MoveOutcome>(new FakeDbException());
        var run = await harness.StartRunningAsync();

        run.Return("done"u8.ToArray());
        await harness.WaitForAsync(() => harness.Moves.Count == 1, "the first attempt");
        await harness.RunForAsync(limit + TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));

        var attempts = harness.MoveCalls
            .Where(call => call.Argument<MoveRequest>(1).Status == TaskTerminalStatus.Completed)
            .ToList();
        var first = attempts[0].At;
        Assert.All(attempts, call => Assert.True(
            harness.Time.GetElapsedTime(first, call.At) < limit,
            $"An attempt {harness.Time.GetElapsedTime(first, call.At)} after the first failure."));
        // It kept trying until the limit: the delays are at most 5 s.
        Assert.True(
            harness.Time.GetElapsedTime(first, attempts[^1].At) >= limit - TimeSpan.FromSeconds(6),
            "The retries stopped long before the limit.");
        await harness.EndedAsync(run.Task.TaskId);
    }

    [Theory]
    [Trait("Req", "EXE-037")]
    [Trait("Req", "EXE-033")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OutcomeMove_NoLongerRetried_EndsTheTaskOnceAsToolErrorWithoutAResult(
        bool timeLimit, bool jsonRpcError)
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        harness.Provider.OnMove = (move, _) => move.Result is null
            ? Task.FromResult(MoveOutcome.Moved)
            : Task.FromException<MoveOutcome>(timeLimit ? new FakeDbException() : new NotSupportedException());
        var run = await harness.StartRunningAsync();

        run.Return(new ToolOutcome("outcome"u8.ToArray(), Failed: jsonRpcError));
        await harness.RunUntilAsync(
            () => !harness.HasEntry(run.Task.TaskId), _long, "the task to end");
        await harness.RunForAsync(TimeSpan.FromSeconds(10));

        var moves = harness.Moves;
        if (!timeLimit)
        {
            // An error that does not count as unavailable is not retried.
            Assert.Equal(2, moves.Count);
        }

        var last = moves[^1];
        Assert.Single(moves, move => move.Result is null);
        Assert.Equal(run.Task.TaskId, last.TaskId);
        Assert.Equal(
            (TaskTerminalStatus.Failed, TaskTerminalReason.ToolError), (last.Status, last.Reason));
        Assert.Null(last.Result);
        Assert.False(string.IsNullOrWhiteSpace(last.StatusMessage));
        Assert.Equal(harness.State.InstanceId, last.OwnerInstanceId);
        Assert.Equal(
            [(TaskTerminalStatus.Failed, TaskTerminalReason.ToolError)], harness.Metrics.Terminals);
        await harness.WaitForAsync(() => harness.Callback.Contexts.Count == 1, "the terminal callback");
        var context = harness.Callback.Contexts[0];
        Assert.Equal(
            (run.Task.TaskId, TaskTerminalStatus.Failed, TaskTerminalReason.ToolError),
            (context.TaskId, context.Status, context.Reason));
        await harness.WaitForAsync(() => harness.Slots.RunningCount == 0, "the slot to be freed");
    }

    [Theory]
    [Trait("Req", "EXE-037")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OutcomeMove_AndTheSecondMoveFail_NoFurtherMoveAndTheTaskIsLeftAbandoned(
        bool timeLimit, bool secondUnavailable)
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        harness.Provider.OnMove = (move, _) => Task.FromException<MoveOutcome>(
            (move.Result is null ? secondUnavailable : timeLimit)
                ? new FakeDbException()
                : new NotSupportedException());
        var run = await harness.StartRunningAsync();

        run.Return("done"u8.ToArray());
        await harness.RunUntilAsync(
            () => !harness.HasEntry(run.Task.TaskId), _long, "the task to be left");
        var made = harness.Moves.Count;
        await harness.RunForAsync(TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(1));

        Assert.Equal(made, harness.Moves.Count);
        Assert.Single(harness.Moves, move => move.Result is null);
        Assert.Equal(0, harness.Slots.RunningCount);
        Assert.Empty(harness.Metrics.Terminals);
        Assert.Empty(harness.Callback.Contexts);
        // Abandoned: it can be ended on request.
        harness.Provider.OnMove = static (_, _) => Task.FromResult(MoveOutcome.Moved);
        Assert.True(harness.Executor.TryFailAbandoned(run.Task.TaskId, harness.State.InstanceId));
    }

    [Theory]
    [Trait("Req", "EXE-037")]
    [Trait("Req", "EXE-034")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DrainMove_NoLongerRetried_GetsNoSecondMove(bool timeLimit)
    {
        await using var harness = new ExecutionHarness();
        harness.Provider.OnMove = (_, _) => Task.FromException<MoveOutcome>(
            timeLimit ? new FakeDbException() : new NotSupportedException());
        var run = await harness.StartRunningAsync();
        var token = run.Token;

        var drain = harness.DrainAsync(TestContext.Current.CancellationToken);
        await harness.WaitForAsync(() => token.IsCancellationRequested, "the cancellation");
        run.Throw(new OperationCanceledException(token));
        await harness.RunUntilAsync(() => drain.IsCompleted, _long, "the drain to give up");
        await drain;
        await harness.EndedAsync(run.Task.TaskId);
        var made = harness.Moves.Count;
        await harness.RunForAsync(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));

        Assert.Equal(made, harness.Moves.Count);
        Assert.All(harness.Moves, move => Assert.Equal(TaskTerminalReason.Drained, move.Reason));
        if (!timeLimit)
        {
            Assert.Single(harness.Moves);
        }
        else
        {
            var first = harness.MoveCalls[0].At;
            Assert.All(harness.MoveCalls, call => Assert.True(
                harness.Time.GetElapsedTime(first, call.At) < TimeSpan.FromSeconds(75)));
        }

        Assert.Equal(0, harness.Slots.RunningCount);
    }

    [Theory]
    [Trait("Req", "EXE-037")]
    [Trait("Req", "EXE-023")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InputTimeoutMove_NoLongerRetried_GetsNoSecondMove(bool timeLimit)
    {
        await using var harness = new ExecutionHarness(o => o.MaxInputWait = TimeSpan.FromSeconds(10));
        harness.Provider.OnMove = (_, _) => Task.FromException<MoveOutcome>(
            timeLimit ? new FakeDbException() : new NotSupportedException());
        var (run, asked) = await harness.StartHeldAsync();
        var token = run.Token;

        await harness.RunUntilAsync(() => token.IsCancellationRequested, _long, "the timeout move to be given up");
        await asked.AssertNoAnswerAsync();
        run.Throw(new OperationCanceledException(token));
        await harness.EndedAsync(run.Task.TaskId);
        var made = harness.Moves.Count;
        await harness.RunForAsync(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));

        Assert.Equal(made, harness.Moves.Count);
        Assert.All(harness.Moves, move => Assert.Equal(TaskTerminalReason.InputTimeout, move.Reason));
        if (!timeLimit)
        {
            Assert.Single(harness.Moves);
        }

        Assert.Equal((0, 0), (harness.Slots.RunningCount, harness.Slots.WaitingCount));
    }
}
