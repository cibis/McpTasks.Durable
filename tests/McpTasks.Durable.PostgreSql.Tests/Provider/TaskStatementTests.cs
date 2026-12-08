// Compiled into both provider test projects.
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;

#if SQLSERVER_TESTS
namespace McpTasks.Durable.SqlServer.Tests.Provider;
#else
namespace McpTasks.Durable.PostgreSql.Tests.Provider;
#endif

/// <summary>The move, the read and the shared statements of one task.</summary>
public sealed class TaskStatementTests(TestServer server) : IServerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "STO-010")]
    [Trait("Req", "STO-011")]
    public async Task Move_OfAnEndedTask_ReportsAlreadyEndedAndWritesNothing()
    {
        await using var db = await CreateAsync(server);
        var task = await db.EnqueueAsync();

        var first = await db.MoveAsync(task, TaskTerminalStatus.Cancelled);
        var second = await db.MoveAsync(task, result: [9]);

        Assert.Equal((MoveOutcome.Moved, MoveOutcome.AlreadyEnded), (first, second));
        Assert.Equal(0, await db.CountAsync("active_tasks"));
        Assert.Equal(
            ["cancelled|"],
            await db.Admin.RowsAsync("SELECT status, result FROM mcptasks.finished_tasks"));
    }

    [Fact]
    [Trait("Req", "STO-012")]
    public async Task Move_OwnerVariantByAnotherInstance_ChangesNothing()
    {
        await using var db = await CreateAsync(server);
        var owner = await db.RegisterAsync();
        var task = await db.ClaimNewAsync(owner);

        var outcome = await db.MoveAsync(task, owner: StorageIds.NewInstanceId());

        Assert.Equal(MoveOutcome.AlreadyEnded, outcome);
        Assert.Equal((1L, 0L), (await db.CountAsync("active_tasks"), await db.CountAsync("finished_tasks")));
        Assert.Equal(MoveOutcome.Moved, await db.MoveAsync(task, owner: owner));
    }

    [Theory]
    [Trait("Req", "STO-013")]
    [InlineData(7200, 3600, 7200)]
    [InlineData(3600, 10800, 10800)]
    public async Task Move_OfAClaimedTask_SetsTimingsAndExpiryFromTheDatabaseClock(
        int ttlSeconds, int retentionSeconds, int keptSeconds)
    {
        await using var db = await CreateAsync(server);
        var owner = await db.RegisterAsync();
        var task = await db.ClaimNewAsync(owner);
        Assert.True(await db.AskAsync(task, owner, Guid.NewGuid()));
        await db.SetTimeAsync("active_tasks", "queued_at", -100);
        await db.SetTimeAsync("active_tasks", "claimed_at", -40);
        var expiresAt = await db.Admin.ScalarAsync<DateTime>("SELECT expires_at FROM mcptasks.active_tasks");

        await db.MoveAsync(
            task,
            result: [7, 8],
            message: "done",
            ttl: TimeSpan.FromSeconds(ttlSeconds),
            retention: TimeSpan.FromSeconds(retentionSeconds));

        Assert.InRange(
            await db.Admin.ScalarAsync<long>("SELECT queued_ms FROM mcptasks.finished_tasks"), 59_900, 60_100);
        Assert.InRange(
            await db.Admin.ScalarAsync<long>("SELECT run_ms FROM mcptasks.finished_tasks"), 40_000, 50_000);
        var endedOffset = await db.SecondsFromNowAsync("finished_tasks", "ended_at");
        Assert.True(endedOffset is >= -10 and <= 5, $"ended_at is {endedOffset} s from now, expected -10 .. 5");
        Assert.Equal(
            expiresAt,
            await db.Admin.ScalarAsync<DateTime>("SELECT result_expires_at FROM mcptasks.finished_tasks"));
        Assert.Equal(
            keptSeconds, await db.SecondsBetweenAsync("finished_tasks", "ended_at", "delete_after"), 0.01);
        Assert.Equal(
            "done", await db.Admin.ScalarAsync<string>("SELECT status_message FROM mcptasks.finished_tasks"));
        Assert.Equal(
            new byte[] { 7, 8 }, await db.Admin.ScalarAsync<byte[]>("SELECT result FROM mcptasks.finished_tasks"));
        Assert.Equal(0, await db.CountAsync("input_requests"));
    }

    [Theory]
    [Trait("Req", "STO-013")]
    [Trait("Req", "STO-015")]
    [InlineData(TaskTerminalStatus.Completed, TaskTerminalReason.None)]
    [InlineData(TaskTerminalStatus.Cancelled, TaskTerminalReason.None)]
    // Only the reaper's TTL step extends the lifetime, not another move with that reason's neighbours.
    [InlineData(TaskTerminalStatus.Failed, TaskTerminalReason.ToolError)]
    public async Task Move_OfATaskPastItsExpiry_KeepsTheExpiryAndTheTaskIsUnreadable(
        TaskTerminalStatus status, TaskTerminalReason reason)
    {
        await using var db = await CreateAsync(server);
        var task = await db.EnqueueAsync();
        await db.SetTimeAsync("active_tasks", "expires_at", -60);
        var expiresAt = await db.Admin.ScalarAsync<DateTime>("SELECT expires_at FROM mcptasks.active_tasks");

        Assert.Equal(MoveOutcome.Moved, await db.MoveAsync(task, status, reason));

        Assert.Equal(
            expiresAt,
            await db.Admin.ScalarAsync<DateTime>("SELECT result_expires_at FROM mcptasks.finished_tasks"));
        Assert.Null(await db.ReadAsync(task));
    }

    [Fact]
    [Trait("Req", "STO-013")]
    public async Task Move_OfAQueuedTask_HasNoRunTime()
    {
        await using var db = await CreateAsync(server);
        var task = await db.EnqueueAsync();
        await db.SetTimeAsync("active_tasks", "queued_at", -30);

        await db.MoveAsync(task, TaskTerminalStatus.Cancelled);

        Assert.Equal(1, await db.CountAsync("finished_tasks", "run_ms IS NULL"));
        Assert.InRange(
            await db.Admin.ScalarAsync<long>("SELECT queued_ms FROM mcptasks.finished_tasks"), 30_000, 40_000);
    }

    [Fact]
    [Trait("Req", "STO-015")]
    [Trait("Req", "STO-026")]
    [Trait("Req", "STO-025")]
    public async Task Read_QueuedTask_GivesItsTimesAndNoRunningTime()
    {
        await using var db = await CreateAsync(server);
        var task = await db.EnqueueAsync(ttl: TimeSpan.FromMinutes(30));

        var read = Assert.IsType<ActiveTaskSnapshot>(await db.ReadAsync(task));

        Assert.Equal(ActiveTaskStatus.Queued, read.Row.Status);
        Assert.Null(read.RunningTime);
        Assert.Equal(TimeSpan.FromMinutes(30), read.Ttl);
        Assert.Equal(read.CreatedAt, read.LastUpdatedAt);
    }

    [Fact]
    [Trait("Req", "STO-026")]
    [Trait("Req", "STO-016")]
    public async Task Read_ClaimedTask_GivesItsRunningTimeOnTheDatabaseClock()
    {
        await using var db = await CreateAsync(server);
        var task = await db.ClaimNewAsync(await db.RegisterAsync());
        await db.SetTimeAsync("active_tasks", "claimed_at", -500);

        var read = Assert.IsType<ActiveTaskSnapshot>(await db.ReadAsync(task));

        Assert.InRange(read.RunningTime!.Value, TimeSpan.FromSeconds(500), TimeSpan.FromSeconds(520));
    }

    [Theory]
    [Trait("Req", "STO-015")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_ByAnotherOwner_FindsNothing(bool finished)
    {
        await using var db = await CreateAsync(server);
        var task = await db.EnqueueAsync();
        if (finished)
        {
            await db.MoveAsync(task);
        }

        Assert.Null(await db.ReadAsync(task, Bob));
        Assert.Null(await db.ReadAsync(task, Alice, "https://other.test"));
        Assert.NotNull(await db.ReadAsync(task));
    }

    [Fact]
    [Trait("Req", "STO-015")]
    [Trait("Req", "STO-021")]
    public async Task Read_FinishedTask_GivesTheResultAndItsRemainingLifetime()
    {
        await using var db = await CreateAsync(server);
        var task = await db.EnqueueAsync();
        await db.MoveAsync(task, result: [7]);
        await db.SetTimeAsync("finished_tasks", "result_expires_at", 300);

        var read = Assert.IsType<FinishedTaskSnapshot>(await db.ReadAsync(task));

        Assert.Equal(TaskTerminalStatus.Completed, read.Row.Status);
        Assert.Equal(new byte[] { 7 }, read.Row.Result!.Value.ToArray());
        Assert.InRange(read.ResultLifetimeRemaining!.Value, TimeSpan.FromSeconds(280), TimeSpan.FromSeconds(305));
    }

    [Fact]
    [Trait("Req", "STO-015")]
    [Trait("Req", "STO-016")]
    public async Task Read_FinishedTaskPastItsResultExpiry_FindsNothing()
    {
        await using var db = await CreateAsync(server);
        var task = await db.EnqueueAsync();
        await db.MoveAsync(task);
        await db.SetTimeAsync("finished_tasks", "result_expires_at", -1);

        Assert.Null(await db.ReadAsync(task));
    }

    [Fact]
    [Trait("Req", "STO-017")]
    public async Task UpdateStatus_ByTheOwnerAndByAnother_ChangesOnlyForTheOwner()
    {
        await using var db = await CreateAsync(server);
        var owner = await db.RegisterAsync();
        var task = await db.ClaimNewAsync(owner);
        await using var connection = await db.OpenAsync();

        var owned = await db.Statements.UpdateStatusAsync(connection, task, owner, null, "half way", Token);
        var foreign = await db.Statements.UpdateStatusAsync(
            connection, task, StorageIds.NewInstanceId(), null, "not mine", Token);

        Assert.Equal((true, false), (owned, foreign));
        Assert.Equal(
            ["working|half way"],
            await db.Admin.RowsAsync("SELECT status, status_message FROM mcptasks.active_tasks"));
    }

    [Fact]
    [Trait("Req", "STO-018")]
    public async Task InsertInputRequest_ByTheOwner_SetsInputRequiredWithTheMessage()
    {
        await using var db = await CreateAsync(server);
        var owner = await db.RegisterAsync();
        var task = await db.ClaimNewAsync(owner);

        Assert.True(await db.AskAsync(task, owner, Guid.NewGuid(), "need a name"));

        Assert.Equal(
            ["input_required|need a name"],
            await db.Admin.RowsAsync("SELECT status, status_message FROM mcptasks.active_tasks"));
        Assert.Equal(1, await db.CountAsync("input_requests"));
    }

    [Fact]
    [Trait("Req", "STO-018")]
    public async Task InsertInputRequest_ByAnotherInstance_ChangesNothingAndSaysSo()
    {
        await using var db = await CreateAsync(server);
        var task = await db.ClaimNewAsync(await db.RegisterAsync());

        Assert.False(await db.AskAsync(task, StorageIds.NewInstanceId(), Guid.NewGuid()));

        Assert.Equal(
            ["working|"],
            await db.Admin.RowsAsync("SELECT status, status_message FROM mcptasks.active_tasks"));
        Assert.Equal(0, await db.CountAsync("input_requests"));
    }

    [Fact]
    [Trait("Req", "STO-024")]
    public async Task Reader_InputRequiredTask_ReturnsEveryUnansweredRequest()
    {
        await using var db = await CreateAsync(server);
        var owner = await db.RegisterAsync();
        var task = await db.ClaimNewAsync(owner);
        Guid answered = Guid.NewGuid(), open = Guid.NewGuid(), alsoOpen = Guid.NewGuid();
        foreach (var request in new[] { answered, open, alsoOpen })
        {
            Assert.True(await db.AskAsync(task, owner, request));
        }

        await db.AnswerAsync(task, answered);

        var read = Assert.IsType<ActiveTaskSnapshot>(await db.Reader.GetAsync(task, Issuer, Alice, Token));

        Assert.Equal(
            new[] { open, alsoOpen }.Order(),
            read.InputRequests.Select(request => request.RequestId).Order());
        Assert.All(read.InputRequests, request => Assert.Equal(new byte[] { 4 }, request.Request.ToArray()));
    }

    [Fact]
    [Trait("Req", "STO-024")]
    public async Task ReadOutstandingInputRequests_ByAnotherOwner_ReturnsNone()
    {
        await using var db = await CreateAsync(server);
        var owner = await db.RegisterAsync();
        var task = await db.ClaimNewAsync(owner);
        await db.AskAsync(task, owner, Guid.NewGuid());
        await using var connection = await db.OpenAsync();

        Assert.Empty(await db.Statements.ReadOutstandingInputRequestsAsync(connection, task, Issuer, Bob, Token));
        Assert.Single(
            await db.Statements.ReadOutstandingInputRequestsAsync(connection, task, Issuer, Alice, Token));
    }

    [Fact]
    [Trait("Req", Req.Dialect)]
    public async Task WriteAnswer_FirstRepeatAndForeignOwner_ReportEachOutcome()
    {
        await using var db = await CreateAsync(server);
        var owner = await db.RegisterAsync();
        var task = await db.ClaimNewAsync(owner);
        var request = Guid.NewGuid();
        await db.AskAsync(task, owner, request);

        Assert.Equal(AnswerWriteOutcome.TaskNotActive, await db.AnswerAsync(task, request, Bob));
        Assert.Equal(AnswerWriteOutcome.Written, await db.AnswerAsync(task, request, answer: 5));
        Assert.Equal(AnswerWriteOutcome.AlreadyAnswered, await db.AnswerAsync(task, request, answer: 6));
        await db.MoveAsync(task, TaskTerminalStatus.Cancelled);
        Assert.Equal(AnswerWriteOutcome.TaskNotActive, await db.AnswerAsync(task, request));
    }

    [Fact]
    [Trait("Req", Req.Dialect)]
    public async Task WriteAnswer_MeetingTheEndOfItsTask_ReportsTaskNotActive()
    {
        await using var db = await CreateAsync(server);
        var owner = await db.RegisterAsync();
        var task = await db.ClaimNewAsync(owner);
        var request = Guid.NewGuid();
        await db.AskAsync(task, owner, request);
        await using var mover = await db.OpenAsync();
        // Said in SQL, so that the dialect's own command belongs to the transaction on either driver.
        await RunAsync(mover, "BEGIN TRANSACTION");
        await db.Dialect.MoveAsync(
            mover,
            new MoveRequest(
                task, TaskTerminalStatus.Cancelled, TaskTerminalReason.None, null, null, null, Hour, Hour),
            Token);

        var answer = db.AnswerAsync(task, request);
        await db.Admin.WaitForLockWaiterAsync();
        await RunAsync(mover, "COMMIT TRANSACTION");

        Assert.Equal(AnswerWriteOutcome.TaskNotActive, await answer);
    }

    [Fact]
    [Trait("Req", "STO-019")]
    [Trait("Req", "STO-030")]
    public async Task DeliveryClaim_Twice_IsWonOnceAndTheAnswerIsThenReadable()
    {
        await using var db = await CreateAsync(server);
        var owner = await db.RegisterAsync();
        var task = await db.ClaimNewAsync(owner);
        var request = Guid.NewGuid();
        await db.AskAsync(task, owner, request);
        await db.AnswerAsync(task, request, answer: 42);
        await using var connection = await db.OpenAsync(ConnectionPlane.InstanceLoop);

        var first = await db.Dialect.ClaimDeliveryAsync(connection, request, Token);
        var second = await db.Dialect.ClaimDeliveryAsync(connection, request, Token);
        await using var data = await db.OpenAsync();
        var answer = await db.Statements.ReadAnswerAsync(data, request, Token);

        Assert.Equal(
            (DeliveryClaimOutcome.Claimed, DeliveryClaimOutcome.AlreadyDelivered), (first, second));
        Assert.Equal(new byte[] { 42 }, answer!.Value.ToArray());
    }

    [Fact]
    [Trait("Req", "STO-030")]
    public async Task Poll_OfAnInstance_ReturnsItsTasksWithAnswersNotYetDelivered()
    {
        await using var db = await CreateAsync(server);
        var me = await db.RegisterAsync();
        var asking = await db.ClaimNewAsync(me);
        var working = await db.ClaimNewAsync(me);
        await db.ClaimNewAsync(await db.RegisterAsync());
        Guid pending = Guid.NewGuid(), unanswered = Guid.NewGuid();
        await db.AskAsync(asking, me, pending);
        await db.AskAsync(asking, me, unanswered);
        await db.AnswerAsync(asking, pending);
        await using var connection = await db.OpenAsync(ConnectionPlane.InstanceLoop);

        var rows = await db.Dialect.PollInstanceAsync(connection, me, Token);

        Assert.Equal(
            new[] { new InstancePollRow(asking, pending), new InstancePollRow(working, null) }
                .OrderBy(row => row.TaskId),
            rows.OrderBy(row => row.TaskId));
    }

    [Theory]
    [Trait("Req", "STO-019")]
    [InlineData(60)]
    [InlineData(-60)]
    public async Task ReadEndedTask_AfterTheMove_ReturnsItEvenPastTheResultExpiry(int secondsToExpiry)
    {
        await using var db = await CreateAsync(server);
        var task = await db.ClaimNewAsync(await db.RegisterAsync());
        await db.MoveAsync(task);
        await db.SetTimeAsync("finished_tasks", "result_expires_at", secondsToExpiry);
        await using var connection = await db.OpenAsync();

        var ended = await db.Statements.ReadEndedTaskAsync(connection, task, Token);

        Assert.NotNull(ended);
        Assert.Equal((Issuer, Alice, Tool), (ended.OwnerIssuer, ended.OwnerSubject, ended.ToolName));
        Assert.NotNull(ended.RunDuration);
    }

    [Fact]
    [Trait("Req", "STO-027")]
    public async Task CountQueuedTasks_OfOneOwner_CountsOnlyItsQueuedTasks()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        await db.ClaimNewAsync(instance);
        await db.MoveAsync(await db.EnqueueAsync());
        await db.EnqueueAsync();
        await db.EnqueueAsync();
        await db.EnqueueAsync(Bob);
        await db.EnqueueAsync(Alice, issuer: "https://other.test");
        await using var connection = await db.OpenAsync();

        Assert.Equal(2, await db.Statements.CountQueuedTasksAsync(connection, Issuer, Alice, Token));
    }

    private static async Task RunAsync(System.Data.Common.DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }
}
