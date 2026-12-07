using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Execution;

/// <summary>Several requests of one task, the <c>working</c> write and the order of a task's writes.</summary>
public sealed class SeveralRequestsTests
{
    [Fact]
    [Trait("Req", "EXE-024")]
    public async Task SeveralRequests_OneUnanswered_ClaimsNoAnswerAndWritesNoWorking()
    {
        await using var harness = new ExecutionHarness();
        var (run, first) = await harness.StartHeldAsync();
        var second = await harness.HoldAsync(run);

        Assert.False(harness.Deliver(first));
        Assert.False(harness.Deliver(first));
        run.Status.Report("still waiting");
        await harness.RunForAsync(TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(5));

        Assert.Empty(harness.Log.Of(Calls.ClaimDelivery));
        Assert.Empty(harness.WorkingWrites());
        Assert.False(first.Answer.IsCompleted);
        Assert.False(second.Answer.IsCompleted);
        Assert.Equal(0, harness.Slots.RunningCount);
        Assert.Equal(1, harness.Slots.WaitingCount);
        Assert.Equal(0, harness.Slots.AnswersWaitingForSlot);
    }

    [Theory]
    [Trait("Req", "EXE-024")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeveralRequests_AllHandedOver_ClaimsReadsWritesWorkingAndReleasesThem(bool reversed)
    {
        await using var harness = new ExecutionHarness();
        var (run, first) = await harness.StartHeldAsync();
        var second = await harness.HoldAsync(run);
        var (early, late) = reversed ? (second, first) : (first, second);

        Assert.False(harness.Deliver(early));
        Assert.True(harness.Deliver(late));
        await first.AssertAnsweredAsync();
        await second.AssertAnsweredAsync();
        await harness.SettleAsync();

        Assert.Equal(1, harness.ClaimsOf(first));
        Assert.Equal(1, harness.ClaimsOf(second));
        Assert.Equal(1, harness.ReadsOf(first));
        Assert.Equal(1, harness.ReadsOf(second));
        var write = Assert.Single(harness.WorkingWrites());
        Assert.Equal(run.Task.TaskId, write.TaskId);
        Assert.Equal(harness.State.InstanceId, write.InstanceId);
        var written = harness.Log.Of(Calls.UpdateStatus)[0].Sequence;
        Assert.All(
            harness.Log.Of(Calls.ClaimDelivery, Calls.ReadAnswer),
            call => Assert.True(call.Sequence < written, $"{call.Name} came after the working write."));
        Assert.Equal(1, harness.Slots.RunningCount);
        Assert.Equal(0, harness.Slots.WaitingCount);
    }

    [Fact]
    [Trait("Req", "EXE-024")]
    public async Task WorkingWrite_StillPending_NoAnswerIsReleasedYet()
    {
        await using var harness = new ExecutionHarness();
        var write = harness.NewPendingTask();
        harness.Statements.OnUpdateStatus = async _ =>
        {
            await write.Task;
            return true;
        };
        var (_, asked) = await harness.StartHeldAsync();

        harness.Deliver(asked);
        await harness.WaitForAsync(() => harness.WorkingWrites().Count == 1, "the working write");
        await harness.SettleAsync();

        Assert.False(asked.Answer.IsCompleted);
        write.SetResult();
        await asked.AssertAnsweredAsync();
    }

    [Theory]
    [Trait("Req", "EXE-024")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkingWrite_NoStatusReported_CarriesNoStatusMessage(bool waitedForASlot)
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var (_, asked) = await harness.StartHeldAsync();
        if (waitedForASlot)
        {
            var other = await harness.StartRunningAsync();
            Assert.False(harness.Deliver(asked));
            await harness.WaitForAsync(() => harness.ResumingWrites().Count == 1, "the resuming message");
            await harness.ExitAsync(other);
        }

        Assert.True(harness.Deliver(asked));
        await asked.AssertAnsweredAsync();

        Assert.Null(Assert.Single(harness.WorkingWrites()).StatusMessage);
    }

    [Theory]
    [Trait("Req", "EXE-024")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkingWrite_StatusReported_CarriesTheLastOne(bool reportedWhileHeld)
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        run.Status.Report("before asking");
        await harness.WaitForAsync(() => harness.Statements.StatusWrites.Count == 1, "the status write");
        await harness.SettleAsync();
        var asked = await harness.HoldAsync(run);
        if (reportedWhileHeld)
        {
            run.Status.Report("while held");
        }

        harness.Deliver(asked);
        await asked.AssertAnsweredAsync();

        Assert.Equal(
            reportedWhileHeld ? "while held" : "before asking",
            Assert.Single(harness.WorkingWrites()).StatusMessage);
    }

    [Fact]
    [Trait("Req", "EXE-024")]
    public async Task WorkingWrite_Fails_DoesNotDelayTheAnswers()
    {
        await using var harness = new ExecutionHarness();
        harness.Statements.OnUpdateStatus = static _ => Task.FromException<bool>(new FakeDbException());
        var (run, first) = await harness.StartHeldAsync();
        var second = await harness.HoldAsync(run);

        harness.Deliver(first);
        harness.Deliver(second);

        // The clock does not move: nothing may wait for a retry.
        await first.AssertAnsweredAsync();
        await second.AssertAnsweredAsync();
        await harness.SettleAsync();
        Assert.False(run.Token.IsCancellationRequested);
        Assert.Equal(1, harness.Slots.RunningCount);
        Assert.Equal(0, harness.Slots.WaitingCount);
    }

    [Fact]
    [Trait("Req", "EXE-024")]
    [Trait("Req", "EXE-005")]
    public async Task WorkingWrite_MatchesNoRow_GivesNoAnswerAndCancelsTheTask()
    {
        await using var harness = new ExecutionHarness();
        harness.Statements.OnUpdateStatus = static _ => Task.FromResult(false);
        var (run, asked) = await harness.StartHeldAsync();

        harness.Deliver(asked);

        await asked.AssertNoAnswerAsync();
        await harness.WaitForAsync(() => run.Token.IsCancellationRequested, "the token to be cancelled");
        await harness.ExitAsync(run);
        Assert.Equal(0, harness.Slots.RunningCount);
        Assert.Equal(0, harness.Slots.WaitingCount);
        Assert.Empty(harness.Moves);
    }

    [Theory]
    [Trait("Req", "EXE-024")]
    [InlineData("claim")]
    [InlineData("answer read")]
    [InlineData("working write")]
    public async Task InputAsked_WhileResuming_IsInsertedAfterTheWorkingWriteAndHeldAnew(string stage)
    {
        await using var harness = new ExecutionHarness();
        var (run, first) = await harness.StartHeldAsync();
        var pending = harness.NewPendingTask();
        Block(harness, stage, pending.Task);
        harness.Deliver(first);
        await harness.WaitForAsync(() => Reached(harness, stage, first), $"the {stage}");

        var second = run.Ask();
        await harness.SettleAsync();

        Assert.Single(harness.Statements.Inserts);
        Assert.False(second.Answer.IsCompleted);

        pending.SetResult();
        await first.AssertAnsweredAsync();
        await harness.InsertedAsync(second);
        await harness.WaitForAsync(
            () => harness.Slots.WaitingCount == 1 && harness.Slots.RunningCount == 0, "the new held wait");
        await harness.SettleAsync();

        var working = harness.Log.Of(Calls.UpdateStatus)[0];
        var insert = harness.Log.Of(Calls.InsertInputRequest)[1];
        Assert.True(working.Sequence < insert.Sequence, "Inserted before the working write.");
        Assert.False(second.Answer.IsCompleted);
        Assert.Equal(0, harness.ClaimsOf(second));
        Assert.True(harness.Deliver(second));
        await second.AssertAnsweredAsync();
    }

    [Fact]
    [Trait("Req", "EXE-024")]
    public async Task InputAsked_StatusWriteInFlight_TheInsertWaitsForIt()
    {
        await using var harness = new ExecutionHarness();
        var write = harness.NewPendingTask();
        harness.Statements.OnUpdateStatus = async _ =>
        {
            await write.Task;
            return true;
        };
        var run = await harness.StartRunningAsync();
        run.Status.Report("in flight");
        await harness.WaitForAsync(() => harness.Statements.StatusWrites.Count == 1, "the status write");

        var asked = run.Ask();
        await harness.SettleAsync();

        Assert.Empty(harness.Statements.Inserts);
        write.SetResult();
        await harness.InsertedAsync(asked);
        await harness.WaitForAsync(() => harness.Slots.WaitingCount == 1, "the wait to be held");
    }

    [Fact]
    [Trait("Req", "EXE-024")]
    public async Task InputAsked_InsertInFlight_TheNextInsertWaitsForIt()
    {
        await using var harness = new ExecutionHarness();
        var insert = harness.NewPendingTask();
        harness.Statements.OnInsertInputRequest = async _ =>
        {
            await insert.Task;
            return true;
        };
        var run = await harness.StartRunningAsync();
        var first = run.Ask();
        await harness.InsertedAsync(first);

        var second = run.Ask();
        await harness.SettleAsync();

        Assert.Single(harness.Statements.Inserts);
        insert.SetResult();
        await harness.InsertedAsync(second);
        await harness.SettleAsync();
        Assert.Equal(1, harness.Slots.WaitingCount);
    }

    [Fact]
    [Trait("Req", "EXE-024")]
    public async Task StatusReported_InsertInFlight_NoStatusWriteIsIssuedBesideIt()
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

        run.Status.Report("meanwhile");
        await harness.RunForAsync(TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(5));

        Assert.Empty(harness.Statements.StatusWrites);
        insert.SetResult();
    }

