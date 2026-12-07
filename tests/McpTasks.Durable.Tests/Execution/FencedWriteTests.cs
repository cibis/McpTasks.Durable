using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Tests.Execution;

public sealed class FencedWriteTests
{
    [Theory]
    [Trait("Req", "EXE-005")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalMove_AnyOutcome_IsTheOwnerVariantOfThisInstance(bool failed)
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();

        run.Return(new ToolOutcome("done"u8.ToArray(), failed));
        var move = await harness.MoveOfAsync(run.Task.TaskId);

        Assert.Equal(harness.State.InstanceId, move.OwnerInstanceId);
    }

    [Fact]
    [Trait("Req", "EXE-005")]
    public async Task StatusWrite_ReportedMessage_IsFencedByThisInstance()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();

        run.Status.Report("half way");
        await harness.RunUntilAsync(
            () => harness.Statements.StatusWrites.Count > 0, TimeSpan.FromSeconds(30), "the status write");

        var write = harness.Statements.StatusWrites[0];
        Assert.Equal(run.Task.TaskId, write.TaskId);
        Assert.Equal(harness.State.InstanceId, write.InstanceId);
    }

    [Fact]
    [Trait("Req", "EXE-005")]
    public async Task StatusWrite_MatchesNoRow_CancelsTheLocalTokenAndNothingIsMoved()
    {
        await using var harness = new ExecutionHarness();
        harness.Statements.OnUpdateStatus = static _ => Task.FromResult(false);
        var run = await harness.StartRunningAsync();

        run.Status.Report("half way");
        await harness.RunUntilAsync(
            () => run.Token.IsCancellationRequested, TimeSpan.FromSeconds(30), "the token to be cancelled");
        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);

        Assert.Empty(harness.Moves);
    }

    [Fact]
    [Trait("Req", "EXE-005")]
    public async Task StatusWrite_MatchesNoRow_CancelsOnlyThatTask()
    {
        await using var harness = new ExecutionHarness();
        var lost = await harness.StartRunningAsync();
        var kept = await harness.StartRunningAsync();
        harness.Statements.OnUpdateStatus = write => Task.FromResult(write.TaskId != lost.Task.TaskId);

        lost.Status.Report("half way");
        await harness.RunUntilAsync(
            () => lost.Token.IsCancellationRequested, TimeSpan.FromSeconds(30), "the token to be cancelled");

        Assert.False(kept.Token.IsCancellationRequested);
    }

    [Fact]
    [Trait("Req", "EXE-005")]
    public async Task FinalMove_MatchesNoRow_CancelsTheLocalToken()
    {
        await using var harness = new ExecutionHarness();
        harness.Provider.OnMove = static (_, _) => Task.FromResult(MoveOutcome.AlreadyEnded);
        var run = await harness.StartRunningAsync();
        var token = run.Token;

        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);

        Assert.True(token.IsCancellationRequested);
    }

    [Fact]
    [Trait("Req", "EXE-005")]
    [Trait("Req", "EXE-002")]
    public async Task FinalMove_MatchesNoRow_IsNotRepeated()
    {
        await using var harness = new ExecutionHarness();
        harness.Provider.OnMove = static (_, _) => Task.FromResult(MoveOutcome.AlreadyEnded);
        var run = await harness.StartRunningAsync();

        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);
        await harness.RunForAsync(TimeSpan.FromSeconds(20));

        Assert.Single(harness.Moves);
    }
}
