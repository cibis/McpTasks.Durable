using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Execution;

/// <summary>A delivery whose claim or answer read fails (EXE-027).</summary>
public sealed class DeliveryFailureTests
{
    [Theory]
    [Trait("Req", "EXE-027")]
    [Trait("Req", "EXE-011")]
    [InlineData("database")]
    [InlineData("timeout")]
    [InlineData("io")]
    [InlineData("invalid operation")]
    [InlineData("open connection")]
    public async Task DeliveryClaim_DatabaseUnavailable_GivesTheRunningSlotBack(string failure)
    {
        await using var harness = new ExecutionHarness();
        var (run, asked) = await harness.StartHeldAsync();
        var attempts = 0;
        if (failure == "open connection")
        {
            harness.Provider.OnOpenConnection = _ =>
            {
                Interlocked.Increment(ref attempts);
                throw new FakeDbException();
            };
        }
        else
        {
            harness.Provider.OnClaimDelivery = _ =>
            {
                Interlocked.Increment(ref attempts);
                return Task.FromException<DeliveryClaimOutcome>(Error(failure));
            };
        }

        Assert.True(harness.Deliver(asked));
        await harness.WaitForAsync(() => Volatile.Read(ref attempts) == 1, "the attempt");
        await harness.RunForAsync(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));

