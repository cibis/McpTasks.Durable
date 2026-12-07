using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Execution;

/// <summary>Handing over answers: resuming into a free slot and the delivery claim.</summary>
public sealed class AnswerDeliveryTests
{
    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _margin = TimeSpan.FromMilliseconds(1);

    [Fact]
    [Trait("Req", "EXE-021")]
    [Trait("Req", "EXE-022")]
    [Trait("Req", "EXE-010")]
    public async Task TryDeliverAnswer_FreeSlot_ReleasesTheStoredAnswerIntoARunningSlot()
    {
        await using var harness = new ExecutionHarness();
        var (run, asked) = await harness.StartHeldAsync();

        var started = harness.Deliver(asked);

        Assert.True(started);
        await asked.AssertAnsweredAsync();
        await harness.SettleAsync();
        Assert.Equal(1, harness.Slots.RunningCount);
        Assert.Equal(0, harness.Slots.WaitingCount);
        Assert.Equal(200, harness.Slots.FreeWaitingSlots);
        Assert.Equal(0, harness.Slots.AnswersWaitingForSlot);
        Assert.Equal(1, harness.ClaimsOf(asked));
        Assert.Equal(1, harness.ReadsOf(asked));
        Assert.Empty(harness.ResumingWrites());
        Assert.False(run.Token.IsCancellationRequested);

        await harness.ExitAsync(run);
        Assert.Equal(0, harness.Slots.RunningCount);
        Assert.Equal(0, harness.Slots.WaitingCount);
    }

    [Fact]
    [Trait("Req", "EXE-022")]
    public async Task Delivery_WonClaim_ClaimsBeforeReadingOnTheDataPlane()
    {
        await using var harness = new ExecutionHarness();
        var (_, asked) = await harness.StartHeldAsync();

        harness.Deliver(asked);
        await asked.AssertAnsweredAsync();

        var claim = Assert.Single(harness.Log.Of(Calls.ClaimDelivery));
        var read = Assert.Single(harness.Log.Of(Calls.ReadAnswer));
        Assert.Equal(asked.RequestId, claim.Argument<Guid>(0));
        Assert.Equal(asked.RequestId, read.Argument<Guid>(0));
        Assert.True(claim.Sequence < read.Sequence, "The answer was read before the claim.");
        Assert.Equal(ConnectionPlane.Data, claim.Argument<ConnectionPlane>(1));
        Assert.Equal(ConnectionPlane.Data, read.Argument<ConnectionPlane>(1));
    }

    [Fact]
    [Trait("Req", "EXE-022")]
    public async Task Delivery_ClaimNotYetCommitted_ReleasesNoAnswer()
    {
        await using var harness = new ExecutionHarness();
        var claim = harness.NewPendingTask();
        harness.Provider.OnClaimDelivery = async _ =>
        {
            await claim.Task;
            return DeliveryClaimOutcome.Claimed;
        };
        var (_, asked) = await harness.StartHeldAsync();

        harness.Deliver(asked);
        await harness.WaitForAsync(() => harness.ClaimsOf(asked) == 1, "the claim");
        await harness.SettleAsync();

        Assert.False(asked.Answer.IsCompleted);
        Assert.Equal(0, harness.ReadsOf(asked));
        claim.SetResult();
        await asked.AssertAnsweredAsync();
    }

    [Fact]
    [Trait("Req", "EXE-022")]
    [Trait("Req", "EXE-027")]
    public async Task Delivery_ClaimNotWon_ReleasesNothingAndGivesTheSlotBack()
    {
        await using var harness = new ExecutionHarness();
        harness.Provider.OnClaimDelivery = static _ => Task.FromResult(DeliveryClaimOutcome.AlreadyDelivered);
        var (run, asked) = await harness.StartHeldAsync();

        harness.Deliver(asked);
        await harness.WaitForAsync(() => harness.ClaimsOf(asked) == 1, "the claim");
        await harness.RunForAsync(TimeSpan.FromSeconds(10));

        Assert.False(asked.Answer.IsCompleted);
        Assert.Equal(0, harness.ReadsOf(asked));
        Assert.Equal(1, harness.ClaimsOf(asked));
        Assert.Empty(harness.WorkingWrites());
        Assert.Equal(0, harness.Slots.RunningCount);
        Assert.Equal(50, harness.Slots.FreeRunningSlots);
        Assert.Equal(1, harness.Slots.WaitingCount);
        Assert.False(run.Token.IsCancellationRequested);
    }

