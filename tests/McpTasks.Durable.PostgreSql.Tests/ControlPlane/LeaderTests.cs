// Compiled into both provider test projects.
using McpTasks.Durable.Hosting.Contracts;

#if SQLSERVER_TESTS
namespace McpTasks.Durable.SqlServer.Tests.ControlPlane;
#else
namespace McpTasks.Durable.PostgreSql.Tests.ControlPlane;
#endif

/// <summary>The leader duties of a running instance: leader check, reaper and cleaner.</summary>
public sealed class LeaderTests(TestServer server) : IServerTests
{
    private static readonly Guid Lowest = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Highest = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "CTL-030")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LeaderDuties_WithALowerLiveRow_RunOnlyOnceItNoLongerCounts(bool drained)
    {
        await using var db = await CreateAsync(server);
        await db.RegisterAsync(Lowest);
        await db.InsertFinishedAsync(-60);
        var task = await db.EnqueueAsync();
        await db.SetTimeAsync("active_tasks", "expires_at", -1);
        await using var plane = new RunningControlPlane(db.Database.App);
        await plane.StartActiveAsync();

        // Several reaper and cleaner intervals, past the reconnect grace.
        await Task.Delay(TimeSpan.FromSeconds(3), Token);
        Assert.False(plane.State.IsLeader);
        Assert.Equal((1L, 1L), (await db.CountAsync("active_tasks"), await db.CountAsync("finished_tasks")));

        if (drained)
        {
            await db.EndInstanceAsync(Lowest, "drained");
        }
        else
        {
            await db.SetTimeAsync("instances", "lease_expires_at", -1, $"instance_id = '{Lowest}'");
        }

        await UntilAsync(() => plane.State.IsLeader, "the leadership");
        // Only the expired task is left, moved by the reaper; the due row is gone.
        await EventuallyAsync(
            async () => await db.CountAsync("finished_tasks") == 1
                && await db.CountAsync("finished_tasks", $"task_id = '{task}'") == 1,
            "the reaper and the cleaner");
        Assert.Equal(0, await db.CountAsync("active_tasks"));
    }

    [Fact]
    [Trait("Req", "CTL-030")]
    public async Task Leader_OfTwoInstances_IsTheOneWithTheLowestId()
    {
        await using var db = await CreateAsync(server);
        await using var first = new RunningControlPlane(db.Database.App);
        await using var second = new RunningControlPlane(db.Database.App);
        await first.StartActiveAsync();
        await second.StartActiveAsync();
        // The first row in the database's order for the column (STO-045).
        var lowest = Guid.Parse((await db.Admin.RowsAsync(
            "SELECT instance_id FROM mcptasks.instances ORDER BY instance_id"))[0]);
        var (low, high) = first.State.InstanceId == lowest ? (first, second) : (second, first);

        await UntilAsync(() => low.State.IsLeader && !high.State.IsLeader, "one leader");
        await Task.Delay(TimeSpan.FromSeconds(1), Token);

        Assert.Equal((true, false), (low.State.IsLeader, high.State.IsLeader));
    }

    [Fact]
    [Trait("Req", "CTL-030")]
    public async Task LeaderCheck_WithTheInstanceRowsLocked_TakesNoLockAndTheCleanerRuns()
    {
        await using var db = await CreateAsync(server);
        await using var plane = new RunningControlPlane(db.Database.App);
        await plane.StartActiveAsync();
        await UntilAsync(() => plane.State.IsLeader, "the leadership");
        await using var holding = await db.BeginAsync();
        await holding.LockRowsAsync("instances");

        await db.InsertFinishedAsync(-60);

        await EventuallyAsync(async () => await db.CountAsync("finished_tasks") == 0, "the cleaner");
    }

    [Fact]
    [Trait("Req", "CTL-034")]
    [Trait("Req", "STO-034")]
    public async Task Reaper_TasksPastTheirTtlInEveryState_AreFailedAsTtlInBatches()
    {
        await using var db = await CreateAsync(server);
        var owner = await db.RegisterAsync(Highest);
        var working = await db.ClaimNewAsync(owner);
        var waiting = await db.ClaimNewAsync(owner);
        Assert.True(await db.AskAsync(waiting, owner, Guid.NewGuid()));
        var queued = await db.EnqueueAsync();
        await db.CopyTaskAsync(queued, 1_200);
        await db.SetTimeAsync("active_tasks", "expires_at", -1);
        var live = await db.EnqueueAsync();
        await db.RecordMoveTransactionsAsync();
        await using var plane = new RunningControlPlane(db.Database.App);

        await plane.StartActiveAsync();

        await EventuallyAsync(async () => await db.CountAsync("finished_tasks") == 1_203, "the moves");
        Assert.Equal(
            ["failed|ttl|1203"],
            await db.Admin.RowsAsync(
                "SELECT status, terminal_reason, count(*) FROM mcptasks.finished_tasks " +
                "GROUP BY status, terminal_reason"));
        Assert.Equal(2, await db.CountAsync("finished_tasks", $"task_id IN ('{working}', '{waiting}')"));
        // The rows one statement moved carry its transaction.
        Assert.InRange(await db.LargestMoveTransactionAsync(), 1, 500);
        Assert.Equal(
            [$"{live}"], await db.Admin.RowsAsync("SELECT task_id FROM mcptasks.active_tasks"));
    }

    [Fact]
    [Trait("Req", "CTL-035")]
    public async Task Reaper_DeadInstanceRows_AreDeletedOnceTheyHaveNoClaimedTasks()
    {
        await using var db = await CreateAsync(server);
        var live = await db.RegisterAsync(Highest);
        var owning = await db.RegisterAsync();
        var task = await db.ClaimNewAsync(owning);
        var empty = await db.RegisterAsync();
        await db.EndInstanceAsync(owning, "drained");
        await db.EndInstanceAsync(empty, "drained");
        // A locked task is skipped by the sweep, so its owner keeps a claimed task.
        await using var holding = await db.BeginAsync();
        await holding.LockRowsAsync("active_tasks");
        await using var plane = new RunningControlPlane(db.Database.App);

        await plane.StartActiveAsync();

        await EventuallyAsync(
            async () => await db.CountAsync("instances", $"instance_id = '{empty}'") == 0,
            "the delete of the empty row");
        Assert.Equal(
            Ids(live, owning, plane.State.InstanceId),
            Ids(await InstancesAsync(db)));

        await holding.RollbackAsync();

        await EventuallyAsync(
            async () => await db.CountAsync("instances", $"instance_id = '{owning}'") == 0,
            "the delete of the owner's row");
        Assert.Equal(Ids(live, plane.State.InstanceId), Ids(await InstancesAsync(db)));
        Assert.Equal(
            [$"{task}|failed|drained"],
            await db.Admin.RowsAsync("SELECT task_id, status, terminal_reason FROM mcptasks.finished_tasks"));
    }

    [Theory]
    [Trait("Req", "CTL-036")]
    [Trait("Req", "STO-034")]
    [InlineData(5_000, 2_500, new[] { 1_000, 1_000, 500 })]
    [InlineData(100, 250, new[] { 100, 100, 50 })]
    public async Task Cleaner_Run_DeletesEveryDueRowInBatchesAndALaterRunTakesNewOnes(
        int configuredBatch, int due, int[] batches)
    {
        await using var db = await CreateAsync(server);
        await db.InsertFinishedAsync(-60, due);
        await db.InsertFinishedAsync(3600, 2);
        await db.RecordCleanerBatchesAsync();
        await using var plane = new RunningControlPlane(db.Database.App, options =>
        {
            options.CleanerInterval = TimeSpan.FromSeconds(5);
            options.CleanerBatchSize = configuredBatch;
            WithoutReaper(options);
        });

        await plane.StartActiveAsync();

        await EventuallyAsync(async () => await db.CountAsync("finished_tasks") == 2, "the cleaner");
        var recorded = await db.CleanerBatchesAsync();
        Assert.Equal(batches, recorded.Select(batch => batch.Size));
        // One run: less than the 5 s interval from the first batch to the last, with room for slow statements.
        var run = recorded[^1].At - recorded[0].At;
        var report = TimingReport.Write(
            nameof(Cleaner_Run_DeletesEveryDueRowInBatchesAndALaterRunTakesNewOnes),
            ("batch", configuredBatch.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("run_ms", TimingReport.Ms(run)),
            ("bounds", TimingReport.Bounds(0, 4)));
        Assert.True(run >= TimeSpan.Zero && run <= TimeSpan.FromSeconds(4), report);

        await db.InsertFinishedAsync(-60, 3);

        await EventuallyAsync(async () => await db.CountAsync("finished_tasks") == 2, "the next run");
    }

    [Fact]
    [Trait("Req", "CTL-036")]
    public async Task Cleaner_Run_StopsAtItsTimeBudgetAndTheNextRunGoesOn()
    {
        await using var db = await CreateAsync(server);
        await db.InsertFinishedAsync(-60, 300);
        await db.RecordCleanerBatchesAsync(delaySeconds: 0.4);
        await using var plane = new RunningControlPlane(db.Database.App, options =>
        {
            options.CleanerInterval = TimeSpan.FromSeconds(10);
            options.CleanerBatchSize = 10;
            options.CleanerTimeBudget = TimeSpan.FromSeconds(3);
            WithoutReaper(options);
        });

        await plane.StartActiveAsync();

        // A batch more than 3 s after the one before it begins another run.
        static int FirstRunLength(IReadOnlyList<(DateTime At, int Size)> recorded)
        {
            for (var i = 1; i < recorded.Count; i++)
            {
                if (recorded[i].At - recorded[i - 1].At > TimeSpan.FromSeconds(3))
                {
                    return i;
                }
            }

            return 0;
        }

        await EventuallyAsync(
            async () => FirstRunLength(await db.CleanerBatchesAsync()) > 0, "a second run");

        var recorded = await db.CleanerBatchesAsync();
        var length = FirstRunLength(recorded);
        // The budget is measured by the host, the 0.4 s delay of a batch by the server's timer, so the
        // upper side depends on the server's timer speed. The table holds 300 rows in batches of 10: 30
        // batches would mean the budget was ignored (the second run found above shows it was not). At
        // least 2: one batch uses up the budget only if it takes 2.6 s longer than its delay.
        Assert.InRange(length, 2, 29);
        Assert.True(await db.CountAsync("finished_tasks") > 0);
    }

    // The batch recorder of the cleaner tests makes every move fail on SQL Server (see
    // RecordCleanerBatchesAsync), and a failed reaper step cuts a cleaner run short. The reaper is not
    // under test there, so it never gets past its reconnect grace.
    private static void WithoutReaper(DurableTasksOptions options) =>
        options.ReaperReconnectGrace = TimeSpan.FromHours(1);

    private static async Task<Guid[]> InstancesAsync(ProviderDatabase db) =>
        [.. (await db.Admin.RowsAsync("SELECT instance_id FROM mcptasks.instances")).Select(Guid.Parse)];

    private static IEnumerable<Guid> Ids(params Guid[] ids) => ids.Order();
}
