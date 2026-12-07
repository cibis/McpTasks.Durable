using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Execution;

public sealed class FinalMoveRetryTests
{
    [Fact]
    [Trait("Req", "EXE-033")]
    public async Task FinalMove_DatabaseStaysUnavailable_RetriesDoublingFromHalfASecondToFiveSeconds()
    {
        await using var harness = new ExecutionHarness();

        await AssertDelaysAsync(harness, [0.5, 1, 2, 4, 5, 5]);
    }

    [Fact]
    [Trait("Req", "EXE-033")]
    public async Task FinalMove_ConfiguredDelays_AreUsed()
    {
        await using var harness = new ExecutionHarness(o =>
        {
            o.FinalMoveRetryInitialDelay = TimeSpan.FromSeconds(2);
            o.FinalMoveRetryMaxDelay = TimeSpan.FromSeconds(3);
        });

        await AssertDelaysAsync(harness, [2, 3, 3]);
    }

    [Theory]
    [Trait("Req", "EXE-033")]
    [InlineData("database")]
    [InlineData("timeout")]
    [InlineData("io")]
    [InlineData("invalid operation")]
    public async Task FinalMove_UnavailableError_IsRetriedUntilItSucceeds(string error)
    {
        await using var harness = new ExecutionHarness();
        Exception exception = error switch
        {
            "database" => new FakeDbException(),
            "timeout" => new TimeoutException(),
            "io" => new IOException(),
            _ => new InvalidOperationException(),
        };
        FailMoves(harness, 2, exception);
        var run = await harness.StartRunningAsync();
        var result = "the result"u8.ToArray();

        run.Return(result);
        await harness.RunUntilAsync(() => harness.Moves.Count == 3, TimeSpan.FromSeconds(10), "the third attempt");
        await harness.EndedAsync(run.Task.TaskId);
        await harness.RunForAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(3, harness.Moves.Count);
        Assert.All(harness.Moves, move =>
        {
            Assert.Equal(TaskTerminalStatus.Completed, move.Status);
            Assert.Equal(harness.State.InstanceId, move.OwnerInstanceId);
            Assert.NotNull(move.Result);
            Assert.Equal(result, move.Result.Value.ToArray());
        });
        Assert.Single(harness.Invoker.Runs);
        Assert.False(harness.HasEntry(run.Task.TaskId));
    }

    [Fact]
    [Trait("Req", "EXE-033")]
    public async Task FinalMove_ConnectionCannotBeOpened_IsRetried()
    {
        await using var harness = new ExecutionHarness();
        var down = true;
        var attempts = 0;
        harness.Provider.OnOpenConnection = _ =>
        {
            Interlocked.Increment(ref attempts);
            if (Volatile.Read(ref down))
            {
                throw new FakeDbException();
            }
        };
        var run = await harness.StartRunningAsync();

        run.Return("done"u8.ToArray());
        await harness.RunUntilAsync(
            () => Volatile.Read(ref attempts) >= 2, TimeSpan.FromSeconds(10), "a second open");
        Volatile.Write(ref down, false);
        await harness.RunUntilAsync(() => harness.Moves.Count == 1, TimeSpan.FromSeconds(10), "the move");

        await harness.EndedAsync(run.Task.TaskId);
    }

    [Fact]
    [Trait("Req", "EXE-033")]
    public async Task FinalMove_SelfFenceDeadlineReached_GivesUp()
    {
        await using var harness = new ExecutionHarness();
        harness.Provider.OnMove = static (_, _) => Task.FromException<MoveOutcome>(new FakeDbException());
        var run = await harness.StartRunningAsync();
        var deadline = harness.State.SetDeadline(TimeSpan.FromSeconds(10));

        run.Return("done"u8.ToArray());
        await harness.RunForAsync(TimeSpan.FromSeconds(60));

        Assert.InRange(harness.MoveCalls.Count, 3, 6);
        Assert.All(harness.MoveCalls, call => Assert.True(call.At <= deadline, "An attempt after the deadline."));
        await harness.EndedAsync(run.Task.TaskId);
    }

