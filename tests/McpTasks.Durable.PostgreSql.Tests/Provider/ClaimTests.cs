// Compiled into both provider test projects.
using McpTasks.Durable.Storage.Contracts;

#if SQLSERVER_TESTS
namespace McpTasks.Durable.SqlServer.Tests.Provider;
#else
namespace McpTasks.Durable.PostgreSql.Tests.Provider;
#endif

/// <summary>The claim (dialect operation 2) and the heartbeat (operation 5).</summary>
public sealed class ClaimTests(TestServer server) : IServerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", Req.Dialect)]
    public async Task Claim_WithMoreQueuedThanAsked_TakesTheOldestForTheInstance()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        var newest = await db.EnqueueAsync();
        var oldest = await db.EnqueueAsync();
        var middle = await db.EnqueueAsync();
        await SetQueuedAgoAsync(db, newest, 10);
        await SetQueuedAgoAsync(db, oldest, 30);
        await SetQueuedAgoAsync(db, middle, 20);

        var claim = await db.ClaimAsync(instance, maxTasks: 2);

        Assert.True(claim.InstanceActive);
        Assert.Equal(new[] { oldest, middle }.Order(), claim.Tasks.Select(task => task.TaskId).Order());
        Assert.All(claim.Tasks, task =>
        {
            Assert.Equal((Tool, "1"), (task.ToolName, task.ToolVersion));
            Assert.Equal(new byte[] { 1, 2, 3 }, task.Request.ToArray());
        });
        Assert.Equal(2, await db.CountAsync(
            "active_tasks", $"status = 'working' AND instance_id = '{instance}' AND claimed_at IS NOT NULL"));
    }

    [Fact]
    [Trait("Req", Req.Dialect)]
    public async Task Claim_OfSomeTools_LeavesTheOtherToolsQueued()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        var wanted = await db.EnqueueAsync(tool: "tool-b");
        await db.EnqueueAsync(tool: "tool-c");

        var claim = await db.ClaimAsync(instance, 16, "tool-a", "tool-b");

        Assert.Equal(wanted, Assert.Single(claim.Tasks).TaskId);
    }

    [Theory]
    [Trait("Req", Req.Dialect)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Claim_WithoutAnActiveInstanceRow_ClaimsNothing(bool dead)
    {
        await using var db = await CreateAsync(server);
        var instance = dead ? await db.RegisterAsync() : StorageIds.NewInstanceId();
        await db.Admin.ExecuteAsync("UPDATE mcptasks.instances SET state = 'dead', dead_reason = 'expired'");
        await db.EnqueueAsync();

        var claim = await db.ClaimAsync(instance);

        Assert.False(claim.InstanceActive);
        Assert.Empty(claim.Tasks);
        Assert.Equal(1, await db.CountAsync("active_tasks", "status = 'queued' AND instance_id IS NULL"));
    }

    [Fact]
    [Trait("Req", Req.Dialect)]
    public async Task Claim_WhileTheInstanceIsBeingMarkedDead_WaitsAndClaimsNothing()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        await db.EnqueueAsync();
        await using var marking = await db.BeginAsync();
        await marking.ExecuteAsync("UPDATE mcptasks.instances SET state = 'dead', dead_reason = 'expired'");

        var claim = db.ClaimAsync(instance);
        await db.Admin.WaitForLockWaiterAsync();
        await marking.CommitAsync();

        Assert.False((await claim).InstanceActive);
        Assert.Empty((await claim).Tasks);
    }

    [Fact]
    [Trait("Req", Req.Dialect)]
    public async Task Claim_WithARowLockedByAnother_SkipsIt()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        var locked = await db.EnqueueAsync();
        var free = await db.EnqueueAsync();
        await SetQueuedAgoAsync(db, locked, 30);
        await using var holding = await db.BeginAsync();
        await holding.LockRowsAsync("active_tasks", $"task_id = '{locked}'");

        var claim = await db.ClaimAsync(instance);

        Assert.Equal(free, Assert.Single(claim.Tasks).TaskId);
    }

    [Fact]
    [Trait("Req", "STO-047")]
    public async Task Claim_OfTasks_GivesHowLongEachWasQueued()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        var first = await db.EnqueueAsync();
        var second = await db.EnqueueAsync();
        await SetQueuedAgoAsync(db, first, 500);
        await SetQueuedAgoAsync(db, second, 50);

        var claim = await db.ClaimAsync(instance);

        Assert.Equal(2, claim.Tasks.Count);
        foreach (var task in claim.Tasks)
        {
            var stored = await db.SecondsBetweenAsync(
                "active_tasks", "queued_at", "claimed_at", $"task_id = '{task.TaskId}'");
            Assert.NotNull(task.QueuedFor);
            Assert.Equal(stored, task.QueuedFor.Value.TotalSeconds, 0.001);
        }
    }

    [Fact]
    [Trait("Req", "STO-047")]
    public async Task Claim_OfATaskQueuedAfterTheClaimTime_GivesZeroNotANegativeDuration()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        var task = await db.EnqueueAsync();
        await SetQueuedAgoAsync(db, task, -60);

        var claim = await db.ClaimAsync(instance);

        Assert.Equal(TimeSpan.Zero, Assert.Single(claim.Tasks).QueuedFor);
    }

    [Fact]
    [Trait("Req", "STO-047")]
    public async Task Enqueue_OfATask_SetsQueuedAtTogetherWithCreatedAt()
    {
        await using var db = await CreateAsync(server);

        await db.EnqueueAsync();

        Assert.Equal(1, await db.CountAsync("active_tasks", "queued_at = created_at"));
    }

    [Fact]
    [Trait("Req", "STO-030")]
    [Trait("Req", "STO-016")]
    public async Task Heartbeat_OfAnActiveInstance_ExtendsTheLeaseAndReportsTheClaims()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        await db.SetTimeAsync("instances", "lease_expires_at", -3600);
        await using var connection = await db.OpenAsync(ConnectionPlane.Heartbeat);

        var rows = await db.Dialect.HeartbeatAsync(connection, instance, Lease, 12, Token);

        Assert.Equal(1, rows);
        Assert.Equal(1, await db.CountAsync("instances", "claims_15m = 12"));
        Assert.InRange(await db.SecondsFromNowAsync("instances", "lease_expires_at"), 80, 95);
    }

    [Fact]
    [Trait("Req", "STO-030")]
    public async Task Heartbeat_OfADeadOrMissingInstance_UpdatesNoRow()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        await db.Admin.ExecuteAsync("UPDATE mcptasks.instances SET state = 'dead', dead_reason = 'expired'");
        await using var connection = await db.OpenAsync(ConnectionPlane.Heartbeat);

        Assert.Equal(0, await db.Dialect.HeartbeatAsync(connection, instance, Lease, 1, Token));
        Assert.Equal(
            0, await db.Dialect.HeartbeatAsync(connection, StorageIds.NewInstanceId(), Lease, 1, Token));
    }

    [Fact]
    [Trait("Req", "STO-043")]
    public async Task SynchronousHeartbeat_InATransaction_JoinsItAndDoesNotEndIt()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        using var connection = db.Provider.OpenHeartbeatConnection();
        using var transaction = connection.BeginTransaction();

        var rows = db.Provider.Heartbeat(connection, transaction, instance, Lease, 7);
        transaction.Rollback();

        Assert.Equal(1, rows);
        Assert.Equal(1, await db.CountAsync("instances", "claims_15m = 0"));
        Assert.Equal(1, db.Provider.Heartbeat(connection, null, instance, Lease, 7));
        Assert.Equal(1, await db.CountAsync("instances", "claims_15m = 7"));
    }

    private static Task<int> SetQueuedAgoAsync(ProviderDatabase db, Guid task, int seconds) =>
        db.SetTimeAsync("active_tasks", "queued_at", -seconds, $"task_id = '{task}'");
}
