using McpTasks.Conformance.Harness;
using Xunit;

#pragma warning disable CS1591 // The name of a test says what it requires.
#pragma warning disable CA1707 // Behaviour_Condition_Expected.

namespace McpTasks.Conformance;

// The McpTasks-only part of CNF-003.
public abstract partial class DurableTasksConformanceTests<TFixture>
{
    // Detection takes the lease (10 s) and a reaper tick, after a new leader's grace period.
    private static readonly TimeSpan CrashDeadline = TimeSpan.FromSeconds(60);

    // A crash test that times out explains itself: the fixture's view of the database is appended.
    private async Task<TaskView> WaitForFailedAfterCrashAsync(McpConnection connection, string taskId)
    {
        try
        {
            return await connection.WaitForStatusAsync(taskId, TaskView.Failed, CrashDeadline);
        }
        catch (Xunit.Sdk.XunitException failure)
        {
            string diagnostics;
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                diagnostics = await Fixture.DescribeStateAsync(limit.Token);
            }
            catch (Exception error) when (error is not OperationCanceledException || !TestContext.Current.CancellationToken.IsCancellationRequested)
            {
                diagnostics = "(diagnostics failed: " + error.Message + ")";
            }

            throw new Xunit.Sdk.XunitException(
                failure.Message + Environment.NewLine + "Diagnostics after the crash:" + Environment.NewLine + diagnostics,
                failure);
        }
    }

    [Fact]
    [Trait("Req", "CNF-003")]
    [Trait("Req", "PRO-040")]
    [Trait("Req", "PRO-053")]
    [Trait("Req", "CTL-021")]
    [Trait("Req", "STO-012")]
    public async Task Cancel_ThroughB_EndsTheTaskAndStopsTheToolOnA()
    {
        var a = (await StartAsync("a")).Connect(Caller.Alice);
        var key = NewKey();
        var created = await a.CreateTaskAsync(ConformanceTools.Block, key);
        var run = await Probe.StartedAsync(key);
        var b = (await StartAsync("b")).Connect(Caller.Alice);

        (await b.CancelAsync(created.TaskId)).RequireResult();
        var cancelled = await b.ReadAsync(created.TaskId);

        Assert.Equal("a", run.Instance);
        Assert.Equal(TaskView.Cancelled, cancelled.Status);
        await Eventually.TrueAsync(() => run.Cancelled && run.Exited, "the tool on A is stopped");
        Assert.Equal(TaskView.Cancelled, (await a.ReadAsync(created.TaskId)).Status);
    }

    [Fact]
    [Trait("Req", "CNF-003")]
    public async Task Task_EnqueuedOnAFullInstance_IsClaimedByTheOther()
    {
        var a = (await StartAsync("a", maxConcurrentTasks: 1)).Connect(Caller.Alice);
        var blocker = await OccupySlotAsync(a);
        var b = (await StartAsync("b")).Connect(Caller.Alice);
        var key = NewKey();

        var created = await a.CreateTaskAsync(ConformanceTools.Echo, key);
        var completed = await a.WaitForStatusAsync(created.TaskId, TaskView.Completed);

        Assert.Equal($"echo:{key}", completed.ResultText);
        Assert.Equal("a", Assert.Single(Probe.Runs(blocker)).Instance);
        Assert.Equal("b", Assert.Single(Probe.Runs(key)).Instance);
        Assert.Equal($"echo:{key}", (await b.ReadAsync(created.TaskId)).ResultText);
    }

    [Fact]
    [Trait("Req", "CNF-003")]
    [Trait("Req", "CTL-026")]
    public async Task ManyTasks_ClaimedByTwoInstances_EachRunsOnce()
    {
        const int slots = 5;
        var a = (await StartAsync("a", maxConcurrentTasks: slots)).Connect(Caller.Alice);
        var b = (await StartAsync("b", maxConcurrentTasks: slots)).Connect(Caller.Alice);
        var gate = NewKey();

        // Tasks that share a gate keep every slot of both instances taken, so that both claim.
        var held = await Task.WhenAll(Enumerable.Range(0, 4 * slots)
            .Select(number => (number % 2 == 0 ? a : b).CreateTaskAsync(ConformanceTools.Block, gate)));
        await Eventually.TrueAsync(() => Probe.Runs(gate).Count >= 2 * slots, "every slot of both instances is taken");
        var keys = Enumerable.Range(0, 40).Select(_ => NewKey()).ToArray();
        var quick = await Task.WhenAll(keys
            .Select((key, number) => (number % 2 == 0 ? a : b).CreateTaskAsync(ConformanceTools.Echo, key)));
        Probe.Release(gate);
        foreach (var task in held.Concat(quick))
        {
            await a.WaitForStatusAsync(task.TaskId, TaskView.Completed);
        }

        Assert.Equal(held.Length + quick.Length, held.Concat(quick).Select(task => task.TaskId).Distinct().Count());
        Assert.Equal(held.Length, Probe.Runs(gate).Count);
        Assert.Equal(["a", "b"], Probe.Runs(gate).Select(run => run.Instance).Distinct().Order());
        Assert.All(keys, key => Assert.Single(Probe.Runs(key)));
    }

    [Fact]
    [Trait("Req", "CNF-003")]
    [Trait("Req", "CNF-004")]
    [Trait("Req", "CNF-007")]
    [Trait("Req", "CTL-032")]
    [Trait("Req", "CTL-033")]
    [Trait("Req", "PRO-026")]
    [Trait("Req", "STO-051")]
    public async Task Crash_OfTheOwner_FailsItsRunningTaskAsInstanceDead()
    {
        var serverA = await StartAsync("a");
        var a = serverA.Connect(Caller.Alice);
        var key = NewKey();
        var created = await a.CreateTaskAsync(ConformanceTools.Block, key);
        var run = await Probe.StartedAsync(key);
        var b = (await StartAsync("b")).Connect(Caller.Alice);

        await Fixture.CrashAsync(serverA.Instance, TestContext.Current.CancellationToken);
        var failed = await WaitForFailedAfterCrashAsync(b, created.TaskId);

        Assert.Equal("a", run.Instance);
        Assert.Null(failed.Result);
        AssertBuiltError(failed, "instance_dead");
        Assert.Equal("The instance running the task stopped responding.", failed.StatusMessage);
        // No second run: a task never goes back to the queue.
        Assert.Single(Probe.Runs(key));
    }

    [Fact]
    [Trait("Req", "CNF-003")]
    [Trait("Req", "PRO-042")]
    [Trait("Req", "STO-011")]
    [Trait("Req", "STO-012")]
    public async Task Cancel_AfterTheOwnerCrashedAndBeforeItIsReaped_EndsCancelled()
    {
        var serverA = await StartAsync("a");
        var a = serverA.Connect(Caller.Alice);
        var cancelledKey = NewKey();
        var orphanKey = NewKey();
        var toCancel = await a.CreateTaskAsync(ConformanceTools.Block, cancelledKey);
        var orphan = await a.CreateTaskAsync(ConformanceTools.Block, orphanKey);
        await Probe.StartedAsync(cancelledKey);
        await Probe.StartedAsync(orphanKey);
        var b = (await StartAsync("b")).Connect(Caller.Alice);

        // The owner's lease outlives this call by several seconds, so it is not reaped yet.
        await Fixture.CrashAsync(serverA.Instance, TestContext.Current.CancellationToken);
        (await b.CancelAsync(toCancel.TaskId)).RequireResult();
        var cancelled = await b.ReadAsync(toCancel.TaskId);
        // The reaper has run once the other task of the crashed instance has failed.
        await WaitForFailedAfterCrashAsync(b, orphan.TaskId);

        Assert.Equal(TaskView.Cancelled, cancelled.Status);
        Assert.Equal(TaskView.Cancelled, (await b.ReadAsync(toCancel.TaskId)).Status);
    }
}
