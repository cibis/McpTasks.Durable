using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Execution;

/// <summary>A held wait older than <c>MaxInputWait</c> (EXE-023).</summary>
public sealed class InputTimeoutTests
{
    private static readonly TimeSpan _margin = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan _second = TimeSpan.FromSeconds(1);

    [Theory]
    [Trait("Req", "EXE-023")]
    [InlineData(null)]
    [InlineData(5)]
    public async Task HeldWait_JustUnderMaxInputWait_StaysHeld(int? minutes)
    {
        await using var harness = WithMaxInputWait(minutes);
        var limit = TimeSpan.FromMinutes(minutes ?? 60);
        var (run, asked) = await harness.StartHeldAsync();

        await harness.AdvanceAsync(limit - _margin);

        Assert.Empty(harness.Moves);
        Assert.False(asked.Answer.IsCompleted);
        Assert.False(run.Token.IsCancellationRequested);
        Assert.Equal(1, harness.Slots.WaitingCount);
    }

    [Theory]
    [Trait("Req", "EXE-023")]
    [Trait("Req", "EXE-025")]
    [Trait("Req", "EXE-005")]
    [InlineData(null)]
    [InlineData(5)]
    public async Task HeldWait_OlderThanMaxInputWait_FailsWithInputTimeoutAndEndsTheWaits(int? minutes)
    {
        await using var harness = WithMaxInputWait(minutes);
        var limit = TimeSpan.FromMinutes(minutes ?? 60);
        var (run, first) = await harness.StartHeldAsync();
        var second = await harness.HoldAsync(run);
        var token = run.Token;
        await harness.AdvanceAsync(limit - _margin);

        await harness.AdvanceAsync(_second);
        await harness.WaitForAsync(() => harness.Moves.Count == 1, "the timeout move");

        var move = harness.Moves[0];
        Assert.Equal(run.Task.TaskId, move.TaskId);
        Assert.Equal(TaskTerminalStatus.Failed, move.Status);
        Assert.Equal(TaskTerminalReason.InputTimeout, move.Reason);
        Assert.Equal(harness.State.InstanceId, move.OwnerInstanceId);
        Assert.Null(move.Result);
        await first.AssertNoAnswerAsync();
        await second.AssertNoAnswerAsync();
        await harness.WaitForAsync(() => token.IsCancellationRequested, "the token to be cancelled");
        await harness.WaitForAsync(() => harness.Slots.WaitingCount == 0, "the waiting slot to be freed");
        Assert.Empty(harness.Log.Of(Calls.ClaimDelivery));
    }

