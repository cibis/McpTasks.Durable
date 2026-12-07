using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Execution;

/// <summary>
/// How a held wait ends without an answer (EXE-025). The fake tool never observes its token: it runs
/// until the test ends it.
/// </summary>
public sealed class WaitEndTests
{
    [Theory]
    [Trait("Req", "EXE-025")]
    [InlineData("cancel")]
    [InlineData("cancel all")]
    [InlineData("drain")]
    [InlineData("insert matches no row")]
    [InlineData("status write matches no row")]
    [InlineData("tool returns")]
    [InlineData("tool throws")]
    public async Task HeldWait_Ends_EveryPendingRequestGetsNoAnswerAndTheSlotIsFreed(string ending)
    {
        await using var harness = new ExecutionHarness();
        var (run, first) = await harness.StartHeldAsync();
        var second = await harness.HoldAsync(run);
        var pending = new List<Asked> { first, second };

        switch (ending)
        {
            case "cancel":
                harness.Registry.Cancel(run.Task.TaskId);
                break;
            case "cancel all":
                harness.Registry.CancelAll();
                break;
            case "drain":
                await harness.DrainAsync(TestContext.Current.CancellationToken)
                    .WaitAsync(ExecutionHarness.RealLimit, TestContext.Current.CancellationToken);
                break;
            case "insert matches no row":
                harness.Statements.OnInsertInputRequest = static _ => Task.FromResult(false);
                pending.Add(run.Ask());
                break;
            case "status write matches no row":
                harness.Statements.OnUpdateStatus = static _ => Task.FromResult(false);
                run.Status.Report("still here");
                await harness.RunUntilAsync(
                    () => run.Token.IsCancellationRequested, TimeSpan.FromSeconds(30), "the status write");
                break;
            case "tool returns":
                run.Return("done"u8.ToArray());
                break;
            default:
                run.Throw(new InvalidDataException("broken"));
                break;
        }

        foreach (var asked in pending)
        {
            await asked.AssertNoAnswerAsync();
        }

        await harness.WaitForAsync(() => harness.Slots.WaitingCount == 0, "the waiting slot to be freed");
        Assert.Equal(200, harness.Slots.FreeWaitingSlots);
        Assert.Equal(0, harness.Slots.AnswersWaitingForSlot);
        Assert.False(harness.Deliver(first));
        Assert.False(harness.Deliver(second));
        await harness.SettleAsync();
        Assert.Empty(harness.Log.Of(Calls.ClaimDelivery));
    }

    [Theory]
    [Trait("Req", "EXE-025")]
    [InlineData("cancel")]
    [InlineData("tool returns")]
    public async Task AnswerWaitingForASlot_TheWaitEnds_IsNotReleasedAndNoLongerCounts(string ending)
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var (held, asked, other) = await harness.StartHeldWithNoFreeSlotAsync();
        harness.Deliver(asked);
        await harness.SettleAsync();

        if (ending == "cancel")
        {
            harness.Registry.Cancel(held.Task.TaskId);
        }
        else
        {
            held.Return("done"u8.ToArray());
        }

