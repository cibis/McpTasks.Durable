using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Execution;

/// <summary>Asking for input: the insert, the held wait, the waiting slots and their limit.</summary>
public sealed class InputRequestTests
{
    [Fact]
    [Trait("Req", "EXE-020")]
    [Trait("Req", "EXE-005")]
    public async Task InputAsked_RunningTask_InsertsTheRequestFencedByThisInstance()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();

        var asked = await harness.HoldAsync(run);

        var insert = Assert.Single(harness.Statements.Inserts);
        Assert.Equal(run.Task.TaskId, insert.TaskId);
        Assert.Equal(harness.State.InstanceId, insert.InstanceId);
        Assert.Equal(asked.RequestId, insert.RequestId);
        Assert.Equal(asked.Request, insert.Request);
        Assert.Equal(ConnectionPlane.Data, insert.Plane);
    }

    [Fact]
    [Trait("Req", "EXE-020")]
    public async Task InputAsked_NoStatusReported_InsertsWithoutAStatusMessage()
    {
        await using var harness = new ExecutionHarness();

        await harness.StartHeldAsync();

        Assert.Null(Assert.Single(harness.Statements.Inserts).StatusMessage);
    }

    [Fact]
    [Trait("Req", "EXE-020")]
    public async Task InputAsked_StatusWritten_InsertsWithThatMessage()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        run.Status.Report("half way");
        await harness.WaitForAsync(() => harness.Statements.StatusWrites.Count == 1, "the status write");
        await harness.SettleAsync();

        await harness.HoldAsync(run);

        Assert.Equal("half way", Assert.Single(harness.Statements.Inserts).StatusMessage);
    }

    [Fact]
    [Trait("Req", "EXE-020")]
    public async Task InputAsked_LatestStatusNotYetWritten_InsertsWithTheLatestMessage()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        run.Status.Report("first");
        await harness.WaitForAsync(() => harness.Statements.StatusWrites.Count == 1, "the status write");
        await harness.SettleAsync();
        run.Status.Report("latest");

        await harness.HoldAsync(run);

        Assert.Equal("latest", Assert.Single(harness.Statements.Inserts).StatusMessage);
    }

    [Fact]
    [Trait("Req", "EXE-020")]
    [Trait("Req", "EXE-010")]
    [Trait("Req", "EXE-011")]
    public async Task HeldWait_Started_OccupiesOneWaitingSlotAndNoRunningSlot()
    {
        await using var harness = new ExecutionHarness();

        var (run, asked) = await harness.StartHeldAsync();

        Assert.Equal(0, harness.Slots.RunningCount);
        Assert.Equal(50, harness.Slots.FreeRunningSlots);
        Assert.Equal(1, harness.Slots.WaitingCount);
        Assert.Equal(199, harness.Slots.FreeWaitingSlots);
        Assert.Equal(0, harness.Slots.AnswersWaitingForSlot);
        Assert.False(run.Token.IsCancellationRequested);
        Assert.False(asked.Answer.IsCompleted);
        Assert.Empty(harness.Moves);
    }

    [Fact]
    [Trait("Req", "EXE-020")]
    public async Task InputAsked_SeveralRequests_TakeOneWaitingSlotAndAreEachInserted()
    {
        await using var harness = new ExecutionHarness();
        var (run, first) = await harness.StartHeldAsync();

        var second = await harness.HoldAsync(run);
        var third = await harness.HoldAsync(run);

        Assert.Equal(
            [first.RequestId, second.RequestId, third.RequestId],
            harness.Statements.Inserts.Select(i => i.RequestId));
        Assert.Equal(1, harness.Slots.WaitingCount);
        Assert.Equal(199, harness.Slots.FreeWaitingSlots);
        Assert.Equal(0, harness.Slots.RunningCount);
    }

    [Fact]
    [Trait("Req", "EXE-020")]
    [Trait("Req", "EXE-010")]
    public async Task HeldWait_Started_LetsATaskWaitingForASlotRun()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var run = await harness.StartRunningAsync();
        var queued = harness.Start();
        await harness.SettleAsync();
        Assert.Single(harness.Invoker.Runs);

        await harness.HoldAsync(run);

        await harness.RunOfAsync(queued.TaskId);
        Assert.Equal(1, harness.Slots.RunningCount);
        Assert.Equal(1, harness.Slots.WaitingCount);
    }

    [Fact]
    [Trait("Req", "EXE-020")]
    [Trait("Req", "EXE-005")]
    public async Task InputAsked_InsertMatchesNoRow_GivesNoAnswerAndCancelsTheTask()
    {
        await using var harness = new ExecutionHarness();
        harness.Statements.OnInsertInputRequest = static _ => Task.FromResult(false);
        var run = await harness.StartRunningAsync();
        var token = run.Token;

        var asked = run.Ask();

        await asked.AssertNoAnswerAsync();
        await harness.WaitForAsync(() => token.IsCancellationRequested, "the token to be cancelled");
        await harness.SettleAsync();
        Assert.Equal(0, harness.Slots.WaitingCount);
        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);
        Assert.Empty(harness.Moves);
        Assert.Equal(0, harness.Slots.RunningCount);
        Assert.Equal(0, harness.Slots.WaitingCount);
    }

    [Theory]
    [Trait("Req", "EXE-020")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InputAsked_InsertFails_CallerGetsTheFailureAndSlotsStayAsBefore(bool openFails)
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        if (openFails)
        {
            harness.Provider.OnOpenConnection = static _ => throw new FakeDbException();
        }
        else
        {
            harness.Statements.OnInsertInputRequest =
                static _ => Task.FromException<bool>(new FakeDbException());
        }

        var asked = run.Ask();

        await Assert.ThrowsAsync<FakeDbException>(() => asked.ResultAsync());
        await harness.SettleAsync();
        Assert.Equal(1, harness.Slots.RunningCount);
        Assert.Equal(0, harness.Slots.WaitingCount);
        Assert.Equal(200, harness.Slots.FreeWaitingSlots);
        Assert.False(run.Token.IsCancellationRequested);
        Assert.Empty(harness.Moves);
        Assert.False(harness.Deliver(asked));

        harness.Provider.OnOpenConnection = static _ => { };
        run.Return("done"u8.ToArray());
        var move = await harness.MoveOfAsync(run.Task.TaskId);
        Assert.Equal(TaskTerminalStatus.Completed, move.Status);
    }

    [Fact]
    [Trait("Req", "EXE-020")]
    public async Task InputAsked_AfterAFailedInsert_CanAskAgain()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        harness.Statements.OnInsertInputRequest = static _ => Task.FromException<bool>(new FakeDbException());
        var failed = run.Ask();
        await Assert.ThrowsAsync<FakeDbException>(() => failed.ResultAsync());
        harness.Statements.OnInsertInputRequest = static _ => Task.FromResult(true);

        var asked = await harness.HoldAsync(run);

        Assert.True(harness.Deliver(asked));
        await asked.AssertAnsweredAsync();
    }

    [Fact]
    [Trait("Req", "EXE-020")]
    public async Task InputAsked_FurtherInsertFails_TheWaitStaysHeldForTheStoredRequest()
    {
        await using var harness = new ExecutionHarness();
        var (run, first) = await harness.StartHeldAsync();
        harness.Statements.OnInsertInputRequest = static _ => Task.FromException<bool>(new FakeDbException());

        var second = run.Ask();

        await Assert.ThrowsAsync<FakeDbException>(() => second.ResultAsync());
        await harness.SettleAsync();
        Assert.Equal(1, harness.Slots.WaitingCount);
        Assert.Equal(0, harness.Slots.RunningCount);
        Assert.False(first.Answer.IsCompleted);
        Assert.True(harness.Deliver(first));
        await first.AssertAnsweredAsync();
    }

    [Fact]
    [Trait("Req", "EXE-020")]
    public async Task RequestCancelled_ByTheCallersToken_StopsOnlyThatCallerAndTheWaitStaysHeld()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        using var caller = new CancellationTokenSource();
        var asked = run.AskAs(caller.Token);
        await harness.InsertedAsync(asked);
        await harness.SettleAsync();

        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked.ResultAsync());
        await harness.SettleAsync();
        Assert.Equal(1, harness.Slots.WaitingCount);
        Assert.Equal(0, harness.Slots.RunningCount);
        Assert.False(run.Token.IsCancellationRequested);
        Assert.True(harness.Deliver(asked));
        await harness.WaitForAsync(() => harness.ClaimsOf(asked) == 1, "the delivery claim");
    }

    [Fact]
    [Trait("Req", "EXE-020")]
    public async Task RequestCancelled_BeforeItIsMade_IsStoredAndHeldAllTheSame()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();

        var asked = run.AskAs(new CancellationToken(canceled: true));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked.ResultAsync());
        await harness.InsertedAsync(asked);
        await harness.WaitForAsync(() => harness.Slots.WaitingCount == 1, "the wait to be held");
        await harness.SettleAsync();
        Assert.Equal(0, harness.Slots.RunningCount);
    }

    [Fact]
    [Trait("Req", "EXE-026")]
    public async Task InputAsked_NoWaitingSlotFree_IsRefusedWithoutAWrite()
    {
        await using var harness = new ExecutionHarness(o => o.MaxWaitingTasks = 1);
        await harness.StartHeldAsync();
        var run = await harness.StartRunningAsync();
        run.Status.Report("working on it");
        await harness.WaitForAsync(() => harness.Statements.StatusWrites.Count == 1, "the status write");
        await harness.SettleAsync();
        var writes = harness.Statements.StatusWrites.Count;

        var refused = run.Ask();

        await Assert.ThrowsAsync<InvalidOperationException>(() => refused.ResultAsync());
        await harness.SettleAsync();
        Assert.Single(harness.Statements.Inserts);
        Assert.Equal(writes, harness.Statements.StatusWrites.Count);
        Assert.Empty(harness.Moves);
        Assert.Equal(1, harness.Slots.RunningCount);
        Assert.Equal(1, harness.Slots.WaitingCount);
        Assert.Equal(0, harness.Slots.FreeWaitingSlots);
        Assert.False(run.Token.IsCancellationRequested);

        run.Return("done"u8.ToArray());
        var move = await harness.MoveOfAsync(run.Task.TaskId);
        Assert.Equal(TaskTerminalStatus.Completed, move.Status);
    }

    [Fact]
    [Trait("Req", "EXE-026")]
    public async Task InputAsked_TaskAlreadyHeldAtTheLimit_IsAccepted()
    {
        await using var harness = new ExecutionHarness(o => o.MaxWaitingTasks = 1);
        var (run, _) = await harness.StartHeldAsync();

        await harness.HoldAsync(run);

        Assert.Equal(2, harness.Statements.Inserts.Count);
        Assert.Equal(1, harness.Slots.WaitingCount);
    }

    [Theory]
    [Trait("Req", "EXE-026")]
    [Trait("Req", "EXE-010")]
    [InlineData("delivered")]
    [InlineData("tool exits")]
    public async Task InputAsked_AfterAWaitingSlotIsFreed_IsAccepted(string freedBy)
    {
        await using var harness = new ExecutionHarness(o => o.MaxWaitingTasks = 1);
        var (held, asked) = await harness.StartHeldAsync();
        var run = await harness.StartRunningAsync();
        var refused = run.Ask();
        await Assert.ThrowsAsync<InvalidOperationException>(() => refused.ResultAsync());

        if (freedBy == "delivered")
        {
            Assert.True(harness.Deliver(asked));
            await asked.AssertAnsweredAsync();
        }
        else
        {
            held.Return("done"u8.ToArray());
            await asked.AssertNoAnswerAsync();
        }

        await harness.WaitForAsync(() => harness.Slots.WaitingCount == 0, "the waiting slot to be freed");
        var accepted = await harness.HoldAsync(run);

        Assert.Equal(1, harness.Slots.WaitingCount);
        Assert.True(harness.Deliver(accepted));
        await accepted.AssertAnsweredAsync();
    }

    [Fact]
    [Trait("Req", "EXE-010")]
    [Trait("Req", "EXE-026")]
    public async Task HeldWaits_DefaultLimit_HoldsTwoHundredAndRefusesTheNext()
    {
        await using var harness = new ExecutionHarness();
        for (var i = 0; i < 200; i++)
        {
            var run = await harness.StartRunningAsync();
            var asked = run.Ask();
            var expected = i + 1;
            await harness.WaitForAsync(
                () => harness.Slots.WaitingCount == expected && harness.Slots.RunningCount == 0,
                $"held wait {expected}");
            Assert.False(asked.Answer.IsCompleted);
        }

        var last = await harness.StartRunningAsync();
        var refused = last.Ask();

        await Assert.ThrowsAsync<InvalidOperationException>(() => refused.ResultAsync());
        Assert.Equal(200, harness.Slots.WaitingCount);
        Assert.Equal(0, harness.Slots.FreeWaitingSlots);
        Assert.Equal(200, harness.Statements.Inserts.Count);
    }

    [Fact]
    [Trait("Req", "EXE-010")]
    [Trait("Req", "EXE-026")]
    public async Task HeldWaits_AskedAtOnce_NeverExceedTheLimit()
    {
        await using var harness = new ExecutionHarness(o => o.MaxWaitingTasks = 2);
        var inserts = harness.NewPendingTask();
        harness.Statements.OnInsertInputRequest = async _ =>
        {
            await inserts.Task;
            return true;
        };
        var runs = new List<ToolRun>();
        for (var i = 0; i < 5; i++)
        {
            runs.Add(await harness.StartRunningAsync());
        }

        var asked = runs.Select(r => r.Ask()).ToList();
        await harness.SettleAsync();

        Assert.Equal(2, harness.Statements.Inserts.Count);
        Assert.InRange(harness.Slots.WaitingCount, 0, 2);
        inserts.SetResult();
        await harness.WaitForAsync(() => harness.Slots.WaitingCount == 2, "two held waits");
        await harness.SettleAsync();

        Assert.Equal(2, harness.Slots.WaitingCount);
        Assert.Equal(0, harness.Slots.FreeWaitingSlots);
        Assert.Equal(3, harness.Slots.RunningCount);
        var refused = asked.Where(a => a.Answer.IsFaulted).ToList();
        Assert.Equal(3, refused.Count);
        Assert.All(refused, a => Assert.IsType<InvalidOperationException>(a.Answer.Exception!.InnerException));
    }
}
