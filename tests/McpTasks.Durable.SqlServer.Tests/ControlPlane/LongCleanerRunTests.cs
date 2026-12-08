using System.Diagnostics;

namespace McpTasks.Durable.SqlServer.Tests.ControlPlane;

/// <summary>
/// A cleaner run longer than the reaper's interval. A trigger cannot slow the deletes here (the move
/// could not write the table), so the run is long because the backlog is large and the batch small.
/// </summary>
public sealed class LongCleanerRunTests(SqlServerServer server) : IServerTests
{
    [Fact]
    [Trait("Req", "CTL-036")]
    public async Task Cleaner_LongRun_HoldsTheReaperBackByNoMoreThanABatch()
    {
        const int Due = 300_000;
        await using var db = await CreateAsync(server);
        await db.InsertFinishedAsync(-60, Due);
        var task = await db.EnqueueAsync();
        await using var plane = new RunningControlPlane(db.Database.App, options =>
        {
            options.CleanerBatchSize = 10;
            options.CleanerTimeBudget = TimeSpan.FromMinutes(5);
            // One run takes the whole test; nothing else starts one.
            options.CleanerInterval = TimeSpan.FromMinutes(1);
        });
        await plane.StartActiveAsync();
        // The cleaner is well into its run.
        await EventuallyAsync(
            async () => await db.CountAsync("finished_tasks") <= Due - 200, "twenty batches");

        await db.SetTimeAsync("active_tasks", "expires_at", -1, $"task_id = '{task}'");
        var clock = Stopwatch.StartNew();

        await EventuallyAsync(
            async () => await db.CountAsync("finished_tasks", $"task_id = '{task}'") == 1, "the reaper");
        // A reaper interval of 500 ms +- 20 %, one batch and the time of the statements: about 1 s, with
        // the rest of the 4 s for slow statements on a loaded server.
        var report = TimingReport.Write(
            nameof(Cleaner_LongRun_HoldsTheReaperBackByNoMoreThanABatch),
            ("elapsed_ms", TimingReport.Ms(clock.Elapsed)),
            ("bounds", TimingReport.Bounds(0, 4)));
        Assert.True(clock.Elapsed <= TimeSpan.FromSeconds(4), report);
        var left = await db.CountAsync("finished_tasks");
        await EventuallyAsync(
            async () => await db.CountAsync("finished_tasks") < left, "another batch of the run");
        Assert.True(await db.CountAsync("finished_tasks") > 1);
    }
}
