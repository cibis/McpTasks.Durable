// Compiled into both provider test projects.
using System.Data.Common;
using McpTasks.Durable.Storage.Contracts;

#if SQLSERVER_TESTS
namespace McpTasks.Durable.SqlServer.Tests.Provider;
#else
namespace McpTasks.Durable.PostgreSql.Tests.Provider;
#endif

/// <summary>The shared control statements and the admission statistics.</summary>
public sealed class ControlStatementTests(TestServer server) : IServerTests
{
    // They differ in the last group only, which both databases order the same way.
    private static readonly Guid Lowest = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Middle = Guid.Parse("00000000-0000-0000-0000-7f0000000000");
    private static readonly Guid Highest = Guid.Parse("00000000-0000-0000-0000-ff0000000000");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "STO-040")]
    [InlineData("pod=a,region=b")]
    [InlineData(null)]
    public async Task Register_NewInstance_InsertsAnActiveRowWithItsLease(string? labels)
    {
        await using var db = await CreateAsync(server);
        var instance = StorageIds.NewInstanceId();
        using var connection = db.Provider.OpenHeartbeatConnection();

        db.Control.Register(connection, instance, TimeSpan.FromSeconds(300), labels);

        Assert.Equal(
            [$"{instance}|active||0|{labels}"],
            await db.Admin.RowsAsync(
                "SELECT instance_id, state, dead_reason, claims_15m, labels FROM mcptasks.instances"));
        var leaseOffset = await db.SecondsFromNowAsync("instances", "lease_expires_at");
        Assert.True(leaseOffset is >= 290 and <= 305, $"lease_expires_at is {leaseOffset} s from now, expected 290 .. 305");
    }

    [Fact]
    [Trait("Req", "STO-040")]
    public async Task Register_FailingBeforeItsCommit_ThrowsAndLeavesNoRow()
    {
        await using var db = await CreateAsync(server);
        // The lease is set by operation 5, an update: make that step fail.
        await db.RefuseInstanceUpdatesAsync();
        using var connection = db.Provider.OpenHeartbeatConnection();

        Assert.ThrowsAny<DbException>(
            () => db.Control.Register(connection, StorageIds.NewInstanceId(), Lease, null));

        Assert.Equal(0, await db.CountAsync("instances"));
    }

    [Fact]
    [Trait("Req", "STO-041")]
    public async Task MarkDead_OfAnActiveInstance_SetsTheReason()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        using var connection = db.Provider.OpenHeartbeatConnection();

        db.Control.MarkDead(connection, instance, InstanceDeadReason.Fenced);

        Assert.Equal(
            ["dead|fenced"], await db.Admin.RowsAsync("SELECT state, dead_reason FROM mcptasks.instances"));
    }

    [Fact]
    [Trait("Req", "STO-041")]
    public async Task MarkDead_OfADeadOrMissingInstance_ChangesNothing()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        using var connection = db.Provider.OpenHeartbeatConnection();
        db.Control.MarkDead(connection, instance, InstanceDeadReason.Expired);

        db.Control.MarkDead(connection, instance, InstanceDeadReason.Drained);
        db.Control.MarkDead(connection, StorageIds.NewInstanceId(), InstanceDeadReason.Drained);

        Assert.Equal(
            ["dead|expired"], await db.Admin.RowsAsync("SELECT state, dead_reason FROM mcptasks.instances"));
    }

    [Fact]
    [Trait("Req", "STO-043")]
    public async Task SynchronousControlCalls_OnADedicatedThread_RegisterBeatAndMarkDead()
    {
        await using var db = await CreateAsync(server);
        var instance = StorageIds.NewInstanceId();
        var beats = 0;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var connection = db.Provider.OpenHeartbeatConnection();
                db.Control.Register(connection, instance, Lease, null);
                beats = db.Provider.Heartbeat(connection, null, instance, Lease, 1);
                db.Control.MarkDead(connection, instance, InstanceDeadReason.Drained);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });

        thread.Start();

        Assert.True(thread.Join(TimeSpan.FromSeconds(20)));
        Assert.Null(failure);
        Assert.Equal(1, beats);
        Assert.Equal(
            ["dead|drained"], await db.Admin.RowsAsync("SELECT state, dead_reason FROM mcptasks.instances"));
    }

    [Fact]
    [Trait("Req", "STO-045")]
    [Trait("Req", "STO-016")]
    public async Task IsLeader_AmongActiveUnexpiredRows_IsTrueOnlyForTheLowestId()
    {
        await using var db = await CreateAsync(server);
        await db.RegisterAsync(Lowest);
        await db.RegisterAsync(Middle);
        await db.RegisterAsync(Highest);

        Assert.Equal((true, false, false), (
            await IsLeaderAsync(db, Lowest),
            await IsLeaderAsync(db, Middle),
            await IsLeaderAsync(db, Highest)));

        await db.SetTimeAsync("instances", "lease_expires_at", -1, $"instance_id = '{Lowest}'");
        Assert.Equal((false, true), (await IsLeaderAsync(db, Lowest), await IsLeaderAsync(db, Middle)));

        await db.EndInstanceAsync(Middle, "drained");
        Assert.Equal((false, true), (await IsLeaderAsync(db, Middle), await IsLeaderAsync(db, Highest)));
    }

    [Fact]
    [Trait("Req", "STO-045")]
    public async Task IsLeader_WithoutRowsOrWithoutItsOwnRow_IsFalse()
    {
        await using var db = await CreateAsync(server);
        Assert.False(await IsLeaderAsync(db, Lowest));

        await db.RegisterAsync(Middle);

        Assert.False(await IsLeaderAsync(db, Lowest));
        Assert.False(await IsLeaderAsync(db, Highest));
    }

    [Fact]
    [Trait("Req", "STO-045")]
    public async Task IsLeader_OnAReadOnlySessionWithTheRowsLocked_AnswersWithoutLockingOrWriting()
    {
        await using var db = await CreateAsync(server);
        await db.RegisterAsync(Lowest);
        await using var holding = await db.BeginAsync();
        await holding.LockRowsAsync("instances");
        await using var connection = await db.OpenReadOnlyLeaderAsync();

        Assert.True(await db.Control.IsLeaderAsync(connection, Lowest, Token));
    }

    [Fact]
    [Trait("Req", "STO-042")]
    [Trait("Req", "STO-016")]
    public async Task Cleaner_WithABatch_DeletesTheEarliestDueRows()
    {
        await using var db = await CreateAsync(server);
        foreach (var seconds in new[] { -10, -300, 3600, -200 })
        {
            await db.InsertFinishedAsync(seconds);
        }

        Assert.Equal(2, await DeleteDueAsync(db, 2));

        // Left: the latest of the due rows (-10 s) and the one that is not due.
        Assert.Equal(2, await db.CountAsync("finished_tasks"));
        Assert.InRange(await db.SecondsFromNowAsync("finished_tasks", "min(delete_after)"), -60, -10);
        Assert.InRange(await db.SecondsFromNowAsync("finished_tasks", "max(delete_after)"), 3500, 3605);
        Assert.Equal(1, await DeleteDueAsync(db, 100));
        Assert.Equal(0, await DeleteDueAsync(db, 100));
        Assert.Equal(1, await db.CountAsync("finished_tasks"));
    }

    [Fact]
    [Trait("Req", "STO-042")]
    [Trait("Req", "STO-034")]
    public async Task Cleaner_AskedForMoreThanAThousand_DeletesAThousand()
    {
        await using var db = await CreateAsync(server);
        await db.InsertFinishedAsync(-60, 1_005);

        Assert.Equal(1_000, await DeleteDueAsync(db, 5_000));

        Assert.Equal(5, await db.CountAsync("finished_tasks"));
    }

    [Fact]
    [Trait("Req", "STO-048")]
    [Trait("Req", "STO-016")]
    public async Task CountDueFinishedTasks_OnAReadOnlySession_CountsOnlyDueRows()
    {
        await using var db = await CreateAsync(server);
        await db.InsertFinishedAsync(-60, 3);
        await db.InsertFinishedAsync(3600, 2);
        await using var connection = await db.OpenReadOnlyLeaderAsync();

        Assert.Equal(3, await db.Control.CountDueFinishedTasksAsync(connection, Token));
        Assert.Equal(5, await db.CountAsync("finished_tasks"));
    }

    [Fact]
    [Trait("Req", "STO-048")]
    public async Task CountDueFinishedTasks_WithMoreThanTheCeiling_ReturnsTheCeiling()
    {
        await using var db = await CreateAsync(server);
        await db.InsertFinishedAsync(-60, 500_010);
        await db.RefreshFinishedStatisticsAsync();
        await using var connection = await db.OpenAsync(ConnectionPlane.Leader);

        Assert.Equal(500_000, await db.Control.CountDueFinishedTasksAsync(connection, Token));
    }

    [Fact]
    [Trait("Req", "STO-039")]
    [Trait("Req", Req.Statistics)]
    public async Task AdmissionStatistics_WithQueuedTasksAndInstances_GivesDepthAgeAndClaims()
    {
        await using var db = await CreateAsync(server);
        var claimer = await db.RegisterAsync();
        await db.ClaimNewAsync(claimer);
        var aged = await db.EnqueueAsync();
        await db.EnqueueAsync();
        await db.EnqueueAsync(Bob);
        await db.SetTimeAsync("active_tasks", "queued_at", -100, $"task_id = '{aged}'");
        // The claimed task is older still: it does not count.
        await db.SetTimeAsync("active_tasks", "queued_at", -3600, "status = 'working'");
        var expired = await db.RegisterAsync();
        var dead = await db.RegisterAsync();
        await db.Admin.ExecuteAsync(
            $"UPDATE mcptasks.instances SET claims_15m = 10 WHERE instance_id = '{claimer}'");
        await db.Admin.ExecuteAsync(
            $"UPDATE mcptasks.instances SET claims_15m = 20 WHERE instance_id = '{expired}'");
        await db.SetTimeAsync("instances", "lease_expires_at", -3600, $"instance_id = '{expired}'");
        await db.Admin.ExecuteAsync(
            "UPDATE mcptasks.instances SET claims_15m = 40, state = 'dead', dead_reason = 'expired' " +
            $"WHERE instance_id = '{dead}'");

        var statistics = await StatisticsAsync(db);
        var now = await db.NowAsync();

        Assert.Equal((3L, 30L, 30L), (statistics.Depth, statistics.Claims15mSum, statistics.ClaimsInWindow));
        Assert.InRange(statistics.OldestQueuedAge!.Value, TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(120));
        Assert.InRange((now - statistics.ReadAt.UtcDateTime).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    [Fact]
    [Trait("Req", "STO-039")]
    public async Task AdmissionStatistics_OfAnEmptyDatabase_HasNoAgeAndNoClaims()
    {
        await using var db = await CreateAsync(server);

        var statistics = await StatisticsAsync(db);

        Assert.Equal((0L, 0L, 0L), (statistics.Depth, statistics.Claims15mSum, statistics.ClaimsInWindow));
        Assert.Null(statistics.OldestQueuedAge);
    }

    [Fact]
    [Trait("Req", "STO-039")]
    public async Task AdmissionStatistics_WithAQueuedTimeInTheFuture_GivesAnAgeOfZero()
    {
        await using var db = await CreateAsync(server);
        await db.EnqueueAsync();
        await db.SetTimeAsync("active_tasks", "queued_at", 60);

        Assert.Equal(TimeSpan.Zero, (await StatisticsAsync(db)).OldestQueuedAge);
    }

    private static async Task<QueueStatistics> StatisticsAsync(ProviderDatabase db)
    {
        await using var connection = await db.OpenAsync(ConnectionPlane.InstanceLoop);
        return await db.Dialect.ReadAdmissionStatisticsAsync(connection, Token);
    }

    private static async Task<bool> IsLeaderAsync(ProviderDatabase db, Guid instance)
    {
        await using var connection = await db.OpenAsync(ConnectionPlane.Leader);
        return await db.Control.IsLeaderAsync(connection, instance, Token);
    }

    private static async Task<int> DeleteDueAsync(ProviderDatabase db, int batch)
    {
        await using var connection = await db.OpenAsync(ConnectionPlane.Leader);
        return await db.Control.DeleteDueFinishedTasksAsync(connection, batch, Token);
    }
}