    [Fact]
    [Trait("Req", "EXE-024")]
    public async Task InsertsOfDifferentTasks_OneInFlight_DoNotWaitForEachOther()
    {
        await using var harness = new ExecutionHarness();
        var insert = harness.NewPendingTask();
        var first = await harness.StartRunningAsync();
        var second = await harness.StartRunningAsync();
        harness.Statements.OnInsertInputRequest = async i =>
        {
            if (i.TaskId == first.Task.TaskId)
            {
                await insert.Task;
            }

            return true;
        };
        await harness.InsertedAsync(first.Ask());

        await harness.InsertedAsync(second.Ask());
    }

    /// <summary>Holds the named step of a delivery until <paramref name="until"/> completes.</summary>
    internal static void Block(ExecutionHarness harness, string stage, Task until)
    {
        switch (stage)
        {
            case "claim":
                harness.Provider.OnClaimDelivery = async _ =>
                {
                    await until;
                    return DeliveryClaimOutcome.Claimed;
                };
                break;
            case "answer read":
                harness.Statements.OnReadAnswer = async requestId =>
                {
                    await until;
                    return FakeTaskStatements.AnswerOf(requestId);
                };
                break;
            case "working write":
                harness.Statements.OnUpdateStatus = async _ =>
                {
                    await until;
                    return true;
                };
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(stage), stage, "Unknown step.");
        }
    }

    internal static bool Reached(ExecutionHarness harness, string stage, Asked asked) => stage switch
    {
        "claim" => harness.ClaimsOf(asked) == 1,
        "answer read" => harness.ReadsOf(asked) == 1,
        _ => harness.WorkingWrites().Count == 1,
    };
}
