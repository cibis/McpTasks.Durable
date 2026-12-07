using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Execution;

/// <summary>
/// A write that is waiting for its connection when the instance fences, registers anew or the task's
/// token is cancelled (EXE-007). The open ignores its token, so only the check made after it can stop
/// the statement. <c>nothing</c> is the control: with no change, the held write is issued.
/// </summary>
public sealed class HeldOpenWriteTests
{
    private const string Nothing = "nothing";
    private const string Fenced = "fenced";
    private const string RegisteredAnew = "registered anew";
    private const string TokenCancelled = "token cancelled";

    [Theory]
    [Trait("Req", "EXE-007")]
    [InlineData(Nothing)]
    [InlineData(Fenced)]
    [InlineData(RegisteredAnew)]
    [InlineData(TokenCancelled)]
    public async Task StatusMessageWrite_ChangeWhileTheConnectionIsAwaited_IsIssuedOnlyWithoutAChange(
        string change)
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        var opens = new HeldOpens(harness);
        run.Status.Report("half way");
        await opens.RequestedAsync();
        Assert.Empty(harness.Statements.StatusWrites);

        await ApplyAsync(harness, run.Task.TaskId, change);
        await opens.CompleteAsync();
        await harness.RunForAsync(harness.Options.StatusMessageInterval * 2);

