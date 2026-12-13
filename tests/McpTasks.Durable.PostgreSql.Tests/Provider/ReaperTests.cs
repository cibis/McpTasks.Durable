// Compiled into both provider test projects.
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;

#if SQLSERVER_TESTS
namespace McpTasks.Durable.SqlServer.Tests.Provider;
#else
namespace McpTasks.Durable.PostgreSql.Tests.Provider;
#endif

/// <summary>The reaper operations (10 to 13).</summary>
public sealed class ReaperTests(TestServer server) : IServerTests
{
    private static readonly ReaperMoveRequest Request = new(500, Hour, TimeSpan.FromHours(2));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "STO-030")]
    [Trait("Req", "STO-038")]
    public async Task Sweep_OfOwnersWithDifferentDeadReasonsAndNoRow_CountsAndStoresEachReason()
    {
        await using var db = await CreateAsync(server);
        var expired = await OwnerWithTasksAsync(db, 2);
        var fenced = await OwnerWithTasksAsync(db, 3);
        var drained = await OwnerWithTasksAsync(db, 4);
        var missing = await OwnerWithTasksAsync(db, 1);
        var alive = await OwnerWithTasksAsync(db, 1);
        await db.EnqueueAsync();
        await db.EndInstanceAsync(expired, "expired");
        await db.EndInstanceAsync(fenced, "fenced");
        await db.EndInstanceAsync(drained, "drained");
        await db.Admin.ExecuteAsync($"DELETE FROM mcptasks.instances WHERE instance_id = '{missing}'");

        var swept = await SweepAsync(db, Request);

        Assert.Equal((3, 3, 4, 10), (swept.InstanceDead, swept.Fenced, swept.Drained, swept.Total));
        var rows = await db.Admin.RowsAsync(
            "SELECT instance_id, status, terminal_reason, count(*) FROM mcptasks.finished_tasks " +
            "GROUP BY instance_id, status, terminal_reason");
        Assert.Equal(
            new[]
            {
                $"{expired}|failed|instance_dead|2",
                $"{fenced}|failed|fenced|3",
                $"{drained}|failed|drained|4",
                $"{missing}|failed|instance_dead|1",
            }.Order(StringComparer.Ordinal),
            rows.Order(StringComparer.Ordinal));
        Assert.Equal(2, await db.CountAsync("active_tasks"));
        Assert.Equal(1, await db.CountAsync("active_tasks", $"instance_id = '{alive}'"));
    }

    [Fact]
    [Trait("Req", "STO-030")]
    [Trait("Req", "STO-050")]
    public async Task Sweep_WithNothingDue_ReturnsNoTaskAndCountsZeroForEveryReason()
    {
        await using var db = await CreateAsync(server);
        await OwnerWithTasksAsync(db, 1);
        await db.EnqueueAsync();

        var swept = await SweepAsync(db, Request);

        Assert.Empty(swept.Tasks);
        Assert.Equal((0, 0, 0, 0), (swept.InstanceDead, swept.Fenced, swept.Drained, swept.Total));
    }

    [Fact]
    [Trait("Req", "STO-050")]
    public async Task Expire_WithNothingDue_ReturnsNoTask()
    {
        await using var db = await CreateAsync(server);
        await OwnerWithTasksAsync(db, 1);
        await db.EnqueueAsync();

        Assert.Empty(await ExpireAsync(db, Request));
    }

    [Fact]
    [Trait("Req", "STO-050")]
    [Trait("Req", "STO-030")]
    public async Task Sweep_OfEveryReason_ReturnsOneEntryPerMovedTaskEqualToItsFinishedRow()
    {
        await using var db = await CreateAsync(server);
        var reasons = new Dictionary<Guid, TaskTerminalReason>();
        var ended = new (string? DeadReason, TaskTerminalReason Reason)[]
        {
            ("expired", TaskTerminalReason.InstanceDead),
            ("fenced", TaskTerminalReason.Fenced),
            ("drained", TaskTerminalReason.Drained),
            (null, TaskTerminalReason.InstanceDead),
        };
        var number = 0;
        foreach (var (deadReason, reason) in ended)
        {
            var owner = await db.RegisterAsync();
            for (var i = 0; i < 2; i++)
            {
                reasons.Add(await ClaimDistinctAsync(db, owner, ++number), reason);
            }

            if (deadReason is null)
            {
                await db.Admin.ExecuteAsync($"DELETE FROM mcptasks.instances WHERE instance_id = '{owner}'");
            }
            else
            {
                await db.EndInstanceAsync(owner, deadReason);
            }
        }

        await ClaimDistinctAsync(db, await db.RegisterAsync(), ++number);
        await db.EnqueueAsync();

        var swept = await SweepAsync(db, Request);

        Assert.Equal(reasons.Keys.Order(), swept.Tasks.Select(task => task.TaskId).Order());
        foreach (var task in swept.Tasks)
        {
            Assert.Equal(reasons[task.TaskId], task.Reason);
            Assert.NotNull(task.Ended.RunDuration);
            await AssertEqualsFinishedRowAsync(db, task);
        }

        Assert.Equal(swept.Tasks.Count, await db.CountAsync("finished_tasks"));
        Assert.Empty((await SweepAsync(db, Request)).Tasks);
    }

    [Fact]
    [Trait("Req", "STO-050")]
    [Trait("Req", "STO-030")]
    public async Task Expire_OfQueuedAndClaimedTasks_ReturnsOneEntryPerMovedTaskEqualToItsFinishedRow()
    {
        await using var db = await CreateAsync(server);
        var owner = await db.RegisterAsync();
        var working = await ClaimDistinctAsync(db, owner, 1);
        var waiting = await ClaimDistinctAsync(db, owner, 2);
        await db.AskAsync(waiting, owner, Guid.NewGuid());
        var queued = await db.EnqueueAsync("subject-3", "tool-3", issuer: "https://issuer-3.test");
        await db.SetTimeAsync("active_tasks", "queued_at", -33, $"task_id = '{queued}'");
        var live = await db.EnqueueAsync();
        await db.SetTimeAsync("active_tasks", "expires_at", -1, $"task_id <> '{live}'");

        var moved = await ExpireAsync(db, Request);

        Assert.Equal(
            new[] { working, waiting, queued }.Order(), moved.Select(task => task.TaskId).Order());
        foreach (var task in moved)
        {
            Assert.Equal(TaskTerminalReason.Ttl, task.Reason);
            Assert.Equal(task.TaskId == queued, task.Ended.RunDuration is null);
            await AssertEqualsFinishedRowAsync(db, task);
        }

        Assert.Equal(moved.Count, await db.CountAsync("finished_tasks"));
        Assert.Empty(await ExpireAsync(db, Request));
    }

    [Theory]
    [Trait("Req", "STO-013")]
    [Trait("Req", "STO-015")]
    // The row's TTL, with a shorter and a longer configured one.
    [InlineData(3600, 1800, 7200, 3600, false)]
    [InlineData(3600, 86400, 3600, 3600, true)]
    // Never later than delete_after.
    [InlineData(10800, 1800, 3600, 3600, false)]
    // A TTL of ten years, as the enqueue accepts it.
    [InlineData(315_360_000, 315_446_400, 3600, 315_360_000, true)]
    public async Task Expire_SetsResultExpiryOneRowTtlAfterTheMoveCappedAtDeleteAfter(
        int rowTtl, int requestTtl, int retention, int readable, bool claimed)
    {
        await using var db = await CreateAsync(server);
        var task = await db.EnqueueAsync(ttl: TimeSpan.FromSeconds(rowTtl));
        if (claimed)
        {
            await db.ClaimAsync(await db.RegisterAsync());
        }

        await db.SetTimeAsync("active_tasks", "created_at", -(rowTtl + 60));
        await db.SetTimeAsync("active_tasks", "expires_at", -60);
        var storedTtl = await db.SecondsBetweenAsync("active_tasks", "created_at", "expires_at");
        var request = new ReaperMoveRequest(
            500, TimeSpan.FromSeconds(requestTtl), TimeSpan.FromSeconds(retention));

        Assert.Single(await ExpireAsync(db, request));

        var kept = Math.Max(requestTtl, retention);
        var expected = Math.Min(storedTtl, kept);
        Assert.InRange(storedTtl, rowTtl - 1, rowTtl + 30);
        Assert.InRange(expected, readable - 1, readable + 30);
        Assert.Equal(
            expected, await db.SecondsBetweenAsync("finished_tasks", "ended_at", "result_expires_at"), 0.001);
        Assert.Equal(
            kept, await db.SecondsBetweenAsync("finished_tasks", "ended_at", "delete_after"), 0.001);
        var read = Assert.IsType<FinishedTaskSnapshot>(await db.ReadAsync(task));
        Assert.Equal(
            (TaskTerminalStatus.Failed, TaskTerminalReason.Ttl), (read.Row.Status, read.Row.TerminalReason));
        Assert.InRange(
            read.ResultLifetimeRemaining!.Value,
            TimeSpan.FromSeconds(expected - 30),
            TimeSpan.FromSeconds(expected + 0.001));

        await db.SetTimeAsync("finished_tasks", "result_expires_at", -1);

        Assert.Null(await db.ReadAsync(task));
    }

    [Theory]
    [Trait("Req", "STO-013")]
    [Trait("Req", "STO-015")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sweep_OfATask_KeepsItsExpiryAsResultExpiry(bool alreadyExpired)
    {
        await using var db = await CreateAsync(server);
        var owner = await db.RegisterAsync();
        var task = await db.ClaimNewAsync(owner);
        if (alreadyExpired)
        {
            await db.SetTimeAsync("active_tasks", "expires_at", -60);
        }

        var expiresAt = await db.Admin.ScalarAsync<DateTime>("SELECT expires_at FROM mcptasks.active_tasks");
        await db.EndInstanceAsync(owner, "expired");

        Assert.Single((await SweepAsync(db, Request)).Tasks);

        Assert.Equal(
            expiresAt,
            await db.Admin.ScalarAsync<DateTime>("SELECT result_expires_at FROM mcptasks.finished_tasks"));
        Assert.Equal(alreadyExpired, await db.ReadAsync(task) is null);
    }

    [Fact]
    [Trait("Req", "STO-030")]
    [Trait("Req", "STO-034")]
    [Trait("Req", "STO-050")]
    public async Task Sweep_WithMoreDueThanTheBatch_CountsOnlyWhatThisCallMoved()
    {
        await using var db = await CreateAsync(server);
        await db.EndInstanceAsync(await OwnerWithTasksAsync(db, 3), "fenced");
        await db.EndInstanceAsync(await OwnerWithTasksAsync(db, 2), "drained");
        var request = Request with { BatchSize = 2 };

        var results = new List<SweepResult>();
        for (var run = 0; run < 4; run++)
        {
            var moved = await db.CountAsync("finished_tasks");
            var result = await SweepAsync(db, request);
            Assert.Equal(await db.CountAsync("finished_tasks") - moved, result.Total);
            results.Add(result);
        }

        Assert.Equal([2, 2, 1, 0], results.Select(result => result.Total));
        Assert.Equal(
            (await db.Admin.RowsAsync("SELECT task_id FROM mcptasks.finished_tasks")).Select(Guid.Parse).Order(),
            results.SelectMany(result => result.Tasks).Select(task => task.TaskId).Order());
        Assert.Equal((0, 3, 2), (
            results.Sum(result => result.InstanceDead),
            results.Sum(result => result.Fenced),
            results.Sum(result => result.Drained)));
    }

    [Theory]
    [Trait("Req", "STO-038")]
    [Trait("Req", Req.ReaperMoves)]
    [Trait("Req", "STO-013")]
    [InlineData(false, "instance_dead")]
    [InlineData(true, "ttl")]
    public async Task ReaperMove_OfATaskWithAStatusMessage_StoresNeitherMessageNorResult(
        bool ttl, string reason)
    {
        await using var db = await CreateAsync(server);
        var owner = await OwnerWithTasksAsync(db, 1);
        await db.Admin.ExecuteAsync("UPDATE mcptasks.active_tasks SET status_message = 'almost done'");
        if (ttl)
        {
            await db.SetTimeAsync("active_tasks", "expires_at", -1);
            Assert.Single(await ExpireAsync(db, Request));
        }
        else
        {
            await db.EndInstanceAsync(owner, "expired");
            Assert.Equal(1, (await SweepAsync(db, Request)).Total);
        }

        Assert.Equal(
            [$"failed|{reason}||"],
            await db.Admin.RowsAsync(
                "SELECT status, terminal_reason, status_message, result FROM mcptasks.finished_tasks"));
        Assert.Equal(7200, await db.SecondsBetweenAsync("finished_tasks", "ended_at", "delete_after"), 0.01);
    }

    [Fact]
    [Trait("Req", "STO-030")]
    [Trait("Req", "STO-034")]
    [Trait("Req", "STO-016")]
    [Trait("Req", "STO-050")]
    public async Task Expire_OfTasksInEveryState_MovesThoseDueInBatches()
    {
        await using var db = await CreateAsync(server);
        var owner = await db.RegisterAsync();
        var working = await db.ClaimNewAsync(owner);
        var waiting = await db.ClaimNewAsync(owner);
        await db.AskAsync(waiting, owner, Guid.NewGuid());
        var queued = await db.EnqueueAsync();
        var live = await db.EnqueueAsync();
        await db.SetTimeAsync("active_tasks", "expires_at", -1, $"task_id <> '{live}'");
        var request = Request with { BatchSize = 2 };

        var batches = new[]
        {
            await ExpireAsync(db, request),
            await ExpireAsync(db, request),
            await ExpireAsync(db, request),
        };

        Assert.Equal([2, 1, 0], batches.Select(batch => batch.Count));
        Assert.Equal(
            new[] { working, waiting, queued }.Order(),
            batches.SelectMany(batch => batch).Select(task => task.TaskId).Order());
        Assert.Equal(
            new[] { working, waiting, queued }.Order(),
            (await db.Admin.RowsAsync("SELECT task_id FROM mcptasks.finished_tasks WHERE terminal_reason = 'ttl'"))
                .Select(Guid.Parse).Order());
        Assert.Equal(1, await db.CountAsync("active_tasks"));
    }

    [Theory]
    [Trait("Req", Req.ReaperLocks)]
    [Trait("Req", "STO-050")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReaperMove_WithARowLockedByAnother_SkipsItAndALaterRunTakesIt(bool ttl)
    {
        await using var db = await CreateAsync(server);
        var owner = await OwnerWithTasksAsync(db, 2);
        await db.EndInstanceAsync(owner, "expired");
        if (ttl)
        {
            await db.SetTimeAsync("active_tasks", "expires_at", -1);
        }

        var locked = (await db.Admin.RowsAsync("SELECT task_id FROM mcptasks.active_tasks"))[0];
        await using var holding = await db.BeginAsync();
        await holding.LockRowsAsync("active_tasks", $"task_id = '{locked}'");

        var whileLocked = ttl ? await ExpireAsync(db, Request) : (await SweepAsync(db, Request)).Tasks;
        await holding.RollbackAsync();
        var later = ttl ? await ExpireAsync(db, Request) : (await SweepAsync(db, Request)).Tasks;

        Assert.NotEqual(Guid.Parse(locked), Assert.Single(whileLocked).TaskId);
        Assert.Equal(Guid.Parse(locked), Assert.Single(later).TaskId);
    }

    [Fact]
    [Trait("Req", "STO-030")]
    [Trait("Req", "STO-016")]
    public async Task MarkDeadInstances_MarksOnlyActiveRowsWithAnExpiredLeaseAsExpired()
    {
        await using var db = await CreateAsync(server);
        var late = await db.RegisterAsync();
        var live = await db.RegisterAsync();
        var drained = await db.RegisterAsync();
        await db.SetTimeAsync("instances", "lease_expires_at", -1, $"instance_id <> '{live}'");
        await db.EndInstanceAsync(drained, "drained");
        await using var connection = await db.OpenAsync(ConnectionPlane.Leader);

        var count = await db.Dialect.MarkDeadInstancesAsync(connection, Token);

        Assert.Equal(1, count);
        Assert.Equal(
            new[] { $"{late}|dead|expired", $"{live}|active|", $"{drained}|dead|drained" }
                .Order(StringComparer.Ordinal),
            (await db.Admin.RowsAsync("SELECT instance_id, state, dead_reason FROM mcptasks.instances"))
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("Req", "STO-030")]
    public async Task DeleteDeadInstances_KeepsActiveRowsAndDeadRowsThatStillOwnTasks()
    {
        await using var db = await CreateAsync(server);
        var owning = await OwnerWithTasksAsync(db, 1);
        var empty = await db.RegisterAsync();
        var live = await db.RegisterAsync();
        await db.EndInstanceAsync(owning, "expired");
        await db.EndInstanceAsync(empty, "drained");
        await using var connection = await db.OpenAsync(ConnectionPlane.Leader);

        var count = await db.Dialect.DeleteDeadInstancesAsync(connection, Token);

        Assert.Equal(1, count);
        Assert.Equal(
            new[] { owning, live }.Order(),
            (await db.Admin.RowsAsync("SELECT instance_id FROM mcptasks.instances")).Select(Guid.Parse).Order());
    }

    [Fact]
    [Trait("Req", "STO-055")]
    public async Task Sweep_ReturnsTheInstanceThatOwnedEachMovedTask()
    {
        await using var db = await CreateAsync(server);
        var owners = new Dictionary<Guid, Guid>();
        var number = 0;
        foreach (var deadReason in new string?[] { "expired", "fenced", null })
        {
            var owner = await db.RegisterAsync();
            for (var i = 0; i < 2; i++)
            {
                owners.Add(await ClaimDistinctAsync(db, owner, ++number), owner);
            }

            if (deadReason is null)
            {
                await db.Admin.ExecuteAsync($"DELETE FROM mcptasks.instances WHERE instance_id = '{owner}'");
            }
            else
            {
                await db.EndInstanceAsync(owner, deadReason);
            }
        }

        var swept = await SweepAsync(db, Request);

        Assert.Equal(owners.Keys.Order(), swept.Tasks.Select(task => task.TaskId).Order());
        Assert.All(swept.Tasks, task => Assert.Equal(owners[task.TaskId], task.InstanceId));
    }

    [Fact]
    [Trait("Req", "STO-055")]
    public async Task Expire_ReturnsTheOwningInstanceOfClaimedTasksAndNoneForQueuedOnes()
    {
        await using var db = await CreateAsync(server);
        var owner = await db.RegisterAsync();
        var working = await ClaimDistinctAsync(db, owner, 1);
        var waiting = await ClaimDistinctAsync(db, owner, 2);
        await db.AskAsync(waiting, owner, Guid.NewGuid());
        var queued = await db.EnqueueAsync("subject-3", "tool-3");
        await db.SetTimeAsync("active_tasks", "expires_at", -1);

        var moved = await ExpireAsync(db, Request);

        Assert.Equal(new[] { working, waiting, queued }.Order(), moved.Select(task => task.TaskId).Order());
        Assert.All(moved, task => Assert.Equal(task.TaskId == queued ? (Guid?)null : owner, task.InstanceId));
    }

    private static async Task<Guid> OwnerWithTasksAsync(ProviderDatabase db, int tasks)
    {
        var owner = await db.RegisterAsync();
        for (var i = 0; i < tasks; i++)
        {
            await db.ClaimNewAsync(owner);
        }

        return owner;
    }

    private static async Task<SweepResult> SweepAsync(ProviderDatabase db, ReaperMoveRequest request)
    {
        await using var connection = await db.OpenAsync(ConnectionPlane.Leader);
        return await db.Dialect.SweepOrphanedTasksAsync(connection, request, Token);
    }

    /// <summary>Claims a task with an owner, a tool and durations that no other number gives.</summary>
    private static async Task<Guid> ClaimDistinctAsync(ProviderDatabase db, Guid instance, int number)
    {
        var task = await db.EnqueueAsync(
            $"subject-{number}", $"tool-{number}", issuer: $"https://issuer-{number}.test");
        var claim = await db.ClaimAsync(instance, 16, $"tool-{number}");
        Assert.Equal(task, Assert.Single(claim.Tasks).TaskId);
        await db.SetTimeAsync("active_tasks", "queued_at", -(100 + (10 * number)), $"task_id = '{task}'");
        await db.SetTimeAsync("active_tasks", "claimed_at", -(40 + number), $"task_id = '{task}'");
        return task;
    }

    private static async Task AssertEqualsFinishedRowAsync(ProviderDatabase db, ReapedTask task)
    {
        var where = $" FROM mcptasks.finished_tasks WHERE task_id = '{task.TaskId}'";
        var reason = task.Reason switch
        {
            TaskTerminalReason.InstanceDead => "instance_dead",
            TaskTerminalReason.Fenced => "fenced",
            TaskTerminalReason.Drained => "drained",
            TaskTerminalReason.Ttl => "ttl",
            _ => task.Reason.ToString(),
        };
        var ended = task.Ended;

        Assert.Equal(
            [
                string.Join(
                    '|',
                    "failed",
                    reason,
                    ended.OwnerIssuer,
                    ended.OwnerSubject,
                    ended.ToolName,
                    Milliseconds(ended.QueuedDuration),
                    ended.RunDuration is { } run ? Milliseconds(run) : string.Empty),
            ],
            await db.Admin.RowsAsync(
                "SELECT status, terminal_reason, owner_issuer, owner_subject, tool_name, queued_ms, run_ms" +
                where));
        var endedAt = await db.Admin.ScalarAsync<DateTime>("SELECT ended_at" + where);
        Assert.Equal(endedAt.Ticks, ended.EndedAt.UtcDateTime.Ticks);
    }

    private static string Milliseconds(TimeSpan duration) =>
        duration.TotalMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<IReadOnlyList<ReapedTask>> ExpireAsync(ProviderDatabase db, ReaperMoveRequest request)
    {
        await using var connection = await db.OpenAsync(ConnectionPlane.Leader);
        return await db.Dialect.ExpireTasksAsync(connection, request, Token);
    }
}