        await asked.AssertNoAnswerAsync();
        await harness.WaitForAsync(() => harness.Slots.WaitingCount == 0, "the waiting slot to be freed");
        Assert.Equal(0, harness.Slots.AnswersWaitingForSlot);
        Assert.Equal(1, harness.Slots.RunningCount);
        await harness.ExitAsync(other);
        Assert.False(harness.Deliver(asked));
        await harness.SettleAsync();
        Assert.Equal(0, harness.ClaimsOf(asked));
        Assert.Equal(0, harness.Slots.RunningCount);
    }

    [Theory]
    [Trait("Req", "EXE-025")]
    [Trait("Req", "EXE-010")]
    [InlineData("claim", "cancel")]
    [InlineData("claim", "tool returns")]
    [InlineData("answer read", "cancel")]
    [InlineData("answer read", "tool returns")]
    [InlineData("working write", "cancel")]
    [InlineData("working write", "tool returns")]
    public async Task Delivery_TheWaitEndsMeanwhile_ReleasesNoAnswerAndLeaksNoSlot(string stage, string ending)
    {
        await using var harness = new ExecutionHarness();
        var (run, asked) = await harness.StartHeldAsync();
        var pending = harness.NewPendingTask();
        SeveralRequestsTests.Block(harness, stage, pending.Task);
        harness.Deliver(asked);
        await harness.WaitForAsync(
            () => SeveralRequestsTests.Reached(harness, stage, asked), $"the {stage}");

        if (ending == "cancel")
        {
            harness.Registry.Cancel(run.Task.TaskId);
        }
        else
        {
            run.Return("done"u8.ToArray());
        }

        await harness.SettleAsync();
        pending.SetResult();

        await asked.AssertNoAnswerAsync();
        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);
        await harness.WaitForAsync(
            () => harness.Slots is { RunningCount: 0, WaitingCount: 0 }, "every slot to be freed");
        Assert.Equal(50, harness.Slots.FreeRunningSlots);
        Assert.Equal(200, harness.Slots.FreeWaitingSlots);
    }

    [Theory]
    [Trait("Req", "EXE-025")]
    [InlineData("cancel", true)]
    [InlineData("cancel", false)]
    [InlineData("tool returns", true)]
    [InlineData("tool returns", false)]
    public async Task Insert_TheTaskEndsWhileItIsInFlight_GivesNoAnswerAndHoldsNoSlot(string ending, bool matched)
    {
        await using var harness = new ExecutionHarness();
        var insert = harness.NewPendingTask();
        harness.Statements.OnInsertInputRequest = async _ =>
        {
            await insert.Task;
            return matched;
        };
        var run = await harness.StartRunningAsync();
        var asked = run.Ask();
        await harness.InsertedAsync(asked);

        if (ending == "cancel")
        {
            harness.Registry.Cancel(run.Task.TaskId);
        }
        else
        {
            run.Return("done"u8.ToArray());
        }

        await harness.SettleAsync();
        insert.SetResult();

        await asked.AssertNoAnswerAsync();
        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);
        await harness.WaitForAsync(
            () => harness.Slots is { RunningCount: 0, WaitingCount: 0 }, "every slot to be freed");
        Assert.Equal(50, harness.Slots.FreeRunningSlots);
        Assert.Equal(200, harness.Slots.FreeWaitingSlots);
    }

    [Theory]
    [Trait("Req", "EXE-025")]
    [InlineData("cancel")]
    [InlineData("cancel all")]
    [InlineData("tool returns")]
    [InlineData("tool throws")]
    public async Task InputAsked_AfterTheTaskEnded_GetsNoAnswerWithoutAWrite(string ending)
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        switch (ending)
        {
            case "cancel":
                harness.Registry.Cancel(run.Task.TaskId);
                break;
            case "cancel all":
                harness.Registry.CancelAll();
                break;
            case "tool returns":
                run.Return("done"u8.ToArray());
                await harness.EndedAsync(run.Task.TaskId);
                break;
            default:
                run.Throw(new InvalidDataException("broken"));
                await harness.EndedAsync(run.Task.TaskId);
                break;
        }

        var asked = run.Ask();

        await asked.AssertNoAnswerAsync();
        await harness.SettleAsync();
        Assert.Empty(harness.Statements.Inserts);
        Assert.Empty(harness.Statements.StatusWrites);
        Assert.Equal(0, harness.Slots.WaitingCount);
    }

    [Fact]
    [Trait("Req", "EXE-025")]
    [Trait("Req", "EXE-026")]
    public async Task InputAsked_CancelledTaskWithNoWaitingSlotFree_GetsNoAnswerRatherThanARefusal()
    {
        await using var harness = new ExecutionHarness(o => o.MaxWaitingTasks = 1);
        await harness.StartHeldAsync();
        var run = await harness.StartRunningAsync();
        harness.Registry.Cancel(run.Task.TaskId);

        var asked = run.Ask();

        await asked.AssertNoAnswerAsync();
        Assert.Single(harness.Statements.Inserts);
    }

    [Fact]
    [Trait("Req", "EXE-025")]
    [Trait("Req", "EXE-031")]
    public async Task ToolReturns_WithARequestPending_ItsResultIsMoved()
    {
        await using var harness = new ExecutionHarness();
        var (run, asked) = await harness.StartHeldAsync();

        run.Return("done"u8.ToArray());
        var move = await harness.MoveOfAsync(run.Task.TaskId);

        await asked.AssertNoAnswerAsync();
        Assert.Equal(TaskTerminalStatus.Completed, move.Status);
        Assert.Equal("done"u8.ToArray(), move.Result!.Value.ToArray());
        Assert.Equal(0, harness.Slots.RunningCount);
        Assert.Equal(0, harness.Slots.WaitingCount);
    }

    [Fact]
    [Trait("Req", "EXE-025")]
    [Trait("Req", "EXE-034")]
    public async Task Drain_HeldWait_IsMovedAsDrainedAndGivesNoAnswer()
    {
        await using var harness = new ExecutionHarness();
        var (run, asked) = await harness.StartHeldAsync();

        await harness.DrainAsync(TestContext.Current.CancellationToken)
            .WaitAsync(ExecutionHarness.RealLimit, TestContext.Current.CancellationToken);

        await asked.AssertNoAnswerAsync();
        Assert.True(run.Token.IsCancellationRequested);
        var move = Assert.Single(harness.Moves);
        Assert.Equal(TaskTerminalStatus.Failed, move.Status);
        Assert.Equal(TaskTerminalReason.Drained, move.Reason);
        Assert.Equal(harness.State.InstanceId, move.OwnerInstanceId);
    }

    [Fact]
    [Trait("Req", "EXE-025")]
    public async Task HeldWait_OneTaskCancelled_OtherWaitsStayHeld()
    {
        await using var harness = new ExecutionHarness();
        var (cancelled, first) = await harness.StartHeldAsync();
        var (kept, second) = await harness.StartHeldAsync();

        harness.Registry.Cancel(cancelled.Task.TaskId);

        await first.AssertNoAnswerAsync();
        await harness.SettleAsync();
        Assert.False(second.Answer.IsCompleted);
        Assert.False(kept.Token.IsCancellationRequested);
        Assert.Equal(1, harness.Slots.WaitingCount);
    }
}
