using System.Diagnostics;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.SqlServer.Tests.Provider;

/// <summary>What SQL-002 asks of the dialect beyond what both providers do.</summary>
public sealed class DialectTests(SqlServerServer server) : IServerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SQL-002")]
    public async Task Claim_AskedForMoreThanSixteen_TakesSixteen()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        for (var i = 0; i < 20; i++)
        {
            await db.EnqueueAsync();
        }

        var claim = await db.ClaimAsync(instance, maxTasks: 100);

        Assert.Equal(16, claim.Tasks.Count);
        Assert.Equal(4, await db.CountAsync("active_tasks", "status = 'queued'"));
    }

    [Fact]
    [Trait("Req", "SQL-002")]
    public async Task Claim_WhileItsLocksAreHeld_LocksNoQueuedTaskOfAnotherTool()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        var others = new List<Guid>();
        var wanted = new List<Guid>();
        for (var i = 0; i < 10; i++)
        {
            others.Add(await db.EnqueueAsync(tool: "tool-b"));
            wanted.Add(await db.EnqueueAsync());
        }

        await using var connection = await db.OpenAsync(ConnectionPlane.InstanceLoop);
        // An outer transaction keeps the claim's locks after the claim.
        await RunAsync(connection, "BEGIN TRANSACTION");
        try
        {
            var claim = await db.Dialect.ClaimAsync(connection, instance, [Tool], 16, Token);
            Assert.Equal(wanted.Order(), claim.Tasks.Select(task => task.TaskId).Order());

            // The rows whose clustered key, which every change of a task locks, is free.
            var unlocked = (await db.Admin.RowsAsync(
                    "SELECT task_id FROM mcptasks.active_tasks WITH (UPDLOCK, ROWLOCK, READPAST, INDEX(1))"))
                .Select(Guid.Parse);

            Assert.Equal(others.Order(), unlocked.Order());
            foreach (var task in others)
            {
                // A move on a connection with a lock timeout.
                await using var leader = await db.OpenAsync(ConnectionPlane.Leader);
                var moved = await db.Dialect.MoveAsync(
                    leader,
                    new MoveRequest(
                        task, TaskTerminalStatus.Cancelled, TaskTerminalReason.None, null, null, null, Hour, Hour),
                    Token);
                Assert.Equal(MoveOutcome.Moved, moved);
            }
        }
        finally
        {
            await RunAsync(connection, "IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION");
        }
    }

    [Fact]
    [Trait("Req", "SQL-002")]
    public async Task Claim_GivenTwoThousandToolNames_ClaimsTheirTasks()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        var task = await db.EnqueueAsync();
        var tools = Enumerable.Range(0, 1_999).Select(i => $"other-{i}").Append(Tool).ToArray();

        // Under the default control statement timeout of 2 s, as an instance claims.
        var claim = await db.ClaimAsync(instance, 16, tools);

        Assert.Equal(task, Assert.Single(claim.Tasks).TaskId);
    }

    [Fact]
    [Trait("Req", "SQL-002")]
    [Trait("Req", "STO-026")]
    public async Task Read_WorkingTaskWithoutAClaimTime_HasNoRunningTime()
    {
        await using var db = await CreateAsync(server);
        var task = await db.ClaimNewAsync(await db.RegisterAsync());
        await db.Admin.ExecuteAsync("UPDATE mcptasks.active_tasks SET claimed_at = NULL");

        Assert.Null(Assert.IsType<ActiveTaskSnapshot>(await db.ReadAsync(task)).RunningTime);
    }

    [Fact]
    [Trait("Req", "SQL-002")]
    public async Task Read_TaskClaimedAfterNow_HasARunningTimeOfZero()
    {
        await using var db = await CreateAsync(server);
        var task = await db.ClaimNewAsync(await db.RegisterAsync());
        await db.SetTimeAsync("active_tasks", "claimed_at", 60);

        Assert.Equal(TimeSpan.Zero, Assert.IsType<ActiveTaskSnapshot>(await db.ReadAsync(task)).RunningTime);
    }

    [Fact]
    [Trait("Req", "SQL-002")]
    [Trait("Req", "SQL-017")]
    public async Task Move_OfATaskWithTimesAfterNow_StoresNoNegativeDuration()
    {
        await using var db = await CreateAsync(server);
        await db.ClaimNewAsync(await db.RegisterAsync());
        var task = Guid.Parse((await db.Admin.RowsAsync("SELECT task_id FROM mcptasks.active_tasks"))[0]);
        // In order (as the claim stores them, SQL-017), both after the clock.
        await db.SetTimeAsync("active_tasks", "created_at", 60);
        await db.SetTimeAsync("active_tasks", "queued_at", 60);
        await db.SetTimeAsync("active_tasks", "claimed_at", 120);

        await db.MoveAsync(task);

        // ended_at is the claim time, the latest of the three: queued 60 s, run 0 s.
        Assert.Equal(0, await db.Admin.ScalarAsync<long>("SELECT run_ms FROM mcptasks.finished_tasks"));
        Assert.InRange(
            await db.Admin.ScalarAsync<long>("SELECT queued_ms FROM mcptasks.finished_tasks"), 59_000, 61_000);
        Assert.InRange(await db.SecondsFromNowAsync("finished_tasks", "ended_at"), 110, 121);
    }

    [Theory]
    [Trait("Req", "SQL-002")]
    [InlineData("Enqueue", "active_tasks")]
    [InlineData("Claim", "active_tasks")]
    [InlineData("Move", "active_tasks")]
    [InlineData("Read", "active_tasks")]
    [InlineData("Heartbeat", "instances")]
    [InlineData("ClaimDelivery", "input_requests")]
    [InlineData("WriteAnswer", "input_requests")]
    [InlineData("Poll", "active_tasks")]
    [InlineData("Statistics", "active_tasks")]
    [InlineData("MarkDead", "instances")]
    [InlineData("Sweep", "active_tasks")]
    [InlineData("Expire", "active_tasks")]
    [InlineData("DeleteDead", "instances")]
    public async Task DialectCall_CancelledWhileTheServerHoldsIt_EndsAsCancelledAndWritesNothing(
        string operation, string table)
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        var task = await db.ClaimNewAsync(instance);
        var request = Guid.NewGuid();
        await db.AskAsync(task, instance, request);
        await db.EnqueueAsync();
        // Long limits, so that only the cancellation ends the call in time.
        await using var services = Services(db.Database.App, configure: options =>
        {
            options.DataStatementTimeout = TimeSpan.FromSeconds(30);
            options.ControlStatementTimeout = TimeSpan.FromSeconds(30);
        });
        var provider = services.GetRequiredService<ITaskStorageProvider>();
        var plane = operation switch
        {
            "Enqueue" or "Move" or "Read" or "WriteAnswer" => ConnectionPlane.Data,
            "Heartbeat" => ConnectionPlane.Heartbeat,
            "Claim" or "ClaimDelivery" or "Poll" or "Statistics" => ConnectionPlane.InstanceLoop,
            _ => ConnectionPlane.Leader,
        };
        await using var connection = await provider.OpenConnectionAsync(plane, Token);
        var before = await StateAsync(db);
        await using var holding = await db.BeginAsync();
        await holding.LockTableAsync(table);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var dialect = provider.Dialect;
        var reaper = new ReaperMoveRequest(500, Hour, Hour);

        var call = Task.Run<object?>(
            async () =>
            {
                var token = cancel.Token;
                switch (operation)
                {
                    case "Enqueue":
                        await dialect.EnqueueAsync(
                            connection,
                            new NewTask(StorageIds.NewTaskId(), "i", "s", "t", "1", new byte[] { 1 }, Hour),
                            token);
                        return null;
                    case "Claim":
                        return await dialect.ClaimAsync(connection, instance, [Tool], 16, token);
                    case "Move":
                        return await dialect.MoveAsync(
                            connection,
                            new MoveRequest(
                                task, TaskTerminalStatus.Cancelled, TaskTerminalReason.None,
                                null, null, null, Hour, Hour),
                            token);
                    case "Read":
                        return await dialect.ReadAsync(connection, task, Issuer, Alice, token);
                    case "Heartbeat":
                        return await dialect.HeartbeatAsync(connection, instance, Lease, 5, token);
                    case "ClaimDelivery":
                        return await dialect.ClaimDeliveryAsync(connection, request, token);
                    case "WriteAnswer":
                        return await dialect.WriteAnswerAsync(
                            connection, task, request, Issuer, Alice, new byte[] { 1 }, token);
                    case "Poll":
                        return await dialect.PollInstanceAsync(connection, instance, token);
                    case "Statistics":
                        return await dialect.ReadAdmissionStatisticsAsync(connection, token);
                    case "MarkDead":
                        return await dialect.MarkDeadInstancesAsync(connection, token);
                    case "Sweep":
                        return await dialect.SweepOrphanedTasksAsync(connection, reaper, token);
                    case "Expire":
                        return await dialect.ExpireTasksAsync(connection, reaper, token);
                    default:
                        return await dialect.DeleteDeadInstancesAsync(connection, token);
                }
            },
            Token);
        await db.Admin.WaitForLockWaiterAsync();
        var clock = Stopwatch.StartNew();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => call.WaitAsync(TimeSpan.FromSeconds(60), Token));
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(8));
        await holding.RollbackAsync();
        Assert.Equal(before, await StateAsync(db));
    }

    [Fact]
    [Trait("Req", "SQL-002")]
    public async Task DialectCall_WithATokenAlreadyCancelled_EndsAsCancelledAndWritesNothing()
    {
        await using var db = await CreateAsync(server);
        await using var connection = await db.OpenAsync();
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => db.Dialect.EnqueueAsync(
                connection,
                new NewTask(StorageIds.NewTaskId(), "i", "s", "t", "1", new byte[] { 1 }, Hour),
                cancel.Token));

        Assert.Equal(0, await db.CountAsync("active_tasks"));
    }

    private static async Task<string> StateAsync(ProviderDatabase db) =>
        string.Join(
            ';',
            await db.Admin.RowsAsync(
                "SELECT CONCAT((SELECT COUNT(*) FROM mcptasks.active_tasks), '|', " +
                "(SELECT COUNT(*) FROM mcptasks.active_tasks WHERE status = 'queued'), '|', " +
                "(SELECT COUNT(*) FROM mcptasks.finished_tasks), '|', " +
                "(SELECT COUNT(*) FROM mcptasks.input_requests WHERE answered_at IS NULL " +
                "AND delivered_at IS NULL), '|', " +
                "(SELECT SUM(claims_15m) FROM mcptasks.instances))"));

    private static async Task RunAsync(System.Data.Common.DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }
}