        Assert.Equal(Expected(change), harness.Statements.StatusWrites.Count);
    }

    [Theory]
    [Trait("Req", "EXE-007")]
    [InlineData(Nothing)]
    [InlineData(Fenced)]
    [InlineData(RegisteredAnew)]
    [InlineData(TokenCancelled)]
    public async Task InputRequestInsert_ChangeWhileTheConnectionIsAwaited_IsIssuedOnlyWithoutAChange(
        string change)
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        var opens = new HeldOpens(harness);
        var asked = run.Ask();
        await opens.RequestedAsync();
        Assert.Empty(harness.Statements.Inserts);

        await ApplyAsync(harness, run.Task.TaskId, change);
        await opens.CompleteAsync();

        Assert.Equal(Expected(change), harness.Statements.Inserts.Count);
    }

    [Fact]
    [Trait("Req", "EXE-007")]
    [Trait("Req", "EXE-025")]
    public async Task InputRequestInsert_TokenCancelledWhileTheConnectionIsAwaited_GivesNoAnswerAndFreesTheWait()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        var opens = new HeldOpens(harness);
        var asked = run.Ask();
        await opens.RequestedAsync();

        await ApplyAsync(harness, run.Task.TaskId, TokenCancelled);
        await opens.CompleteAsync();

        await asked.AssertNoAnswerAsync();
        await harness.WaitForAsync(() => harness.Slots.WaitingCount == 0, "the waiting slot to be free");
        Assert.Equal(harness.Options.MaxWaitingTasks, harness.Slots.FreeWaitingSlots);
    }

    [Theory]
    [Trait("Req", "EXE-007")]
    [InlineData(Nothing)]
    [InlineData(Fenced)]
    [InlineData(RegisteredAnew)]
    [InlineData(TokenCancelled)]
    public async Task ResumingMessageWrite_ChangeWhileTheConnectionIsAwaited_IsIssuedOnlyWithoutAChange(
        string change)
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var (held, asked, _) = await harness.StartHeldWithNoFreeSlotAsync();
        var opens = new HeldOpens(harness);
        harness.Deliver(asked);
        await opens.RequestedAsync();
        Assert.Empty(harness.ResumingWrites());

        await ApplyAsync(harness, held.Task.TaskId, change);
        await opens.CompleteAsync();

        Assert.Equal(Expected(change), harness.ResumingWrites().Count);
    }

    [Theory]
    [Trait("Req", "EXE-007")]
    [Trait("Req", "EXE-022")]
    [InlineData(Nothing)]
    [InlineData(Fenced)]
    [InlineData(RegisteredAnew)]
    [InlineData(TokenCancelled)]
    public async Task DeliveryClaim_ChangeWhileTheConnectionIsAwaited_IsMadeAndReleasesOnlyWithoutAChange(
        string change)
    {
        await using var harness = new ExecutionHarness();
        var (run, asked) = await harness.StartHeldAsync();
        var opens = new HeldOpens(harness);
        Assert.True(harness.Deliver(asked));
        await opens.RequestedAsync();
        Assert.Equal(0, harness.ClaimsOf(asked));

        await ApplyAsync(harness, run.Task.TaskId, change);
        await opens.CompleteAsync();

        Assert.Equal(Expected(change), harness.ClaimsOf(asked));
        if (change == Nothing)
        {
            await asked.AssertAnsweredAsync();
            return;
        }

        if (change == TokenCancelled)
        {
            await asked.AssertNoAnswerAsync();
        }

        AssertNothingReleased(asked);
        Assert.Equal(0, harness.ReadsOf(asked));
        Assert.Empty(harness.WorkingWrites());
    }

    [Theory]
    [Trait("Req", "EXE-007")]
    [InlineData(Nothing)]
    [InlineData(Fenced)]
    [InlineData(RegisteredAnew)]
    [InlineData(TokenCancelled)]
    public async Task WorkingWrite_ChangeWhileTheConnectionIsAwaited_IsIssuedOnlyWithoutAChange(
        string change)
    {
        await using var harness = new ExecutionHarness();
        var (run, asked, opens) = await ResumeUpToTheWorkingWriteAsync(harness);

        await ApplyAsync(harness, run.Task.TaskId, change);
        await opens.CompleteAsync();

        Assert.Equal(Expected(change), harness.WorkingWrites().Count);
        if (change == Nothing)
        {
            await asked.AssertAnsweredAsync();
        }
    }

    [Fact]
    [Trait("Req", "EXE-007")]
    [Trait("Req", "EXE-025")]
    public async Task WorkingWrite_TokenCancelledWhileTheConnectionIsAwaited_ReleasesNoAnswer()
    {
        await using var harness = new ExecutionHarness();
        var (run, asked, opens) = await ResumeUpToTheWorkingWriteAsync(harness);

        await ApplyAsync(harness, run.Task.TaskId, TokenCancelled);
        await opens.CompleteAsync();

        await asked.AssertNoAnswerAsync();
        await harness.WaitForAsync(() => harness.Slots.WaitingCount == 0, "the waiting slot to be free");
    }

    [Theory]
    [Trait("Req", "EXE-007")]
    [Trait("Req", "EXE-025")]
    [InlineData(Fenced)]
    [InlineData(RegisteredAnew)]
    public async Task WithheldInsert_InstanceChangedWithoutACancelledToken_CancelsTheTokenAndGivesNoAnswer(
        string change)
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        var opens = new HeldOpens(harness);
        var asked = run.Ask();
        await opens.RequestedAsync();
        Assert.False(run.Token.IsCancellationRequested);

        await ApplyAsync(harness, run.Task.TaskId, change);
        await opens.CompleteAsync();

        await asked.AssertNoAnswerAsync();
        await harness.WaitForAsync(() => run.Token.IsCancellationRequested, "the task's token to be cancelled");
        await harness.WaitForAsync(() => harness.Slots.WaitingCount == 0, "the waiting slot to be free");
    }

    [Theory]
    [Trait("Req", "EXE-007")]
    [Trait("Req", "EXE-025")]
    [InlineData("claim", Fenced)]
    [InlineData("claim", RegisteredAnew)]
    [InlineData("working", Fenced)]
    [InlineData("working", RegisteredAnew)]
    public async Task WithheldResume_InstanceChangedWithoutACancelledToken_HoldsTheWaitUntilTheTokenIsCancelled(
        string write,
        string change)
    {
        await using var harness = new ExecutionHarness();
        ToolRun run;
        Asked asked;
        HeldOpens opens;
        if (write == "claim")
        {
            (run, asked) = await harness.StartHeldAsync();
            opens = new HeldOpens(harness);
            Assert.True(harness.Deliver(asked));
            await opens.RequestedAsync();
        }
        else
        {
            (run, asked, opens) = await ResumeUpToTheWorkingWriteAsync(harness);
        }

        await ApplyAsync(harness, run.Task.TaskId, change);
        await opens.CompleteAsync();

        await harness.WaitForAsync(() => harness.Slots.RunningCount == 0, "the running slot to be given back");
        AssertNothingReleased(asked);
        Assert.False(asked.Answer.IsCompleted, "The wait ended without a cancelled token.");
        Assert.False(run.Token.IsCancellationRequested, "The withheld write cancelled the token.");
        Assert.Equal(1, harness.Slots.WaitingCount);

        await ApplyAsync(harness, run.Task.TaskId, TokenCancelled);

        await asked.AssertNoAnswerAsync();
        await harness.WaitForAsync(() => harness.Slots.WaitingCount == 0, "the waiting slot to be free");
    }

    [Theory]
    [Trait("Req", "EXE-007")]
    [Trait("Req", "EXE-033")]
    [InlineData(Nothing)]
    [InlineData(Fenced)]
    [InlineData(RegisteredAnew)]
    public async Task FinalMove_ChangeWhileTheConnectionIsAwaited_IsIssuedOnlyWithoutAChange(string change)
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        var opens = new HeldOpens(harness);
        run.Return("done"u8.ToArray());
        await opens.RequestedAsync();
        Assert.Empty(harness.Moves);

        await ApplyAsync(harness, run.Task.TaskId, change);
        await opens.CompleteAsync();
        await harness.RunForAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(Expected(change), harness.Moves.Count);
    }

    [Theory]
    [Trait("Req", "EXE-007")]
    [Trait("Req", "EXE-034")]
    [InlineData(Nothing)]
    [InlineData(Fenced)]
    [InlineData(RegisteredAnew)]
    public async Task DrainedMove_ChangeWhileTheConnectionIsAwaited_IsIssuedOnlyWithoutAChange(string change)
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        var opens = new HeldOpens(harness);
        using var deadline = new CancellationTokenSource();
        var drain = harness.DrainAsync(deadline.Token);
        await opens.RequestedAsync();
        Assert.Empty(harness.Moves);

        await ApplyAsync(harness, run.Task.TaskId, change);
        await opens.CompleteAsync();
        await harness.RunForAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(Expected(change), harness.Moves.Count);
        Assert.All(harness.Moves, move => Assert.Equal(TaskTerminalReason.Drained, move.Reason));

        await deadline.CancelAsync();
        try
        {
            await drain.WaitAsync(ExecutionHarness.RealLimit, TestContext.Current.CancellationToken);
        }
        catch (OperationCanceledException) when (drain.IsCanceled)
        {
        }
    }

    private static int Expected(string change) => change == Nothing ? 1 : 0;

    /// <summary>
    /// Changes the instance or cancels the task. A fence or a new registration changes only the
    /// instance state, so that the instance check is tested without the registry.
    /// </summary>
    private static async Task ApplyAsync(ExecutionHarness harness, Guid taskId, string change)
    {
        switch (change)
        {
            case Nothing:
                break;
            case Fenced:
                harness.State.Fence();
                break;
            case RegisteredAnew:
                harness.State.RegisterAnew();
                break;
            case TokenCancelled:
                harness.Registry.Cancel(taskId);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change), change, "Unknown change.");
        }

        await harness.SettleAsync();
    }

    /// <summary>
    /// Delivers an answer and holds the connection asked for after the answer was read: the one of the
    /// <c>working</c> write.
    /// </summary>
    private static async Task<(ToolRun Run, Asked Asked, HeldOpens Opens)> ResumeUpToTheWorkingWriteAsync(
        ExecutionHarness harness)
    {
        var (run, asked) = await harness.StartHeldAsync();
        HeldOpens? opens = null;
        harness.Statements.OnReadAnswer = requestId =>
        {
            Volatile.Write(ref opens, new HeldOpens(harness));
            return Task.FromResult<ReadOnlyMemory<byte>?>(FakeTaskStatements.AnswerOf(requestId));
        };

        Assert.True(harness.Deliver(asked));
        await harness.WaitForAsync(() => Volatile.Read(ref opens) is not null, "the answer to be read");
        await opens!.RequestedAsync();
        Assert.Empty(harness.WorkingWrites());
        Assert.False(asked.Answer.IsCompleted);
        return (run, asked, opens);
    }

    private static void AssertNothingReleased(Asked asked) =>
        Assert.False(
            asked.Answer.IsCompletedSuccessfully && asked.Answer.Result.HasValue,
            "The tool got an answer.");

    /// <summary>Holds every connection asked for from now on until the test completes the opens.</summary>
    private sealed class HeldOpens
    {
        private readonly ExecutionHarness _harness;
        private readonly TaskCompletionSource _release;
        private int _requested;

        public HeldOpens(ExecutionHarness harness)
        {
            _harness = harness;
            _release = harness.NewPendingTask();
            harness.Provider.HoldOpen = _ =>
            {
                Interlocked.Increment(ref _requested);
                return _release.Task;
            };
        }

        public Task RequestedAsync() =>
            _harness.WaitForAsync(() => Volatile.Read(ref _requested) > 0, "a connection to be asked for");

        /// <summary>Completes the held opens, waits until one is handed out and lets the executor react.</summary>
        public async Task CompleteAsync()
        {
            var opened = _harness.Log.Count(Calls.OpenConnection);
            _release.SetResult();
            await _harness.WaitForAsync(
                () => _harness.Log.Count(Calls.OpenConnection) > opened, "the connection to be opened");
            await _harness.SettleAsync();
        }
    }
}