    [Fact]
    [Trait("Req", "EXE-033")]
    public async Task FinalMove_DeadlineKeepsMovingLater_KeepsRetryingPastTheFirstOne()
    {
        await using var harness = new ExecutionHarness();
        harness.Provider.OnMove = static (_, _) => Task.FromException<MoveOutcome>(new FakeDbException());
        var run = await harness.StartRunningAsync();
        var first = harness.State.SetDeadline(TimeSpan.FromSeconds(8));

        run.Return("done"u8.ToArray());
        for (var second = 0; second < 30; second++)
        {
            harness.State.SetDeadline(TimeSpan.FromSeconds(8));
            await harness.RunForAsync(TimeSpan.FromSeconds(1));
        }

        Assert.Contains(harness.MoveCalls, call => call.At > first + TimeSpan.FromSeconds(10).Ticks);
        Assert.True(harness.HasEntry(run.Task.TaskId));
    }

    [Theory]
    [Trait("Req", "EXE-033")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolExits_InstanceFencedOrRegisteredAnew_TheTaskIsNotMoved(bool registeredAnew)
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        harness.State.Fence();
        if (registeredAnew)
        {
            harness.State.RegisterAnew();
        }

        run.Return("done"u8.ToArray());
        await harness.RunForAsync(TimeSpan.FromSeconds(20));

        Assert.Empty(harness.Moves);
        await harness.EndedAsync(run.Task.TaskId);
    }

    [Theory]
    [Trait("Req", "EXE-033")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalMoveRetry_InstanceFencedOrRegisteredAnewMeanwhile_Stops(bool registeredAnew)
    {
        await using var harness = new ExecutionHarness();
        harness.Provider.OnMove = static (_, _) => Task.FromException<MoveOutcome>(new FakeDbException());
        var run = await harness.StartRunningAsync();
        run.Return("done"u8.ToArray());
        await harness.WaitForAsync(() => harness.Moves.Count == 1, "the first attempt");
        await harness.SettleAsync();

        harness.State.Fence();
        if (registeredAnew)
        {
            harness.State.RegisterAnew();
        }

        harness.Provider.OnMove = static (_, _) => Task.FromResult(MoveOutcome.Moved);
        await harness.RunForAsync(TimeSpan.FromSeconds(20));

        Assert.Single(harness.Moves);
        await harness.EndedAsync(run.Task.TaskId);
    }

    private static void FailMoves(ExecutionHarness harness, int times, Exception exception)
    {
        var attempts = 0;
        harness.Provider.OnMove = (_, _) => Interlocked.Increment(ref attempts) <= times
            ? Task.FromException<MoveOutcome>(exception)
            : Task.FromResult(MoveOutcome.Moved);
    }

    /// <summary>
    /// Every attempt fails; checks that each next one comes after exactly the expected delay, to the
    /// millisecond.
    /// </summary>
    private static async Task AssertDelaysAsync(ExecutionHarness harness, double[] delays)
    {
        var margin = TimeSpan.FromMilliseconds(1);
        harness.Provider.OnMove = static (_, _) => Task.FromException<MoveOutcome>(new FakeDbException());
        var run = await harness.StartRunningAsync();
        run.Return("done"u8.ToArray());
        await harness.WaitForAsync(() => harness.Moves.Count == 1, "the first attempt");

        for (var retry = 0; retry < delays.Length; retry++)
        {
            var delay = TimeSpan.FromSeconds(delays[retry]);
            var made = retry + 1;
            await harness.WaitForAsync(() => harness.Time.HasTimerDueWithin(delay), $"the delay of {delay}");
            await harness.SettleAsync();

            await harness.AdvanceAsync(delay - margin);
            Assert.True(harness.Moves.Count == made, $"Retry {made} came before {delay}.");

            harness.Time.Advance(margin);
            await harness.WaitForAsync(() => harness.Moves.Count == made + 1, $"retry {made} after {delay}");
        }
    }
}
