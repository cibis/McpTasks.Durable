using System.Text;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Execution;

/// <summary>One input request a test made for a running tool, and what the tool gets back.</summary>
internal sealed record Asked(Guid TaskId, Guid RequestId, byte[] Request, Task<ReadOnlyMemory<byte>?> Answer);

/// <summary>Asking for input and handing over answers, on top of <see cref="ExecutionHarness"/>.</summary>
internal static class HeldWaitHarness
{
    public const string ResumingMessage = "Answer received, resuming shortly";

    /// <summary>Asks for input as the tool would. Does not wait for anything.</summary>
    public static Asked Ask(this ToolRun run) => run.AskAs(CancellationToken.None);

    /// <summary>Asks for input with this caller's own token.</summary>
    public static Asked AskAs(this ToolRun run, CancellationToken caller)
    {
        var requestId = Guid.CreateVersion7();
        var request = Encoding.UTF8.GetBytes($"request {requestId:N}");

        // A refusal thrown by the call itself and one in the returned task look the same to a test.
        async Task<ReadOnlyMemory<byte>?> CallAsync() =>
            await run.Input.RequestAsync(requestId, request, caller);

        return new Asked(run.Task.TaskId, requestId, request, CallAsync());
    }

    /// <summary>Asks and waits until the request is stored and the executor has settled.</summary>
    public static async Task<Asked> HoldAsync(this ExecutionHarness harness, ToolRun run)
    {
        var asked = run.Ask();
        await harness.InsertedAsync(asked);
        await harness.WaitForAsync(() => harness.Slots.WaitingCount > 0, "the wait to be held");
        await harness.SettleAsync();
        Assert.False(asked.Answer.IsCompleted, "The request completed without an answer being handed over.");
        return asked;
    }

    /// <summary>Starts a task whose tool then asks for input.</summary>
    public static async Task<(ToolRun Run, Asked Asked)> StartHeldAsync(this ExecutionHarness harness)
    {
        var run = await harness.StartRunningAsync();
        return (run, await harness.HoldAsync(run));
    }

    /// <summary>
    /// With <c>MaxConcurrentTasks</c> 1: a held wait, and a second task that has taken the only slot.
    /// </summary>
    public static async Task<(ToolRun Held, Asked Asked, ToolRun Other)> StartHeldWithNoFreeSlotAsync(
        this ExecutionHarness harness)
    {
        var (held, asked) = await harness.StartHeldAsync();
        var other = await harness.StartRunningAsync();
        Assert.Equal(0, harness.Slots.FreeRunningSlots);
        return (held, asked, other);
    }

    /// <summary>Ends a tool and waits until its running slot is free again.</summary>
    public static async Task ExitAsync(this ExecutionHarness harness, ToolRun run)
    {
        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);
        await harness.WaitForAsync(() => harness.Slots.FreeRunningSlots > 0, "the slot to be freed");
    }

    public static bool Deliver(this ExecutionHarness harness, Asked asked) =>
        harness.Executor.TryDeliverAnswer(asked.TaskId, asked.RequestId);

    public static Task InsertedAsync(this ExecutionHarness harness, Asked asked) =>
        harness.WaitForAsync(
            () => harness.Statements.Inserts.Any(i => i.RequestId == asked.RequestId), "the insert");

    public static int ClaimsOf(this ExecutionHarness harness, Asked asked) =>
        harness.Log.Of(Calls.ClaimDelivery).Count(c => c.Argument<Guid>(0) == asked.RequestId);

    public static int ReadsOf(this ExecutionHarness harness, Asked asked) =>
        harness.Log.Of(Calls.ReadAnswer).Count(c => c.Argument<Guid>(0) == asked.RequestId);

    public static IReadOnlyList<StatusWrite> WorkingWrites(this ExecutionHarness harness) =>
        [.. harness.Statements.StatusWrites.Where(w => w.Status == ActiveTaskStatus.Working)];

    public static IReadOnlyList<StatusWrite> ResumingWrites(this ExecutionHarness harness) =>
        [.. harness.Statements.StatusWrites.Where(w => w.StatusMessage == ResumingMessage)];

    /// <summary>What the tool got back, once it has got it. Does not move the clock.</summary>
    public static Task<ReadOnlyMemory<byte>?> ResultAsync(this Asked asked) =>
        asked.Answer.WaitAsync(ExecutionHarness.RealLimit, TestContext.Current.CancellationToken);

    public static async Task AssertAnsweredAsync(this Asked asked)
    {
        var answer = await asked.ResultAsync();
        Assert.NotNull(answer);
        Assert.Equal(FakeTaskStatements.AnswerOf(asked.RequestId), answer.Value.ToArray());
    }

    public static async Task AssertNoAnswerAsync(this Asked asked) =>
        Assert.False((await asked.ResultAsync()).HasValue, "The tool got an answer.");
}