    [Fact]
    [Trait("Req", "EXE-021")]
    [Trait("Req", "EXE-010")]
    [Trait("Req", "EXE-011")]
    public async Task TryDeliverAnswer_NoFreeSlot_DefersAndCountsTheTaskAsWaitingForASlot()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var (held, asked, _) = await harness.StartHeldWithNoFreeSlotAsync();

        var started = harness.Deliver(asked);
        await harness.SettleAsync();

        Assert.False(started);
        Assert.Equal(1, harness.Slots.AnswersWaitingForSlot);
        Assert.Equal(1, harness.Slots.WaitingCount);
        Assert.Equal(1, harness.Slots.RunningCount);
        Assert.Equal(0, harness.Slots.FreeRunningSlots);
        Assert.Equal(0, harness.ClaimsOf(asked));
        Assert.False(asked.Answer.IsCompleted);
        Assert.False(held.Token.IsCancellationRequested);
        Assert.Empty(harness.WorkingWrites());
    }

    [Fact]
    [Trait("Req", "EXE-021")]
    [Trait("Req", "EXE-005")]
    public async Task TryDeliverAnswer_NoFreeSlot_SetsTheResumingMessageWithoutAStatus()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var (held, asked, _) = await harness.StartHeldWithNoFreeSlotAsync();

        harness.Deliver(asked);
        await harness.WaitForAsync(() => harness.Statements.StatusWrites.Count > 0, "the resuming message");
        await harness.SettleAsync();

        var write = Assert.Single(harness.Statements.StatusWrites);
        Assert.Equal(held.Task.TaskId, write.TaskId);
        Assert.Equal(harness.State.InstanceId, write.InstanceId);
        Assert.Equal(HeldWaitHarness.ResumingMessage, write.StatusMessage);
        Assert.Null(write.Status);
    }

    [Fact]
    [Trait("Req", "EXE-021")]
    [Trait("Req", "EXE-005")]
    public async Task ResumingMessage_MatchesNoRow_EndsTheWaitAndCancelsTheTask()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        harness.Statements.OnUpdateStatus = static _ => Task.FromResult(false);
        var (held, asked, other) = await harness.StartHeldWithNoFreeSlotAsync();

        harness.Deliver(asked);

        await asked.AssertNoAnswerAsync();
        await harness.WaitForAsync(() => held.Token.IsCancellationRequested, "the token to be cancelled");
        await harness.WaitForAsync(() => harness.Slots.WaitingCount == 0, "the waiting slot to be freed");
        Assert.Equal(0, harness.Slots.AnswersWaitingForSlot);
        Assert.False(other.Token.IsCancellationRequested);
        Assert.Equal(0, harness.ClaimsOf(asked));
    }

    [Fact]
    [Trait("Req", "EXE-021")]
    [Trait("Req", "EXE-011")]
    public async Task SlotFreed_NoFurtherHandover_TheAnswerStaysWaitingForASlot()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var (_, asked, other) = await harness.StartHeldWithNoFreeSlotAsync();
        harness.Deliver(asked);

        await harness.ExitAsync(other);
        await harness.RunForAsync(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5));

        Assert.Equal(0, harness.ClaimsOf(asked));
        Assert.False(asked.Answer.IsCompleted);
        Assert.Equal(1, harness.Slots.AnswersWaitingForSlot);
    }

    [Fact]
    [Trait("Req", "EXE-021")]
    [Trait("Req", "EXE-011")]
    public async Task SlotFreed_NextHandover_DeliversTheWaitingAnswer()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var (_, asked, other) = await harness.StartHeldWithNoFreeSlotAsync();
        Assert.False(harness.Deliver(asked));
        await harness.ExitAsync(other);

        var started = harness.Deliver(asked);

        Assert.True(started);
        await asked.AssertAnsweredAsync();
        await harness.SettleAsync();
        Assert.Equal(0, harness.Slots.AnswersWaitingForSlot);
        Assert.Equal(0, harness.Slots.WaitingCount);
        Assert.Equal(1, harness.Slots.RunningCount);
    }

    [Fact]
    [Trait("Req", "EXE-011")]
    public async Task Slots_TwoTasksWithAnswersAndNoFreeSlot_CountsBothTasks()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var (_, first) = await harness.StartHeldAsync();
        var (_, second) = await harness.StartHeldAsync();
        await harness.StartRunningAsync();

        harness.Deliver(first);
        harness.Deliver(second);

        Assert.Equal(2, harness.Slots.AnswersWaitingForSlot);
        Assert.Equal(2, harness.Slots.WaitingCount);
    }

    [Fact]
    [Trait("Req", "EXE-011")]
    [Trait("Req", "EXE-024")]
    public async Task Slots_SeveralAnswersOfOneTask_CountTheTaskOnceAndOnlyWhenAllAreAnswered()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var (held, first) = await harness.StartHeldAsync();
        var second = await harness.HoldAsync(held);
        await harness.StartRunningAsync();

        harness.Deliver(first);
        Assert.Equal(0, harness.Slots.AnswersWaitingForSlot);

        harness.Deliver(second);
        Assert.Equal(1, harness.Slots.AnswersWaitingForSlot);

        harness.Deliver(first);
        harness.Deliver(second);
        Assert.Equal(1, harness.Slots.AnswersWaitingForSlot);
        Assert.Equal(1, harness.Slots.WaitingCount);
    }

    [Fact]
    [Trait("Req", "EXE-011")]
    [Trait("Req", "EXE-024")]
    public async Task Slots_NewRequestWhileAnAnswerWaitsForASlot_TaskNoLongerCounts()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var (held, first, other) = await harness.StartHeldWithNoFreeSlotAsync();
        harness.Deliver(first);
        await harness.SettleAsync();

        var second = await harness.HoldAsync(held);

        Assert.Equal(0, harness.Slots.AnswersWaitingForSlot);
        await harness.ExitAsync(other);
        Assert.False(harness.Deliver(first));
        await harness.SettleAsync();
        Assert.Equal(0, harness.ClaimsOf(first));

        Assert.True(harness.Deliver(second));
        await first.AssertAnsweredAsync();
        await second.AssertAnsweredAsync();
    }

    [Fact]
    [Trait("Req", "EXE-021")]
    public async Task ResumingMessage_RepeatedHandoversWithinTheInterval_IsWrittenOnce()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var (_, asked, _) = await harness.StartHeldWithNoFreeSlotAsync();

        for (var tick = 0; tick < 10; tick++)
        {
            Assert.False(harness.Deliver(asked));
            await harness.RunForAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }

        Assert.Single(harness.ResumingWrites());
        Assert.Equal(0, harness.ClaimsOf(asked));
        Assert.Equal(1, harness.Slots.AnswersWaitingForSlot);
    }

    [Fact]
    [Trait("Req", "EXE-021")]
    public async Task ResumingMessage_WriteFails_IsRetriedAtAHandoverAfterTheInterval()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var attempts = 0;
        harness.Statements.OnUpdateStatus = _ => Interlocked.Increment(ref attempts) == 1
            ? Task.FromException<bool>(new FakeDbException())
            : Task.FromResult(true);
        var (held, asked, other) = await harness.StartHeldWithNoFreeSlotAsync();
        harness.Deliver(asked);
        await harness.WaitForAsync(() => harness.Statements.StatusWrites.Count == 1, "the first write");
        await harness.SettleAsync();

        harness.Deliver(asked);
        await harness.RunForAsync(_interval - _margin, TimeSpan.FromSeconds(5));
        harness.Deliver(asked);
        await harness.SettleAsync();
        Assert.Single(harness.Statements.StatusWrites);

        await harness.AdvanceAsync(_margin * 2);
        harness.Deliver(asked);
        await harness.WaitForAsync(() => harness.Statements.StatusWrites.Count == 2, "the retry");

        Assert.Equal(2, harness.ResumingWrites().Count);
        Assert.False(held.Token.IsCancellationRequested);
        await harness.ExitAsync(other);
        Assert.True(harness.Deliver(asked));
        await asked.AssertAnsweredAsync();
    }

    [Fact]
    [Trait("Req", "EXE-021")]
    [Trait("Req", "EXE-030")]
    [Trait("Req", "EXE-024")]
    public async Task ToolStatus_WhileAnAnswerWaitsForASlot_IsHeldAndWrittenAsTheAnswersAreReleased()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var (held, asked, other) = await harness.StartHeldWithNoFreeSlotAsync();
        harness.Deliver(asked);
        await harness.WaitForAsync(() => harness.ResumingWrites().Count == 1, "the resuming message");

        held.Status.Report("from the tool");
        await harness.RunForAsync(_interval * 3, TimeSpan.FromSeconds(5));

        Assert.Equal(
            [HeldWaitHarness.ResumingMessage],
            harness.Statements.StatusWrites.Where(w => w.TaskId == held.Task.TaskId).Select(w => w.StatusMessage));

        await harness.ExitAsync(other);
        harness.Deliver(asked);
        await asked.AssertAnsweredAsync();

        Assert.Equal("from the tool", Assert.Single(harness.WorkingWrites()).StatusMessage);
    }

    [Theory]
    [Trait("Req", "EXE-021")]
    [InlineData("open connection")]
    [InlineData("claim")]
    public async Task TryDeliverAnswer_SlowDeliveryClaim_DoesNotBlockTheCaller(string slow)
    {
        await using var harness = new ExecutionHarness();
        var (_, asked) = await harness.StartHeldAsync();
        var gate = harness.NewGate();
        if (slow == "claim")
        {
            harness.Provider.OnClaimDelivery = _ =>
            {
                gate.Wait();
                return Task.FromResult(DeliveryClaimOutcome.Claimed);
            };
        }
        else
        {
            harness.Provider.OnOpenConnection = _ => gate.Wait();
        }

        var handover = Task.Run(() => harness.Deliver(asked), TestContext.Current.CancellationToken);

        Assert.True(await handover.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.False(asked.Answer.IsCompleted);
        gate.Release();
        await asked.AssertAnsweredAsync();
    }

    [Fact]
    [Trait("Req", "EXE-021")]
    public async Task TryDeliverAnswer_SlowResumingMessageWrite_DoesNotBlockTheCaller()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var (_, asked, _) = await harness.StartHeldWithNoFreeSlotAsync();
        var gate = harness.NewGate();
        harness.Statements.OnUpdateStatus = _ =>
        {
            gate.Wait();
            return Task.FromResult(true);
        };

        var handover = Task.Run(() => harness.Deliver(asked), TestContext.Current.CancellationToken);

        Assert.False(await handover.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        gate.Release();
    }

    [Fact]
    [Trait("Req", "EXE-021")]
    [Trait("Req", "EXE-022")]
    public async Task TryDeliverAnswer_RepeatedForOneRequest_DeliversOnce()
    {
        await using var harness = new ExecutionHarness();
        var claim = harness.NewPendingTask();
        harness.Provider.OnClaimDelivery = async _ =>
        {
            await claim.Task;
            return DeliveryClaimOutcome.Claimed;
        };
        var (_, asked) = await harness.StartHeldAsync();

        Assert.True(harness.Deliver(asked));
        Assert.False(harness.Deliver(asked));
        await harness.WaitForAsync(() => harness.ClaimsOf(asked) == 1, "the claim");
        Assert.False(harness.Deliver(asked));
        claim.SetResult();
        await asked.AssertAnsweredAsync();
        Assert.False(harness.Deliver(asked));
        await harness.SettleAsync();

        Assert.Equal(1, harness.ClaimsOf(asked));
        Assert.Equal(1, harness.ReadsOf(asked));
        Assert.Single(harness.WorkingWrites());
        Assert.Equal(1, harness.Slots.RunningCount);
    }

    [Fact]
    [Trait("Req", "EXE-021")]
    public async Task TryDeliverAnswer_UnknownTaskOrRequest_AnswersFalseAndDoesNothing()
    {
        await using var harness = new ExecutionHarness();
        var (_, asked) = await harness.StartHeldAsync();

        Assert.False(harness.Executor.TryDeliverAnswer(StorageIds.NewTaskId(), asked.RequestId));
        Assert.False(harness.Executor.TryDeliverAnswer(asked.TaskId, Guid.CreateVersion7()));
        await harness.SettleAsync();

        Assert.Empty(harness.Log.Of(Calls.ClaimDelivery));
        Assert.False(asked.Answer.IsCompleted);
        Assert.Equal(0, harness.Slots.RunningCount);
        Assert.True(harness.Deliver(asked));
        await asked.AssertAnsweredAsync();
    }

    [Fact]
    [Trait("Req", "EXE-021")]
    public async Task TryDeliverAnswer_BeforeTheInsertReturns_AnswersFalseAndALaterHandoverDelivers()
    {
        await using var harness = new ExecutionHarness();
        var insert = harness.NewPendingTask();
        harness.Statements.OnInsertInputRequest = async _ =>
        {
            await insert.Task;
            return true;
        };
        var run = await harness.StartRunningAsync();
        var asked = run.Ask();
        await harness.InsertedAsync(asked);

        Assert.False(harness.Deliver(asked));
        await harness.SettleAsync();
        Assert.Equal(0, harness.ClaimsOf(asked));

        insert.SetResult();
        await harness.WaitForAsync(() => harness.Slots.WaitingCount == 1, "the wait to be held");
        await harness.SettleAsync();
        Assert.True(harness.Deliver(asked));
        await asked.AssertAnsweredAsync();
    }

    [Fact]
    [Trait("Req", "EXE-010")]
    [Trait("Req", "EXE-021")]
    [Trait("Req", "EXE-011")]
    public async Task Answers_HandedOverAtOnce_ResumeOnlyIntoFreeRunningSlots()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 2);
        var held = new List<(ToolRun Run, Asked Asked)>();
        for (var i = 0; i < 6; i++)
        {
            held.Add(await harness.StartHeldAsync());
        }

        var results = await Task.WhenAll(held.Select(
            h => Task.Run(() => harness.Deliver(h.Asked), TestContext.Current.CancellationToken)));

        Assert.Equal(2, results.Count(started => started));
        await harness.WaitForAsync(() => held.Count(h => h.Asked.Answer.IsCompleted) == 2, "two answers");
        await harness.SettleAsync();
        Assert.Equal(2, held.Count(h => h.Asked.Answer.IsCompleted));
        Assert.Equal(2, harness.Slots.RunningCount);
        Assert.Equal(0, harness.Slots.FreeRunningSlots);
        Assert.Equal(4, harness.Slots.WaitingCount);
        Assert.Equal(4, harness.Slots.AnswersWaitingForSlot);

        await harness.ExitAsync(held.First(h => h.Asked.Answer.IsCompleted).Run);
        var next = held.Where(h => !h.Asked.Answer.IsCompleted).Select(h => harness.Deliver(h.Asked)).ToList();

        Assert.Single(next, started => started);
        await harness.WaitForAsync(() => held.Count(h => h.Asked.Answer.IsCompleted) == 3, "the third answer");
        await harness.SettleAsync();
        Assert.Equal(2, harness.Slots.RunningCount);
        Assert.Equal(3, harness.Slots.AnswersWaitingForSlot);
    }
}
