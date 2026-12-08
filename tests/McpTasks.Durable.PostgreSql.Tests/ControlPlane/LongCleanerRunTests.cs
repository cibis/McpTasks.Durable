using System.Diagnostics;

namespace McpTasks.Durable.PostgreSql.Tests.ControlPlane;

/// <summary>A cleaner run longer than the reaper's interval. The deletes are slowed by a trigger.</summary>
public sealed class LongCleanerRunTests(PostgreSqlServer server) : IClassFixture<PostgreSqlServer>
{
    [Fact]
    [Trait("Req", "CTL-036")]
    public async Task Cleaner_LongRun_HoldsTheReaperBackByNoMoreThanABatch()
    {
        await using var db = await CreateAsync(server);
        await db.InsertFinishedAsync(-60, 1_000);
        await db.RecordCleanerBatchesAsync(delaySeconds: 0.5);
        var task = await db.EnqueueAsync();
        await using var plane = new RunningControlPlane(
            db.Database.App, options => options.CleanerBatchSize = 10);
        await plane.StartActiveAsync();
        // The cleaner is well into a run that would take 50 s, past the reaper's reconnect grace.
        await EventuallyAsync(async () => (await db.CleanerBatchesAsync()).Count >= 4, "four batches");

        await db.SetTimeAsync("active_tasks", "expires_at", -1, $"task_id = '{task}'");
        var clock = Stopwatch.StartNew();

        await EventuallyAsync(
            async () => await db.CountAsync("finished_tasks", $"task_id = '{task}'") == 1, "the reaper");
        // A reaper interval of 500 ms +- 20 %, one batch of 0.5 s and the time of the statements: about
        // 1.1 s, with the rest of the 4 s for slow statements on a loaded server.
        var report = TimingReport.Write(
            nameof(Cleaner_LongRun_HoldsTheReaperBackByNoMoreThanABatch),
            ("elapsed_ms", TimingReport.Ms(clock.Elapsed)),
            ("bounds", TimingReport.Bounds(0, 4)));
        Assert.True(clock.Elapsed <= TimeSpan.FromSeconds(4), report);
        var before = (await db.CleanerBatchesAsync()).Count;
        await EventuallyAsync(
            async () => (await db.CleanerBatchesAsync()).Count > before, "another batch of the run");
        Assert.True(await db.CountAsync("finished_tasks") > 500);
    }
}