    [Fact]
    [Trait("Req", "EXE-023")]
    public async Task HeldWait_WallClockJumps_DoesNotTimeOut()
    {
        await using var harness = new ExecutionHarness();
        var (_, asked) = await harness.StartHeldAsync();

        harness.Time.JumpWallClock(TimeSpan.FromDays(1));
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));

        Assert.Empty(harness.Moves);
        Assert.False(asked.Answer.IsCompleted);
    }

    [Fact]
    [Trait("Req", "EXE-023")]
    public async Task HeldWait_TaskRanLongBeforeAsking_AgeStartsAtTheHeldWait()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(90));
        await harness.HoldAsync(run);

        await harness.AdvanceAsync(TimeSpan.FromMinutes(60) - _margin);
        Assert.Empty(harness.Moves);

        await harness.AdvanceAsync(_second);
        await harness.WaitForAsync(() => harness.Moves.Count == 1, "the timeout move");
    }

    [Fact]
    [Trait("Req", "EXE-023")]
    public async Task HeldWait_FurtherRequest_DoesNotRestartTheAge()
    {
        await using var harness = new ExecutionHarness();
        var (run, first) = await harness.StartHeldAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(40));
        var second = await harness.HoldAsync(run);
        await harness.AdvanceAsync(TimeSpan.FromMinutes(20) - _margin);
        Assert.Empty(harness.Moves);

        await harness.AdvanceAsync(_second);
        await harness.WaitForAsync(() => harness.Moves.Count == 1, "the timeout move");

        Assert.Equal(TaskTerminalReason.InputTimeout, harness.Moves[0].Reason);
        await first.AssertNoAnswerAsync();
        await second.AssertNoAnswerAsync();
    }

    [Fact]
    [Trait("Req", "EXE-023")]
    public async Task HeldWait_AnswersReleased_NoLongerTimesOut()
    {
        await using var harness = new ExecutionHarness();
        var (run, asked) = await harness.StartHeldAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(50));
        harness.Deliver(asked);
        await asked.AssertAnsweredAsync();
        await harness.SettleAsync();

        await harness.AdvanceAsync(TimeSpan.FromMinutes(120));

        Assert.Empty(harness.Moves);
        Assert.False(run.Token.IsCancellationRequested);
    }

    [Fact]
    [Trait("Req", "EXE-023")]
    public async Task HeldWait_NewOneAfterARelease_HasItsOwnAge()
    {
        await using var harness = new ExecutionHarness();
        var (run, first) = await harness.StartHeldAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(50));
        harness.Deliver(first);
        await first.AssertAnsweredAsync();
        await harness.SettleAsync();
        var second = await harness.HoldAsync(run);

        await harness.AdvanceAsync(TimeSpan.FromMinutes(60) - _margin);
        Assert.Empty(harness.Moves);
        Assert.False(second.Answer.IsCompleted);

        await harness.AdvanceAsync(_second);
        await harness.WaitForAsync(() => harness.Moves.Count == 1, "the timeout move");
        await second.AssertNoAnswerAsync();
    }

    [Fact]
    [Trait("Req", "EXE-023")]
    [Trait("Req", "EXE-021")]
    public async Task HeldWait_AnsweredButWaitingForASlot_StillTimesOut()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        var (held, asked, other) = await harness.StartHeldWithNoFreeSlotAsync();
        harness.Deliver(asked);
        await harness.SettleAsync();

        await harness.AdvanceAsync(TimeSpan.FromMinutes(60) + _second);

        await asked.AssertNoAnswerAsync();
        var move = Assert.Single(harness.Moves);
        Assert.Equal(held.Task.TaskId, move.TaskId);
        Assert.Equal(TaskTerminalReason.InputTimeout, move.Reason);
        await harness.WaitForAsync(() => harness.Slots.WaitingCount == 0, "the waiting slot to be freed");
        Assert.Equal(0, harness.Slots.AnswersWaitingForSlot);
        Assert.False(other.Token.IsCancellationRequested);
        await harness.ExitAsync(other);
        Assert.False(harness.Deliver(asked));
        await harness.SettleAsync();
        Assert.Equal(0, harness.ClaimsOf(asked));
    }

    [Fact]
    [Trait("Req", "EXE-023")]
    public async Task TimeoutMove_NotYetSettled_TokenNotCancelledAndTheWaitNotEnded()
    {
        await using var harness = new ExecutionHarness();
        var move = harness.NewPendingTask();
        harness.Provider.OnMove = async (_, _) =>
        {
            await move.Task;
            return MoveOutcome.Moved;
        };
        var (run, asked) = await harness.StartHeldAsync();
        var token = run.Token;

        await harness.AdvanceAsync(TimeSpan.FromMinutes(60) + _second);
        await harness.WaitForAsync(() => harness.Moves.Count == 1, "the timeout move");
        await harness.SettleAsync();

        Assert.False(token.IsCancellationRequested);
        Assert.False(asked.Answer.IsCompleted);
        Assert.Equal(1, harness.Slots.WaitingCount);

        move.SetResult();
        await asked.AssertNoAnswerAsync();
        await harness.WaitForAsync(() => token.IsCancellationRequested, "the token to be cancelled");
        await harness.WaitForAsync(() => harness.Slots.WaitingCount == 0, "the waiting slot to be freed");
    }

    [Fact]
    [Trait("Req", "EXE-023")]
    [Trait("Req", "EXE-033")]
    public async Task TimeoutMove_DatabaseUnavailable_IsRetriedBeforeTheWaitEnds()
    {
        await using var harness = new ExecutionHarness();
        var attempts = 0;
        harness.Provider.OnMove = (_, _) => Interlocked.Increment(ref attempts) == 1
            ? Task.FromException<MoveOutcome>(new FakeDbException())
            : Task.FromResult(MoveOutcome.Moved);
        var (run, asked) = await harness.StartHeldAsync();
        var token = run.Token;
        await harness.AdvanceAsync(TimeSpan.FromMinutes(60) - _margin);

        await harness.AdvanceAsync(_margin * 2);
        await harness.WaitForAsync(() => harness.Moves.Count == 1, "the first attempt");
        await harness.SettleAsync();
        Assert.False(token.IsCancellationRequested);
        Assert.False(asked.Answer.IsCompleted);

        await harness.RunUntilAsync(() => harness.Moves.Count == 2, TimeSpan.FromSeconds(10), "the retry");
        await asked.AssertNoAnswerAsync();
        await harness.WaitForAsync(() => token.IsCancellationRequested, "the token to be cancelled");
        Assert.All(harness.Moves, m => Assert.Equal(TaskTerminalReason.InputTimeout, m.Reason));
    }

    [Fact]
    [Trait("Req", "EXE-023")]
    public async Task TimeoutMove_TaskAlreadyEnded_StillCancelsTheTaskAndEndsTheWait()
    {
        await using var harness = new ExecutionHarness();
        harness.Provider.OnMove = static (_, _) => Task.FromResult(MoveOutcome.AlreadyEnded);
        var (run, asked) = await harness.StartHeldAsync();
        var token = run.Token;

        await harness.AdvanceAsync(TimeSpan.FromMinutes(60) + _second);

        await asked.AssertNoAnswerAsync();
        await harness.WaitForAsync(() => token.IsCancellationRequested, "the token to be cancelled");
        await harness.WaitForAsync(() => harness.Slots.WaitingCount == 0, "the waiting slot to be freed");
        Assert.Single(harness.Moves);
    }

    [Theory]
    [Trait("Req", "EXE-023")]
    [InlineData("returns")]
    [InlineData("throws")]
    public async Task ToolExits_AfterTheTimeoutMoveIsIssued_ItsOutcomeIsNotMoved(string ending)
    {
        await using var harness = new ExecutionHarness();
        var move = harness.NewPendingTask();
        harness.Provider.OnMove = async (_, _) =>
        {
            await move.Task;
            return MoveOutcome.Moved;
        };
        var (run, asked) = await harness.StartHeldAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(60) + _second);
        await harness.WaitForAsync(() => harness.Moves.Count == 1, "the timeout move");

        if (ending == "returns")
        {
            run.Return("done"u8.ToArray());
        }
        else
        {
            run.Throw(new InvalidDataException("broken"));
        }

        await harness.SettleAsync();
        move.SetResult();
        await harness.EndedAsync(run.Task.TaskId);
        await harness.RunForAsync(TimeSpan.FromSeconds(20), _second);

        await asked.AssertNoAnswerAsync();
        Assert.Equal(TaskTerminalReason.InputTimeout, Assert.Single(harness.Moves).Reason);
        Assert.Equal(0, harness.Slots.RunningCount);
        Assert.Equal(0, harness.Slots.WaitingCount);
    }

    [Fact]
    [Trait("Req", "EXE-023")]
    [Trait("Req", "EXE-025")]
    public async Task InputTimeout_AfterIt_NoAnswerIsReleasedAndANewRequestWritesNothing()
    {
        await using var harness = new ExecutionHarness();
        var (run, asked) = await harness.StartHeldAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(60) + _second);
        await asked.AssertNoAnswerAsync();

        Assert.False(harness.Deliver(asked));
        var late = run.Ask();

        await late.AssertNoAnswerAsync();
        await harness.SettleAsync();
        Assert.Single(harness.Statements.Inserts);
        Assert.Empty(harness.Log.Of(Calls.ClaimDelivery));
        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);
        Assert.Single(harness.Moves);
    }

    private static ExecutionHarness WithMaxInputWait(int? minutes) => new(o =>
    {
        if (minutes is { } value)
        {
            o.MaxInputWait = TimeSpan.FromMinutes(value);
        }
    });
}