        Assert.Equal(1, Volatile.Read(ref attempts));
        Assert.Equal(0, harness.Slots.RunningCount);
        Assert.Equal(50, harness.Slots.FreeRunningSlots);
        Assert.Equal(1, harness.Slots.WaitingCount);
        Assert.Equal(0, harness.Slots.AnswersWaitingForSlot);
        Assert.False(asked.Answer.IsCompleted);
        Assert.False(run.Token.IsCancellationRequested);
        Assert.Equal(0, harness.ReadsOf(asked));
        Assert.Empty(harness.WorkingWrites());
        Assert.Empty(harness.Moves);
    }

    [Theory]
    [Trait("Req", "EXE-027")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeliveryClaim_Failed_HandingTheAnswerOverAgainRetriesIt(bool openFails)
    {
        await using var harness = new ExecutionHarness();
        var (_, asked) = await harness.StartHeldAsync();
        var attempts = 0;
        if (openFails)
        {
            harness.Provider.OnOpenConnection = _ =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    throw new FakeDbException();
                }
            };
        }
        else
        {
            harness.Provider.OnClaimDelivery = _ => Interlocked.Increment(ref attempts) == 1
                ? Task.FromException<DeliveryClaimOutcome>(new FakeDbException())
                : Task.FromResult(DeliveryClaimOutcome.Claimed);
        }

        harness.Deliver(asked);
        await harness.WaitForAsync(
            () => Volatile.Read(ref attempts) == 1 && harness.Slots.RunningCount == 0, "the failed attempt");
        await harness.SettleAsync();

        Assert.True(harness.Deliver(asked));
        await asked.AssertAnsweredAsync();
        Assert.Equal(1, harness.Slots.RunningCount);
        Assert.Equal(0, harness.Slots.WaitingCount);
    }

    [Fact]
    [Trait("Req", "EXE-027")]
    [Trait("Req", "EXE-011")]
    public async Task DeliveryClaim_FailedAndTheSlotTakenSince_TheTaskWaitsForASlotAtTheNextHandover()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        harness.Provider.OnClaimDelivery =
            static _ => Task.FromException<DeliveryClaimOutcome>(new FakeDbException());
        var (_, asked) = await harness.StartHeldAsync();
        harness.Deliver(asked);
        await harness.WaitForAsync(
            () => harness.ClaimsOf(asked) == 1 && harness.Slots.RunningCount == 0, "the failed claim");
        await harness.SettleAsync();
        await harness.StartRunningAsync();
        Assert.Equal(0, harness.Slots.AnswersWaitingForSlot);

        Assert.False(harness.Deliver(asked));

        Assert.Equal(1, harness.Slots.AnswersWaitingForSlot);
        Assert.Equal(1, harness.ClaimsOf(asked));
    }

    [Fact]
    [Trait("Req", "EXE-027")]
    public async Task DeliveryClaim_FailedAfterCommitting_ReleasesNothingAndTheWaitEndsAsATimeout()
    {
        await using var harness = new ExecutionHarness();
        var attempts = 0;
        harness.Provider.OnClaimDelivery = _ => Interlocked.Increment(ref attempts) == 1
            ? Task.FromException<DeliveryClaimOutcome>(new FakeDbException())
            : Task.FromResult(DeliveryClaimOutcome.AlreadyDelivered);
        var (run, asked) = await harness.StartHeldAsync();
        harness.Deliver(asked);
        await harness.WaitForAsync(
            () => Volatile.Read(ref attempts) == 1 && harness.Slots.RunningCount == 0, "the failed claim");
        await harness.SettleAsync();

        harness.Deliver(asked);
        await harness.WaitForAsync(
            () => Volatile.Read(ref attempts) == 2 && harness.Slots.RunningCount == 0, "the lost claim");
        await harness.SettleAsync();

        Assert.False(asked.Answer.IsCompleted);
        Assert.Equal(1, harness.Slots.WaitingCount);
        Assert.Equal(0, harness.ReadsOf(asked));
        Assert.False(run.Token.IsCancellationRequested);

        await harness.AdvanceAsync(harness.Options.MaxInputWait + TimeSpan.FromSeconds(1));
        await asked.AssertNoAnswerAsync();
        Assert.Equal(TaskTerminalReason.InputTimeout, Assert.Single(harness.Moves).Reason);
    }

    [Fact]
    [Trait("Req", "EXE-027")]
    [Trait("Req", "EXE-025")]
    public async Task DeliveryClaim_NotWonThenTaskCancelled_GivesNoAnswer()
    {
        await using var harness = new ExecutionHarness();
        harness.Provider.OnClaimDelivery = static _ => Task.FromResult(DeliveryClaimOutcome.AlreadyDelivered);
        var (run, asked) = await harness.StartHeldAsync();
        harness.Deliver(asked);
        await harness.WaitForAsync(() => harness.ClaimsOf(asked) == 1, "the claim");
        await harness.SettleAsync();

        harness.Registry.Cancel(run.Task.TaskId);

        await asked.AssertNoAnswerAsync();
        await harness.WaitForAsync(() => harness.Slots.WaitingCount == 0, "the waiting slot to be freed");
    }

    [Fact]
    [Trait("Req", "EXE-027")]
    [Trait("Req", "EXE-024")]
    public async Task DeliveryClaim_OneOfSeveralFails_TheClaimAlreadyWonIsNotRepeated()
    {
        await using var harness = new ExecutionHarness();
        var (run, first) = await harness.StartHeldAsync();
        var second = await harness.HoldAsync(run);
        var failures = 0;
        harness.Provider.OnClaimDelivery = _ =>
        {
            // The second claim made fails, whichever request it is for.
            var number = Interlocked.Increment(ref failures);
            return number == 2
                ? Task.FromException<DeliveryClaimOutcome>(new FakeDbException())
                : Task.FromResult(DeliveryClaimOutcome.Claimed);
        };

        harness.Deliver(first);
        harness.Deliver(second);
        await harness.WaitForAsync(
            () => Volatile.Read(ref failures) == 2 && harness.Slots.RunningCount == 0, "the failed claim");
        await harness.SettleAsync();

        Assert.False(first.Answer.IsCompleted);
        Assert.False(second.Answer.IsCompleted);
        Assert.Empty(harness.WorkingWrites());
        Assert.Equal(1, harness.Slots.WaitingCount);
        var claims = harness.Log.Of(Calls.ClaimDelivery).Select(c => c.Argument<Guid>(0)).ToList();
        Assert.Equal(2, claims.Count);

        harness.Deliver(first);
        harness.Deliver(second);
        await first.AssertAnsweredAsync();
        await second.AssertAnsweredAsync();
        await harness.SettleAsync();

        var all = harness.Log.Of(Calls.ClaimDelivery).Select(c => c.Argument<Guid>(0)).ToList();
        Assert.Equal(3, all.Count);
        Assert.Single(all, id => id == claims[0]);
        Assert.Equal(2, all.Count(id => id == claims[1]));
        Assert.Single(harness.WorkingWrites());
    }

    [Theory]
    [Trait("Req", "EXE-027")]
    [InlineData("database")]
    [InlineData("timeout")]
    [InlineData("io")]
    [InlineData("invalid operation")]
    public async Task AnswerRead_Unavailable_IsRetriedByTheExecutorWithoutClaimingAgain(string failure)
    {
        await using var harness = new ExecutionHarness();
        var attempts = 0;
        harness.Statements.OnReadAnswer = requestId => Interlocked.Increment(ref attempts) <= 2
            ? Task.FromException<ReadOnlyMemory<byte>?>(Error(failure))
            : Task.FromResult<ReadOnlyMemory<byte>?>(FakeTaskStatements.AnswerOf(requestId));
        var (run, asked) = await harness.StartHeldAsync();

        harness.Deliver(asked);
        await harness.RunUntilAsync(
            () => asked.Answer.IsCompleted, TimeSpan.FromSeconds(10), "the answer");

        await asked.AssertAnsweredAsync();
        Assert.Equal(3, harness.ReadsOf(asked));
        Assert.Equal(1, harness.ClaimsOf(asked));
        Assert.False(run.Token.IsCancellationRequested);
    }

    [Fact]
    [Trait("Req", "EXE-027")]
    public async Task AnswerRead_StaysUnavailable_IsRetriedDoublingFromHalfASecondToFiveSeconds()
    {
        await using var harness = new ExecutionHarness();

        await AssertReadDelaysAsync(harness, [0.5, 1, 2, 4, 5, 5]);
    }

    [Fact]
    [Trait("Req", "EXE-027")]
    public async Task AnswerRead_ConfiguredDelays_AreUsed()
    {
        await using var harness = new ExecutionHarness(o =>
        {
            o.FinalMoveRetryInitialDelay = TimeSpan.FromSeconds(2);
            o.FinalMoveRetryMaxDelay = TimeSpan.FromSeconds(3);
        });

        await AssertReadDelaysAsync(harness, [2, 3, 3]);
    }

    [Theory]
    [Trait("Req", "EXE-027")]
    [Trait("Req", "EXE-025")]
    [InlineData("cancelled")]
    [InlineData("tool exits")]
    public async Task AnswerReadRetry_TheWaitEnds_StopsAndGivesNoAnswer(string ending)
    {
        await using var harness = new ExecutionHarness();
        harness.Statements.OnReadAnswer =
            static _ => Task.FromException<ReadOnlyMemory<byte>?>(new FakeDbException());
        var (run, asked) = await harness.StartHeldAsync();
        harness.Deliver(asked);
        await harness.RunUntilAsync(
            () => harness.ReadsOf(asked) >= 3, TimeSpan.FromSeconds(10), "the retries");

        if (ending == "cancelled")
        {
            harness.Registry.Cancel(run.Task.TaskId);
        }
        else
        {
            run.Return("done"u8.ToArray());
        }

        await asked.AssertNoAnswerAsync();
        await harness.SettleAsync();
        var reads = harness.ReadsOf(asked);
        await harness.RunForAsync(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));

        Assert.Equal(reads, harness.ReadsOf(asked));
        Assert.Equal(1, harness.ClaimsOf(asked));
        Assert.Equal(0, harness.Slots.WaitingCount);
        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);
        await harness.WaitForAsync(() => harness.Slots.RunningCount == 0, "the slot to be freed");
    }

    [Fact]
    [Trait("Req", "EXE-027")]
    [Trait("Req", "EXE-023")]
    public async Task AnswerRead_UnavailableUntilMaxInputWait_TheTaskFailsWithInputTimeout()
    {
        await using var harness = new ExecutionHarness(o => o.MaxInputWait = TimeSpan.FromSeconds(30));
        harness.Statements.OnReadAnswer =
            static _ => Task.FromException<ReadOnlyMemory<byte>?>(new FakeDbException());
        var (run, asked) = await harness.StartHeldAsync();
        harness.Deliver(asked);

        await harness.RunUntilAsync(() => harness.Moves.Count == 1, TimeSpan.FromSeconds(31), "the timeout");

        await asked.AssertNoAnswerAsync();
        Assert.Equal(TaskTerminalReason.InputTimeout, harness.Moves[0].Reason);
        await harness.WaitForAsync(() => run.Token.IsCancellationRequested, "the token to be cancelled");
    }

    [Fact]
    [Trait("Req", "EXE-027")]
    public async Task AnswerRead_FindsNoRequest_CancelsTheTaskAndGivesNoAnswer()
    {
        await using var harness = new ExecutionHarness();
        harness.Statements.OnReadAnswer = static _ => Task.FromResult<ReadOnlyMemory<byte>?>(null);
        var (run, asked) = await harness.StartHeldAsync();

        harness.Deliver(asked);

        await asked.AssertNoAnswerAsync();
        await harness.WaitForAsync(() => run.Token.IsCancellationRequested, "the token to be cancelled");
        await harness.RunForAsync(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(1));
        Assert.Equal(1, harness.ReadsOf(asked));
        Assert.Empty(harness.WorkingWrites());
        Assert.Equal(0, harness.Slots.WaitingCount);
        await harness.ExitAsync(run);
        Assert.Equal(0, harness.Slots.RunningCount);
        Assert.Empty(harness.Moves);
    }

    private static Exception Error(string kind) => kind switch
    {
        "database" => new FakeDbException(),
        "timeout" => new TimeoutException(),
        "io" => new IOException(),
        "invalid operation" => new InvalidOperationException(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown error."),
    };

    /// <summary>
    /// Every read fails; checks that each next one comes after exactly the expected delay, to the
    /// millisecond.
    /// </summary>
    private static async Task AssertReadDelaysAsync(ExecutionHarness harness, double[] delays)
    {
        var margin = TimeSpan.FromMilliseconds(1);
        harness.Statements.OnReadAnswer =
            static _ => Task.FromException<ReadOnlyMemory<byte>?>(new FakeDbException());
        var (_, asked) = await harness.StartHeldAsync();
        harness.Deliver(asked);
        await harness.WaitForAsync(() => harness.ReadsOf(asked) == 1, "the first read");

        for (var retry = 0; retry < delays.Length; retry++)
        {
            var delay = TimeSpan.FromSeconds(delays[retry]);
            var made = retry + 1;
            await harness.WaitForAsync(() => harness.Time.HasTimerDueWithin(delay), $"the delay of {delay}");
            await harness.SettleAsync();

            await harness.AdvanceAsync(delay - margin);
            Assert.True(harness.ReadsOf(asked) == made, $"Retry {made} came before {delay}.");

            harness.Time.Advance(margin);
            await harness.WaitForAsync(() => harness.ReadsOf(asked) == made + 1, $"retry {made} after {delay}");
        }

        Assert.Equal(1, harness.ClaimsOf(asked));
    }
}
