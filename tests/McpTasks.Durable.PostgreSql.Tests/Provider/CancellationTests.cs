// Compiled into both provider test projects.
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Extensions.DependencyInjection;

#if SQLSERVER_TESTS
using McpTasks.Durable.SqlServer.Tests.ControlPlane;

namespace McpTasks.Durable.SqlServer.Tests.Provider;
#else
using McpTasks.Durable.PostgreSql.Tests.ControlPlane;

namespace McpTasks.Durable.PostgreSql.Tests.Provider;
#endif

/// <summary>
/// Cancelling a shared statement whose round trip is under way: it is held by a table or row lock of
/// another session, or by a server that falls silent.
/// </summary>
public sealed class CancellationTests(TestServer server) : IServerTests
{
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(3);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "STO-049")]
    [InlineData("CountQueuedTasks", "active_tasks", "Data")]
    [InlineData("ReadOutstandingInputRequests", "input_requests", "Data")]
    [InlineData("UpdateStatus", "active_tasks", "Data")]
    [InlineData("ReadAnswer", "input_requests", "Data")]
    [InlineData("ReadEndedTask", "finished_tasks", "Data")]
    [InlineData("IsLeader", "instances", "Leader")]
    [InlineData("DeleteDueFinishedTasks", "finished_tasks", "Leader")]
    [InlineData("CountDueFinishedTasks", "finished_tasks", "Leader")]
    [InlineData("ReadLiveInstances", "instances", "Leader")]
    [InlineData("ReadUnfinishedTasks", "active_tasks", "Leader")]
    [InlineData("ReadUnfinishedTask", "active_tasks", "Leader")]
    [InlineData("ReadEarliestDeleteAfter", "finished_tasks", "Leader")]
    public async Task SharedStatement_CancelledWhileItsRoundTripWaits_EndsWithItsResult(
        string statement, string table, string planeName)
    {
        await using var db = await ProviderDatabase.CreateAsync(server);
        // A control statement timeout long enough that only the lock holds the statement.
        await using var services = ProviderDatabase.Services(
            db.Database.App,
            configure: options => options.ControlStatementTimeout = TimeSpan.FromSeconds(30));
        var arranged = await ArrangeAsync(db, statement);
        var provider = services.GetRequiredService<ITaskStorageProvider>();
        await using var connection = await provider.OpenConnectionAsync(
            Enum.Parse<ConnectionPlane>(planeName), Token);
        await using var holding = await db.BeginAsync();
        await holding.LockTableAsync(table);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var call = RunAsync(db, connection, statement, arranged, cancel.Token);
        await db.Admin.WaitForLockWaiterAsync();
        await cancel.CancelAsync();
        var first = await Task.WhenAny(call, Task.Delay(TimeSpan.FromMilliseconds(300), Token));
        var interrupted = ReferenceEquals(first, call);
        await holding.RollbackAsync();

        Assert.False(interrupted, "The round trip under way was interrupted.");
        Assert.Equal(arranged.Expected, await call.WaitAsync(TimeSpan.FromSeconds(10), Token));
    }

    [Theory]
    [Trait("Req", "STO-049")]
    [Trait("Req", "STO-056")]
    [Trait("Req", "STO-057")]
    [Trait("Req", "STO-058")]
    [Trait("Req", "STO-059")]
    [InlineData("ReadLiveInstances", "instances")]
    [InlineData("ReadUnfinishedTasks", "active_tasks")]
    [InlineData("ReadUnfinishedTask", "active_tasks")]
    [InlineData("ReadEarliestDeleteAfter", "finished_tasks")]
    public async Task LeaderRead_WithACancelledToken_ThrowsWithoutARoundTrip(string statement, string table)
    {
        await using var db = await ProviderDatabase.CreateAsync(server);
        var arranged = await ArrangeAsync(db, statement);
        await using var connection = await db.OpenAsync(ConnectionPlane.Leader);
        // A round trip would wait for this lock: the call must end without one.
        await using var holding = await db.BeginAsync();
        await holding.LockTableAsync(table);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await cancel.CancelAsync();

        var failure = await Record.ExceptionAsync(
            () => RunAsync(db, connection, statement, arranged, cancel.Token).WaitAsync(TimeSpan.FromSeconds(2), Token));
        await holding.RollbackAsync();

        Assert.IsAssignableFrom<OperationCanceledException>(failure);
    }

    [Fact]
    [Trait("Req", "STO-049")]
    [Trait("Req", "STO-018")]
    public async Task InsertInputRequest_CancelledWhileItsStatementWaits_RollsTheTransactionBack()
    {
        await using var db = await ProviderDatabase.CreateAsync(server);
        var instance = await db.RegisterAsync();
        var task = await db.ClaimNewAsync(instance);
        await using var connection = await db.OpenAsync();
        await using var holding = await db.BeginAsync();
        await holding.LockRowsAsync("active_tasks");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var call = db.Statements.InsertInputRequestAsync(
            connection, task, instance, Guid.NewGuid(), new byte[] { 4 }, "waiting", cancel.Token);
        await db.Admin.WaitForLockWaiterAsync();
        await cancel.CancelAsync();
        var first = await Task.WhenAny(call, Task.Delay(TimeSpan.FromMilliseconds(300), Token));
        var interrupted = ReferenceEquals(first, call);
        await holding.RollbackAsync();

        Assert.False(interrupted, "The round trip under way was interrupted.");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => call.WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.Equal(
            ["working|"],
            await db.Admin.RowsAsync("SELECT status, status_message FROM mcptasks.active_tasks"));
        Assert.Equal(0, await db.CountAsync("input_requests"));
        // The connection is free of the transaction and usable.
        Assert.Equal(0, await db.Statements.CountQueuedTasksAsync(connection, Issuer, Alice, Token));
    }

    [Theory]
    [Trait("Req", "STO-046")]
    [Trait("Req", "STO-049")]
    [InlineData("IsLeader", "instances", "Leader", 2)]
    [InlineData("DeleteDueFinishedTasks", "finished_tasks", "Leader", 2)]
    [InlineData("CountDueFinishedTasks", "finished_tasks", "Leader", 2)]
    [InlineData("CountQueuedTasks", "active_tasks", "Data", 5)]
    public async Task SharedStatement_CancelledWhileTheServerHoldsIt_EndsAtTheStatementTimeout(
        string statement, string table, string planeName, int timeoutSeconds)
    {
        await using var db = await ProviderDatabase.CreateAsync(server);
        var arranged = await ArrangeAsync(db, statement);
        await using var connection = await db.OpenAsync(Enum.Parse<ConnectionPlane>(planeName));
        await using var holding = await db.BeginAsync();
        await holding.LockTableAsync(table);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var clock = Stopwatch.StartNew();

        var call = RunAsync(db, connection, statement, arranged, cancel.Token);
        await db.Admin.WaitForLockWaiterAsync();
        await cancel.CancelAsync();
        var failure = await Record.ExceptionAsync(() => call.WaitAsync(TimeSpan.FromSeconds(30), Token));

        // The driver's failure, not a cancellation. On a control connection the server's limit fires;
        // on a data connection the client may limit the statement as well.
        var driver = Assert.IsAssignableFrom<DbException>(failure);
        if (planeName == "Leader")
        {
            AssertServerLimit(driver);
        }

        // There is no lower bound: the server's timers set when the statement ends, and they can run
        // faster than the test host's clock. The statement must end with the timeout failure (asserted
        // above, it did not return a result). The upper side is timeout + 6 s, below the client-side limit
        // of every case (SQL-014: S + 10 s on a control connection, the command timeout + 10 s on a data
        // connection; PG-013: 13 s at the latest), so a later end means the configured timeout did not fire.
        var timeout = TimeSpan.FromSeconds(timeoutSeconds);
        var upper = timeout + 2 * Margin;
        var elapsed = clock.Elapsed;
        var report = TimingReport.Write(
            nameof(SharedStatement_CancelledWhileTheServerHoldsIt_EndsAtTheStatementTimeout),
            ("statement", statement),
            ("plane", planeName),
            ("timeout_ms", TimingReport.Ms(timeout)),
            ("elapsed_ms", TimingReport.Ms(elapsed)),
            ("bounds", $"<= {TimingReport.Ms(upper)}"));
        Assert.True(elapsed <= upper, report);
    }

    [Theory]
    [Trait("Req", "STO-046")]
    [Trait("Req", "STO-049")]
    [Trait("Req", Req.ControlLimits)]
    [InlineData("IsLeader")]
    [InlineData("DeleteDueFinishedTasks")]
    [InlineData("CountDueFinishedTasks")]
    [Trait("Server", "Own")]
    public async Task ControlStatement_CancelledAgainstASilentServer_EndsWithTheDriversFailureWithinTheClientLimit(
        string statement)
    {
        await using var db = await ProviderDatabase.CreateAsync(server);
        var arranged = await ArrangeAsync(db, statement);
        await using var forwarder = Forwarder(db.Database.App, out var through);
        await using var services = ProviderDatabase.Services(through);
        var provider = services.GetRequiredService<ITaskStorageProvider>();
        await using var connection = await provider.OpenConnectionAsync(ConnectionPlane.Leader, Token);
        forwarder.FallSilent();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var clock = Stopwatch.StartNew();

        var call = RunAsync(db, connection, statement, arranged, cancel.Token);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(200));
        var failure = await Record.ExceptionAsync(() => call.WaitAsync(TimeSpan.FromSeconds(30), Token));
        var ended = clock.Elapsed;
        var limit = SilentControlStatementBound + Margin;

        // SqlClient can hand the caller its InvalidOperationException while another of its threads is
        // still closing the connection, so the close is waited for: within the limit of the call, on
        // the same clock.
        if (failure?.GetType() == typeof(InvalidOperationException))
        {
            while (connection.State == ConnectionState.Open && clock.Elapsed < limit)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10), Token);
            }
        }

        // The driver's failure at its limit: neither a cancellation nor the test's own deadline. It
        // may be an InvalidOperationException only where the driver closed the connection itself.
        Assert.True(
            failure is DbException
                || (failure?.GetType() == typeof(InvalidOperationException)
                    && connection.State != ConnectionState.Open),
            $"Not the driver's failure (connection {connection.State}): {failure}");
        Assert.InRange(ended, TimeSpan.FromSeconds(1.5), limit);
    }

    /// <summary>The rows a statement needs, and what it returns over them.</summary>
    private sealed record Arranged(Guid Instance, Guid TaskId, Guid RequestId, object Expected);

    private static async Task<Arranged> ArrangeAsync(ProviderDatabase db, string statement)
    {
        var instance = await db.RegisterAsync();
        var taskId = Guid.Empty;
        var requestId = Guid.NewGuid();
        object expected;
        switch (statement)
        {
            case "CountQueuedTasks":
                await db.EnqueueAsync();
                await db.EnqueueAsync();
                expected = 2;
                break;
            case "ReadOutstandingInputRequests":
                taskId = await db.ClaimNewAsync(instance);
                Assert.True(await db.AskAsync(taskId, instance, requestId));
                expected = 1;
                break;
            case "UpdateStatus":
                taskId = await db.ClaimNewAsync(instance);
                expected = true;
                break;
            case "ReadAnswer":
                taskId = await db.ClaimNewAsync(instance);
                Assert.True(await db.AskAsync(taskId, instance, requestId));
                await db.AnswerAsync(taskId, requestId, answer: 7);
                // An answer is read after its delivery claim (STO-019).
                await using (var delivery = await db.OpenAsync())
                {
                    Assert.Equal(
                        DeliveryClaimOutcome.Claimed,
                        await db.Dialect.ClaimDeliveryAsync(delivery, requestId, Token));
                }

                expected = "07";
                break;
            case "ReadEndedTask":
                taskId = await db.ClaimNewAsync(instance);
                await db.MoveAsync(taskId);
                expected = Tool;
                break;
            case "IsLeader":
                expected = true;
                break;
            case "DeleteDueFinishedTasks":
                await db.InsertFinishedAsync(-60, 3);
                expected = 3;
                break;
            case "CountDueFinishedTasks":
                await db.InsertFinishedAsync(-60, 3);
                expected = 3L;
                break;
            case "ReadLiveInstances":
                expected = 1;
                break;
            case "ReadUnfinishedTasks":
                await db.EnqueueAsync();
                await db.EnqueueAsync();
                expected = 2;
                break;
            case "ReadUnfinishedTask":
                taskId = await db.EnqueueAsync();
                expected = Tool;
                break;
            case "ReadEarliestDeleteAfter":
                await db.InsertFinishedAsync(-60);
                expected = true;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(statement));
        }

        return new Arranged(instance, taskId, requestId, expected);
    }

    private static async Task<object> RunAsync(
        ProviderDatabase db,
        DbConnection connection,
        string statement,
        Arranged rows,
        CancellationToken token) => statement switch
    {
        "CountQueuedTasks" => await db.Statements.CountQueuedTasksAsync(connection, Issuer, Alice, token),
        "ReadOutstandingInputRequests" => (await db.Statements.ReadOutstandingInputRequestsAsync(
            connection, rows.TaskId, Issuer, Alice, token)).Count,
        "UpdateStatus" => await db.Statements.UpdateStatusAsync(
            connection, rows.TaskId, rows.Instance, null, "busy", token),
        "ReadAnswer" => Convert.ToHexString(
            (await db.Statements.ReadAnswerAsync(connection, rows.RequestId, token))!.Value.Span),
        "ReadEndedTask" => (await db.Statements.ReadEndedTaskAsync(connection, rows.TaskId, token))!.ToolName,
        "IsLeader" => await db.Control.IsLeaderAsync(connection, rows.Instance, token),
        "DeleteDueFinishedTasks" => await db.Control.DeleteDueFinishedTasksAsync(connection, 100, token),
        "CountDueFinishedTasks" => await db.Control.CountDueFinishedTasksAsync(connection, token),
        "ReadLiveInstances" => (await db.Control.ReadLiveInstancesAsync(connection, token)).Instances.Count,
        "ReadUnfinishedTasks" => (await db.Control.ReadUnfinishedTasksAsync(connection, null, 10, token)).Tasks.Count,
        "ReadUnfinishedTask" => (await db.Control.ReadUnfinishedTaskAsync(connection, rows.TaskId, token))!.ToolName,
        "ReadEarliestDeleteAfter" => (await db.Control.ReadEarliestDeleteAfterAsync(connection, token)).DeleteAfter.HasValue,
        _ => throw new ArgumentOutOfRangeException(nameof(statement)),
    };
}
