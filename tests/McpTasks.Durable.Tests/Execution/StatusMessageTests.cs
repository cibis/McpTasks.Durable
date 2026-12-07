using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Execution;

public sealed class StatusMessageTests
{
    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(15);

    [Fact]
    [Trait("Req", "EXE-030")]
    public async Task StatusMessage_Reported_IsWrittenWithoutChangingTheStateToAnotherOne()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();

        run.Status.Report("a");
        await WritesAsync(harness, 1);

        var write = harness.Statements.StatusWrites[0];
        Assert.Equal("a", write.StatusMessage);
        Assert.Contains(write.Status, new ActiveTaskStatus?[] { null, ActiveTaskStatus.Working });
    }

    [Theory]
    [Trait("Req", "EXE-030")]
    [InlineData(15)]
    [InlineData(60)]
    public async Task StatusMessage_ManyUpdatesWithinTheInterval_WritesOnlyTheLatestAfterIt(int seconds)
    {
        var interval = TimeSpan.FromSeconds(seconds);
        await using var harness = new ExecutionHarness(o => o.StatusMessageInterval = interval);
        var run = await harness.StartRunningAsync();
        run.Status.Report("a");
        await WritesAsync(harness, 1);
        var first = harness.Log.Of(Calls.UpdateStatus)[0].At;

        run.Status.Report("b");
        run.Status.Report("c");
        run.Status.Report("d");
        await harness.RunForAsync(TimeSpan.FromTicks(first + interval.Ticks - harness.Now - 1));
        Assert.Single(harness.Statements.StatusWrites);

        await harness.RunUntilAsync(() => harness.Statements.StatusWrites.Count == 2, interval, "the second write");
        await harness.RunForAsync(interval * 3);

        Assert.Equal(["a", "d"], harness.Statements.StatusWrites.Select(w => w.StatusMessage));
    }

    [Fact]
    [Trait("Req", "EXE-030")]
    public async Task StatusMessage_UpdatesEverySecond_AreWrittenAtMostOncePerInterval()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();

        for (var second = 0; second < 60; second++)
        {
            run.Status.Report($"step {second}");
            await harness.RunForAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }

        await harness.RunUntilAsync(
            () => harness.Statements.StatusWrites is [.., { StatusMessage: "step 59" }],
            _interval * 2,
            "the latest message");

        var times = harness.Log.Of(Calls.UpdateStatus).Select(c => c.At).ToList();
        Assert.InRange(times.Count, 3, 6);
        Assert.All(times.Zip(times.Skip(1)), pair => Assert.True(
            harness.Time.GetElapsedTime(pair.First, pair.Second) >= _interval,
            $"Two writes {harness.Time.GetElapsedTime(pair.First, pair.Second)} apart."));
    }

    [Fact]
    [Trait("Req", "EXE-030")]
    public async Task StatusMessage_TwoTasks_AreLimitedEachOnItsOwn()
    {
        await using var harness = new ExecutionHarness();
        var first = await harness.StartRunningAsync();
        var second = await harness.StartRunningAsync();

        first.Status.Report("first");
        await WritesAsync(harness, 1);
        second.Status.Report("second");

        // Well within the interval that began with the first task's write.
        await harness.RunUntilAsync(
            () => harness.Statements.StatusWrites.Any(w => w.TaskId == second.Task.TaskId),
            TimeSpan.FromSeconds(5),
            "the other task's write");
    }

    [Fact]
    [Trait("Req", "EXE-030")]
    public async Task Report_WriteStillRunning_DoesNotBlockTheTool()
    {
        await using var harness = new ExecutionHarness();
        var gate = harness.NewGate();
        harness.Statements.OnUpdateStatus = _ =>
        {
            gate.Wait();
            return Task.FromResult(true);
        };
        var run = await harness.StartRunningAsync();

        var reports = Task.Run(
            () =>
            {
                run.Status.Report("a");
                run.Status.Report("b");
            },
            TestContext.Current.CancellationToken);

        await reports.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("Req", "EXE-030")]
    public async Task StatusMessage_WriteFails_IsRetriedAfterTheInterval()
    {
        await using var harness = new ExecutionHarness();
        var attempts = 0;
        harness.Statements.OnUpdateStatus = _ => Interlocked.Increment(ref attempts) == 1
            ? Task.FromException<bool>(new FakeDbException())
            : Task.FromResult(true);
        var run = await harness.StartRunningAsync();

        run.Status.Report("a");
        await WritesAsync(harness, 1);
        await harness.RunUntilAsync(
            () => harness.Statements.StatusWrites.Count == 2, _interval * 2, "the retry");

        var calls = harness.Log.Of(Calls.UpdateStatus);
        Assert.True(harness.Time.GetElapsedTime(calls[0].At, calls[1].At) >= _interval);
        Assert.Equal("a", harness.Statements.StatusWrites[1].StatusMessage);
    }

    [Fact]
    [Trait("Req", "EXE-030")]
    public async Task StatusMessage_NewerOneAfterAFailedWrite_IsTheOneRetried()
    {
        await using var harness = new ExecutionHarness();
        var attempts = 0;
        harness.Statements.OnUpdateStatus = _ => Interlocked.Increment(ref attempts) == 1
            ? Task.FromException<bool>(new FakeDbException())
            : Task.FromResult(true);
        var run = await harness.StartRunningAsync();
        run.Status.Report("a");
        await WritesAsync(harness, 1);
        await harness.SettleAsync();

        run.Status.Report("b");
        await harness.RunUntilAsync(
            () => harness.Statements.StatusWrites.Count == 2, _interval * 2, "the retry");

        Assert.Equal("b", harness.Statements.StatusWrites[1].StatusMessage);
    }

    [Fact]
    [Trait("Req", "EXE-030")]
    public async Task StatusMessage_WriteFails_DoesNotFailTheTask()
    {
        await using var harness = new ExecutionHarness();
        harness.Statements.OnUpdateStatus = static _ => Task.FromException<bool>(new FakeDbException());
        var run = await harness.StartRunningAsync();

        run.Status.Report("a");
        await WritesAsync(harness, 1);
        await harness.RunForAsync(_interval * 2);

        Assert.False(run.Token.IsCancellationRequested);

        run.Return("done"u8.ToArray());
        var move = await harness.MoveOfAsync(run.Task.TaskId);
        Assert.Equal(Durable.Hosting.Contracts.TaskTerminalStatus.Completed, move.Status);
    }

    [Fact]
    [Trait("Req", "EXE-030")]
    public async Task StatusMessage_NotWrittenWhenTheToolExits_IsDropped()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        run.Status.Report("a");
        await WritesAsync(harness, 1);
        run.Status.Report("pending");

        run.Return("done"u8.ToArray());
        var move = await harness.MoveOfAsync(run.Task.TaskId);
        await harness.RunForAsync(_interval * 3);

        Assert.Equal("a", Assert.Single(harness.Statements.StatusWrites).StatusMessage);
        Assert.NotEqual("pending", move.StatusMessage);
    }

    [Fact]
    [Trait("Req", "EXE-030")]
    public async Task Report_AfterTheToolExited_IsIgnored()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);

        run.Status.Report("late");
        await harness.RunForAsync(_interval * 3);

        Assert.Empty(harness.Statements.StatusWrites);
    }

    /// <summary>Waits for the writes, allowing the clock to move up to two intervals.</summary>
    private static Task WritesAsync(ExecutionHarness harness, int count) =>
        harness.RunUntilAsync(
            () => harness.Statements.StatusWrites.Count >= count, _interval * 2, $"{count} status writes");
}
