using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Tests.Execution;

/// <summary>Running slots. Waiting slots in use are covered with the held waits.</summary>
public sealed class SlotTests
{
    [Fact]
    [Trait("Req", "EXE-010")]
    [Trait("Req", "EXE-011")]
    public async Task Slots_Idle_ReportsEveryDefaultSlotFree()
    {
        await using var harness = new ExecutionHarness();

        Assert.Equal(0, harness.Slots.RunningCount);
        Assert.Equal(0, harness.Slots.WaitingCount);
        Assert.Equal(50, harness.Slots.FreeRunningSlots);
        Assert.Equal(200, harness.Slots.FreeWaitingSlots);
        Assert.Equal(0, harness.Slots.AnswersWaitingForSlot);
    }

    [Fact]
    [Trait("Req", "EXE-011")]
    public async Task Slots_ConfiguredLimits_AreTheFreeCounts()
    {
        await using var harness = new ExecutionHarness(o =>
        {
            o.MaxConcurrentTasks = 3;
            o.MaxWaitingTasks = 7;
        });

        Assert.Equal(3, harness.Slots.FreeRunningSlots);
        Assert.Equal(7, harness.Slots.FreeWaitingSlots);
    }

    [Fact]
    [Trait("Req", "EXE-010")]
    public async Task RunningSlots_DefaultLimit_RunsFiftyToolsAtOnceAndNoMore()
    {
        await using var harness = new ExecutionHarness();

        for (var i = 0; i < 51; i++)
        {
            harness.Start();
        }

        await harness.WaitForAsync(() => harness.Invoker.Runs.Count >= 50, "fifty tools");
        await harness.RunForAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(50, harness.Invoker.Runs.Count);
        Assert.Equal(50, harness.Slots.RunningCount);
        Assert.Equal(0, harness.Slots.FreeRunningSlots);
    }

    [Fact]
    [Trait("Req", "EXE-010")]
    public async Task RunningSlots_MoreTasksThanSlots_NeverExceedTheLimit()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 2);
        var tasks = Enumerable.Range(0, 6).Select(_ => harness.Start()).ToList();
        var ended = new HashSet<Guid>();

        while (ended.Count < tasks.Count)
        {
            var expected = Math.Min(tasks.Count, ended.Count + 2);
            await harness.WaitForAsync(() => harness.Invoker.Runs.Count >= expected, "the next tool");
            await harness.SettleAsync();
            Assert.Equal(expected, harness.Invoker.Runs.Count);
            Assert.InRange(harness.Slots.RunningCount, 0, 2);

            var next = harness.Invoker.Runs.First(r => !ended.Contains(r.Task.TaskId));
            ended.Add(next.Task.TaskId);
            next.Return("done"u8.ToArray());
        }

        Assert.Equal(2, harness.Invoker.Peak);
        await harness.WaitForAsync(() => harness.Slots.RunningCount == 0, "every slot to be freed");
    }

    [Fact]
    [Trait("Req", "EXE-010")]
    [Trait("Req", "EXE-011")]
    public async Task Start_FreeSlot_IsTakenBeforeStartReturns()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 2);

        harness.Start();

        Assert.Equal(1, harness.Slots.RunningCount);
        Assert.Equal(1, harness.Slots.FreeRunningSlots);
    }

    [Fact]
    [Trait("Req", "EXE-011")]
    public async Task Slots_TaskWaitingForARunningSlot_IsNeitherRunningNorAHeldWait()
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);

        harness.Start();
        harness.Start();
        await harness.SettleAsync();

        Assert.Equal(1, harness.Slots.RunningCount);
        Assert.Equal(0, harness.Slots.FreeRunningSlots);
        Assert.Equal(0, harness.Slots.WaitingCount);
        Assert.Equal(200, harness.Slots.FreeWaitingSlots);
        Assert.Equal(0, harness.Slots.AnswersWaitingForSlot);
    }

    [Theory]
    [Trait("Req", "EXE-011")]
    [InlineData("completes")]
    [InlineData("throws")]
    [InlineData("cancelled")]
    [InlineData("lost")]
    public async Task Slots_ToolExits_FreesItsRunningSlot(string ending)
    {
        await using var harness = new ExecutionHarness(o => o.MaxConcurrentTasks = 1);
        if (ending == "lost")
        {
            harness.Provider.OnMove = static (_, _) => Task.FromResult(MoveOutcome.AlreadyEnded);
        }

        var run = await harness.StartRunningAsync();
        switch (ending)
        {
            case "throws":
                run.Throw(new InvalidDataException("broken"));
                break;
            case "cancelled":
                harness.Registry.Cancel(run.Task.TaskId);
                run.Throw(new OperationCanceledException(run.Token));
                break;
            default:
                run.Return("done"u8.ToArray());
                break;
        }

        await harness.EndedAsync(run.Task.TaskId);

        await harness.WaitForAsync(() => harness.Slots.RunningCount == 0, "the slot to be freed");
        Assert.Equal(1, harness.Slots.FreeRunningSlots);
    }
}
