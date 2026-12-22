// Compiled into both provider test projects.
using McpTasks.Durable.Storage.Contracts;

#if SQLSERVER_TESTS
namespace McpTasks.Durable.SqlServer.Tests.Provider;
#else
namespace McpTasks.Durable.PostgreSql.Tests.Provider;
#endif

/// <summary>The reads of the scheduled leader (STO-056…059), shared by both SQL providers.</summary>
public sealed class LeaderReadTests(TestServer server) : IServerTests
{
    // They differ in the last group only, which both databases order the same way.
    private static readonly Guid Lowest = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Middle = Guid.Parse("00000000-0000-0000-0000-7f0000000000");
    private static readonly Guid Highest = Guid.Parse("00000000-0000-0000-0000-ff0000000000");
    private static readonly Guid Expired = Guid.Parse("00000000-0000-0000-0000-3f0000000000");
    private static readonly Guid Dead = Guid.Parse("00000000-0000-0000-0000-5f0000000000");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // STO-056

    [Fact]
    [Trait("Req", "STO-056")]
    [Trait("Req", "STO-016")]
    public async Task ReadLiveInstances_ActiveUnexpiredRows_InIdOrderWithTheLeaderOfIsLeader()
    {
        await using var db = await CreateAsync(server);
        foreach (var id in new[] { Highest, Expired, Lowest, Dead, Middle })
        {
            await db.RegisterAsync(id);
        }

        await db.SetTimeAsync("instances", "lease_expires_at", -1, $"instance_id = '{Expired}'");
        await db.EndInstanceAsync(Dead, "drained");

        var live = await ReadLiveAsync(db);
        var now = await db.NowAsync();

        Assert.Equal([Lowest, Middle, Highest], live.Instances.Select(i => i.InstanceId));
        Assert.Equal(Lowest, live.LeaderId);
        Assert.True(await IsLeaderAsync(db, Lowest));
        Assert.All(
            live.Instances,
            i => Assert.InRange(i.LeaseExpiresAt - live.DatabaseNow, TimeSpan.FromSeconds(80), TimeSpan.FromSeconds(95)));
        Assert.InRange((now - live.DatabaseNow.UtcDateTime).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    [Fact]
    [Trait("Req", "STO-056")]
    [Trait("Req", "STO-045")]
    public async Task ReadLiveInstances_LowestLeaseExpired_NamesTheNextAsLeaderAsIsLeaderDoes()
    {
        await using var db = await CreateAsync(server);
        await db.RegisterAsync(Lowest);
        await db.RegisterAsync(Middle);
        await db.SetTimeAsync("instances", "lease_expires_at", -1, $"instance_id = '{Lowest}'");

        var live = await ReadLiveAsync(db);

        Assert.Equal([Middle], live.Instances.Select(i => i.InstanceId));
        Assert.Equal(Middle, live.LeaderId);
        Assert.True(await IsLeaderAsync(db, Middle));
    }

    [Fact]
    [Trait("Req", "STO-056")]
    public async Task ReadLiveInstances_NoLiveRow_IsEmptyWithoutLeader()
    {
        await using var db = await CreateAsync(server);
        await db.RegisterAsync(Dead);
        await db.EndInstanceAsync(Dead, "expired");

        var live = await ReadLiveAsync(db);
        var now = await db.NowAsync();

        Assert.Empty(live.Instances);
        Assert.Null(live.LeaderId);
        Assert.InRange((now - live.DatabaseNow.UtcDateTime).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    [Fact]
    [Trait("Req", "STO-056")]
    public async Task ReadLiveInstances_OnAReadOnlySessionWithTheRowsLocked_AnswersWithoutLockingOrWriting()
    {
        await using var db = await CreateAsync(server);
        await db.RegisterAsync(Lowest);
        await using var holding = await db.BeginAsync();
        await holding.LockRowsAsync("instances");
        await using var connection = await db.OpenReadOnlyLeaderAsync();

        var live = await db.Control.ReadLiveInstancesAsync(connection, Token);

        Assert.Equal(Lowest, live.LeaderId);
    }

    // STO-057

    [Fact]
    [Trait("Req", "STO-057")]
    [Trait("Req", "STO-016")]
    public async Task ReadUnfinishedTasks_ActiveTasksOfEveryOwner_GiveToolQueuedAndExpiry()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        var working = await db.ClaimNewAsync(instance);
        var asking = await db.ClaimNewAsync(instance);
        Assert.True(await db.AskAsync(asking, instance, Guid.NewGuid()));
        var finished = await db.ClaimNewAsync(instance);
        await db.MoveAsync(finished);
        var queued = await db.EnqueueAsync(Bob, tool: "tool-b");

        var page = await ReadPageAsync(db, null, 1_000);
        var now = await db.NowAsync();

        Assert.Equal(
            new[] { (working, Tool, false), (asking, Tool, false), (queued, "tool-b", true) }.OrderBy(t => t.Item1),
            page.Tasks.Select(t => (t.TaskId, t.ToolName, t.IsQueued)).OrderBy(t => t.TaskId));
        Assert.All(
            page.Tasks,
            t => Assert.InRange(t.ExpiresAt - page.DatabaseNow, TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(61)));
        Assert.InRange((now - page.DatabaseNow.UtcDateTime).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    [Fact]
    [Trait("Req", "STO-057")]
    public async Task ReadUnfinishedTasks_PagedAfterTheLastTask_GivesEachTaskOnceInTheDatabasesOrder()
    {
        await using var db = await CreateAsync(server);
        for (var i = 0; i < 7; i++)
        {
            await db.EnqueueAsync(i % 2 == 0 ? Alice : Bob);
        }

        var all = (await ReadPageAsync(db, null, 1_000)).Tasks.Select(t => t.TaskId).ToList();
        var paged = new List<Guid>();
        var sizes = new List<int>();
        Guid? after = null;
        while (true)
        {
            var page = await ReadPageAsync(db, after, 3);
            sizes.Add(page.Tasks.Count);
            paged.AddRange(page.Tasks.Select(t => t.TaskId));
            if (page.Tasks.Count < 3)
            {
                break;
            }

            after = page.Tasks[^1].TaskId;
        }

        Assert.Equal(7, all.Count);
        Assert.Equal(all, paged);
        Assert.Equal([3, 3, 1], sizes);
        Assert.Empty((await ReadPageAsync(db, all[^1], 3)).Tasks);
    }

    [Theory]
    [Trait("Req", "STO-057")]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1_001)]
    public async Task ReadUnfinishedTasks_BatchSizeOutOfRange_Throws(int batchSize)
    {
        await using var db = await CreateAsync(server);
        await using var connection = await db.OpenAsync(ConnectionPlane.Leader);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => db.Control.ReadUnfinishedTasksAsync(connection, null, batchSize, Token));
    }

    [Fact]
    [Trait("Req", "STO-057")]
    public async Task ReadUnfinishedTasks_NoActiveTask_GivesAnEmptyPageWithTheDatabasesNow()
    {
        await using var db = await CreateAsync(server);
        await db.InsertFinishedAsync(3600);

        var page = await ReadPageAsync(db, null, 1);
        var now = await db.NowAsync();

        Assert.Empty(page.Tasks);
        Assert.InRange((now - page.DatabaseNow.UtcDateTime).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    [Fact]
    [Trait("Req", "STO-057")]
    public async Task ReadUnfinishedTasks_OnAReadOnlySessionWithTheRowsLocked_AnswersWithoutLockingOrWriting()
    {
        await using var db = await CreateAsync(server);
        var queued = await db.EnqueueAsync();
        await using var holding = await db.BeginAsync();
        await holding.LockRowsAsync("active_tasks");
        await using var connection = await db.OpenReadOnlyLeaderAsync();

        var page = await db.Control.ReadUnfinishedTasksAsync(connection, null, 10, Token);

        Assert.Equal(queued, Assert.Single(page.Tasks).TaskId);
    }

    // STO-058

    [Fact]
    [Trait("Req", "STO-058")]
    public async Task ReadUnfinishedTask_OfEachActiveStatus_IsQueuedOnlyForAQueuedTask()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        var working = await db.ClaimNewAsync(instance);
        var asking = await db.ClaimNewAsync(instance);
        Assert.True(await db.AskAsync(asking, instance, Guid.NewGuid()));
        var queued = await db.EnqueueAsync(Bob, tool: "tool-b", ttl: TimeSpan.FromMinutes(10));

        var read = await ReadTaskAsync(db, queued);

        Assert.Equal((queued, "tool-b", true), (read!.TaskId, read.ToolName, read.IsQueued));
        Assert.InRange(
            read.ExpiresAt.UtcDateTime - await db.NowAsync(),
            TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(10),
            TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(10));
        Assert.False((await ReadTaskAsync(db, working))!.IsQueued);
        Assert.False((await ReadTaskAsync(db, asking))!.IsQueued);
    }

    [Fact]
    [Trait("Req", "STO-058")]
    public async Task ReadUnfinishedTask_FinishedOrUnknown_IsNull()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        var finished = await db.ClaimNewAsync(instance);
        await db.MoveAsync(finished);

        Assert.Null(await ReadTaskAsync(db, finished));
        Assert.Null(await ReadTaskAsync(db, StorageIds.NewTaskId()));
    }

    [Fact]
    [Trait("Req", "STO-058")]
    public async Task ReadUnfinishedTask_OnAReadOnlySessionWithTheRowLocked_AnswersWithoutLockingOrWriting()
    {
        await using var db = await CreateAsync(server);
        var queued = await db.EnqueueAsync();
        await using var holding = await db.BeginAsync();
        await holding.LockRowsAsync("active_tasks");
        await using var connection = await db.OpenReadOnlyLeaderAsync();

        var read = await db.Control.ReadUnfinishedTaskAsync(connection, queued, Token);

        Assert.True(read!.IsQueued);
    }

    // STO-059

    [Fact]
    [Trait("Req", "STO-059")]
    [Trait("Req", "STO-016")]
    public async Task ReadEarliestDeleteAfter_DueAndFutureRows_GivesTheEarliest()
    {
        await using var db = await CreateAsync(server);
        await db.InsertFinishedAsync(3600);
        await db.InsertFinishedAsync(-300);
        await db.InsertFinishedAsync(600);

        var earliest = await ReadEarliestAsync(db);

        Assert.InRange(
            earliest.DeleteAfter!.Value - earliest.DatabaseNow, TimeSpan.FromSeconds(-310), TimeSpan.FromSeconds(-290));
    }

    [Fact]
    [Trait("Req", "STO-059")]
    public async Task ReadEarliestDeleteAfter_OnlyFutureRows_GivesTheEarliestInTheFuture()
    {
        await using var db = await CreateAsync(server);
        await db.InsertFinishedAsync(3600);
        await db.InsertFinishedAsync(600);

        var earliest = await ReadEarliestAsync(db);

        Assert.InRange(
            earliest.DeleteAfter!.Value - earliest.DatabaseNow, TimeSpan.FromSeconds(590), TimeSpan.FromSeconds(610));
    }

    [Fact]
    [Trait("Req", "STO-059")]
    public async Task ReadEarliestDeleteAfter_NoFinishedTask_IsNullWithTheDatabasesNow()
    {
        await using var db = await CreateAsync(server);
        await db.EnqueueAsync();

        var earliest = await ReadEarliestAsync(db);
        var now = await db.NowAsync();

        Assert.Null(earliest.DeleteAfter);
        Assert.InRange((now - earliest.DatabaseNow.UtcDateTime).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    [Fact]
    [Trait("Req", "STO-059")]
    public async Task ReadEarliestDeleteAfter_OnAReadOnlySessionWithTheRowsLocked_AnswersWithoutLockingOrWriting()
    {
        await using var db = await CreateAsync(server);
        await db.InsertFinishedAsync(-60, 2);
        await using var holding = await db.BeginAsync();
        await holding.LockRowsAsync("finished_tasks");
        await using var connection = await db.OpenReadOnlyLeaderAsync();

        var earliest = await db.Control.ReadEarliestDeleteAfterAsync(connection, Token);

        Assert.NotNull(earliest.DeleteAfter);
    }

    // STO-061

    [Fact]
    [Trait("Req", "STO-061")]
    [Trait("Req", "STO-016")]
    public async Task ReadStaleQueuedTools_OldQueuedTasks_GiveDistinctToolsInToolNameOrderWithTheDatabasesNow()
    {
        await using var db = await CreateAsync(server);
        foreach (var tool in new[] { "tool-c", "tool-a", "tool-c", "tool-b", "tool-a" })
        {
            var task = await db.EnqueueAsync(Alice, tool: tool);
            await db.SetTimeAsync("active_tasks", "queued_at", -100, $"task_id = '{task}'");
        }

        var stale = await ReadStaleAsync(db, TimeSpan.FromSeconds(30));
        var now = await db.NowAsync();

        Assert.Equal(["tool-a", "tool-b", "tool-c"], stale.ToolNames);
        Assert.InRange((now - stale.DatabaseNow.UtcDateTime).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    [Fact]
    [Trait("Req", "STO-061")]
    public async Task ReadStaleQueuedTools_NoQueuedTask_IsEmptyWithTheDatabasesNow()
    {
        await using var db = await CreateAsync(server);
        var now0 = await db.NowAsync();

        var stale = await ReadStaleAsync(db, TimeSpan.FromSeconds(30));

        Assert.Empty(stale.ToolNames);
        Assert.InRange((now0 - stale.DatabaseNow.UtcDateTime).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    [Fact]
    [Trait("Req", "STO-061")]
    public async Task ReadStaleQueuedTools_WorkingFinishedAndTooYoungTasks_AreLeftOut()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        var working = await db.ClaimNewAsync(instance);
        await db.SetTimeAsync("active_tasks", "queued_at", -100, $"task_id = '{working}'");
        var finished = await db.ClaimNewAsync(instance);
        await db.MoveAsync(finished);
        var young = await db.EnqueueAsync(Alice, tool: "tool-young");
        var old = await db.EnqueueAsync(Bob, tool: "tool-old");
        await db.SetTimeAsync("active_tasks", "queued_at", -100, $"task_id = '{old}'");

        var stale = await ReadStaleAsync(db, TimeSpan.FromSeconds(30));

        Assert.Equal(["tool-old"], stale.ToolNames);
        Assert.NotEqual(young, old);
    }

    [Fact]
    [Trait("Req", "STO-061")]
    public async Task ReadStaleQueuedTools_AgeBetweenTheTaskAgeAndOneMore_OnlyTheSmallerAgeFindsIt()
    {
        await using var db = await CreateAsync(server);
        var task = await db.EnqueueAsync(Alice, tool: "tool-x");
        await db.SetTimeAsync("active_tasks", "queued_at", -100, $"task_id = '{task}'");

        Assert.Equal(["tool-x"], (await ReadStaleAsync(db, TimeSpan.FromSeconds(60))).ToolNames);
        Assert.Empty((await ReadStaleAsync(db, TimeSpan.FromSeconds(3_600))).ToolNames);
    }

    [Fact]
    [Trait("Req", "STO-061")]
    public async Task ReadStaleQueuedTools_OnAReadOnlySessionWithTheRowsLocked_AnswersWithoutLockingOrWriting()
    {
        await using var db = await CreateAsync(server);
        var task = await db.EnqueueAsync(Alice, tool: "tool-x");
        await db.SetTimeAsync("active_tasks", "queued_at", -100, $"task_id = '{task}'");
        await using var holding = await db.BeginAsync();
        await holding.LockRowsAsync("active_tasks");
        await using var connection = await db.OpenReadOnlyLeaderAsync();

        var stale = await db.Control.ReadStaleQueuedToolsAsync(connection, TimeSpan.FromSeconds(30), Token);

        Assert.Equal(["tool-x"], stale.ToolNames);
    }

    [Theory]
    [Trait("Req", "STO-061")]
    [InlineData(0)]
    [InlineData(-1_000)]
    [InlineData(3_601_000)]
    [InlineData(1_500)]
    [InlineData(30_500)]
    [InlineData(500)]
    public async Task ReadStaleQueuedTools_AgeNotWholeSecondsFromOneTo3600_Throws(int milliseconds)
    {
        await using var db = await CreateAsync(server);
        await using var connection = await db.OpenAsync(ConnectionPlane.Leader);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => db.Control.ReadStaleQueuedToolsAsync(connection, TimeSpan.FromMilliseconds(milliseconds), Token));
    }

    [Theory]
    [Trait("Req", "STO-061")]
    [InlineData(1)]
    [InlineData(3_600)]
    public async Task ReadStaleQueuedTools_AgeAtTheBounds_Answers(int seconds)
    {
        await using var db = await CreateAsync(server);

        var stale = await ReadStaleAsync(db, TimeSpan.FromSeconds(seconds));

        Assert.Empty(stale.ToolNames);
    }

    private static async Task<StaleQueuedTools> ReadStaleAsync(ProviderDatabase db, TimeSpan minAge)
    {
        await using var connection = await db.OpenAsync(ConnectionPlane.Leader);
        return await db.Control.ReadStaleQueuedToolsAsync(connection, minAge, Token);
    }

    private static async Task<LiveInstances> ReadLiveAsync(ProviderDatabase db)
    {
        await using var connection = await db.OpenAsync(ConnectionPlane.Leader);
        return await db.Control.ReadLiveInstancesAsync(connection, Token);
    }

    private static async Task<UnfinishedTasksPage> ReadPageAsync(ProviderDatabase db, Guid? after, int batchSize)
    {
        await using var connection = await db.OpenAsync(ConnectionPlane.Leader);
        return await db.Control.ReadUnfinishedTasksAsync(connection, after, batchSize, Token);
    }

    private static async Task<UnfinishedTask?> ReadTaskAsync(ProviderDatabase db, Guid taskId)
    {
        await using var connection = await db.OpenAsync(ConnectionPlane.Leader);
        return await db.Control.ReadUnfinishedTaskAsync(connection, taskId, Token);
    }

    private static async Task<EarliestDeleteAfter> ReadEarliestAsync(ProviderDatabase db)
    {
        await using var connection = await db.OpenAsync(ConnectionPlane.Leader);
        return await db.Control.ReadEarliestDeleteAfterAsync(connection, Token);
    }

    private static async Task<bool> IsLeaderAsync(ProviderDatabase db, Guid instance)
    {
        await using var connection = await db.OpenAsync(ConnectionPlane.Leader);
        return await db.Control.IsLeaderAsync(connection, instance, Token);
    }
}
