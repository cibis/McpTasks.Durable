using McpTasks.Conformance.Harness;
using Xunit;

#pragma warning disable CS1591 // The name of a test says what it requires.
#pragma warning disable CA1707 // Behaviour_Condition_Expected.

namespace McpTasks.Conformance;

/// <summary>
/// Tests with two server pipelines over shared state, for any <c>IMcpTaskStore</c> (CNF-003). Skipped when
/// the fixture allows no second instance.
/// </summary>
/// <typeparam name="TFixture">The consumer's fixture.</typeparam>
public abstract class CrossInstanceConformanceTests<TFixture> : ConformanceTests<TFixture>
    where TFixture : McpTaskStoreFixture
{
    private const string NoSecondInstance = "The fixture allows no second instance.";

    /// <summary>Creates the test class instance for one test.</summary>
    /// <param name="fixture">The consumer's fixture.</param>
    protected CrossInstanceConformanceTests(TFixture fixture)
        : base(fixture)
    {
    }

    [Fact]
    [Trait("Req", "CNF-003")]
    [Trait("Req", "PRO-030")]
    [Trait("Req", "PRO-031")]
    [Trait("Req", "EXE-022")]
    [Trait("Req", "STO-015")]
    public async Task TaskCreatedThroughA_ReadAndAnsweredThroughB_TheAnswerReachesTheToolOnAOnce()
    {
        Assert.SkipUnless(Fixture.SupportsSecondInstance, NoSecondInstance);
        var a = (await StartAsync("a")).Connect(Caller.Alice);
        var key = NewKey();
        var created = await a.CreateTaskAsync(ConformanceTools.Ask, key);
        // Only A exists yet, so the tool runs there.
        var run = await Probe.StartedAsync(key);
        var b = (await StartAsync("b")).Connect(Caller.Alice);

        var waiting = await b.WaitForInputAsync(created.TaskId);
        var input = waiting.InputKey(key);
        Assert.Equal(created.CreatedAt, waiting.CreatedAt);
        (await b.UpdateAsync(created.TaskId, (input, "through-b"))).RequireResult();
        (await b.UpdateAsync(created.TaskId, (input, "through-b"))).RequireResult();
        (await a.UpdateAsync(created.TaskId, (input, "through-a"))).RequireResult();
        var completed = await b.WaitForStatusAsync(created.TaskId, TaskView.Completed);

        Assert.Equal("answer:through-b", completed.ResultText);
        Assert.Equal("a", run.Instance);
        Assert.Equal(["through-b"], Assert.Single(Probe.Runs(key)).Answers);
        Assert.Equal("answer:through-b", (await a.ReadAsync(created.TaskId)).ResultText);
    }

    [Fact]
    [Trait("Req", "CNF-003")]
    [Trait("Req", "PRO-040")]
    [Trait("Req", "STO-012")]
    public async Task TaskCreatedThroughA_CancelledThroughB_IsCancelledOnBoth()
    {
        Assert.SkipUnless(Fixture.SupportsSecondInstance, NoSecondInstance);
        var a = (await StartAsync("a")).Connect(Caller.Alice);
        var key = NewKey();
        var created = await a.CreateTaskAsync(ConformanceTools.Block, key);
        await Probe.StartedAsync(key);
        var b = (await StartAsync("b")).Connect(Caller.Alice);

        Assert.Equal(TaskView.Working, (await b.ReadAsync(created.TaskId)).Status);
        (await b.CancelAsync(created.TaskId)).RequireResult();

        await b.WaitForStatusAsync(created.TaskId, TaskView.Cancelled);
        await a.WaitForStatusAsync(created.TaskId, TaskView.Cancelled);
    }

    [Fact]
    [Trait("Req", "CNF-003")]
    [Trait("Req", "PRO-021")]
    [Trait("Req", "HST-030")]
    public async Task TaskCreatedThroughA_AskedForThroughBByAnotherOwner_FailsLikeAMissingTask()
    {
        Assert.SkipUnless(Fixture.SupportsSecondInstance, NoSecondInstance);
        var a = (await StartAsync("a")).Connect(Caller.Alice);
        var key = NewKey();
        var created = await a.CreateTaskAsync(ConformanceTools.Block, key);
        var run = await Probe.StartedAsync(key);
        var other = (await StartAsync("b")).Connect(Caller.Bob);

        await AssertLikeMissingAsync(other, created.TaskId, MissingTaskId());

        Assert.Equal(TaskView.Working, (await a.ReadAsync(created.TaskId)).Status);
        Assert.False(run.Cancelled, run.ToString());
    }
}
