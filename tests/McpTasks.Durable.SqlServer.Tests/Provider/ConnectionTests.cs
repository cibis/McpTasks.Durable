using System.Data.Common;
using System.Diagnostics;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.SqlServer.Tests.Provider;

/// <summary>The connection planes: session settings, names, pools and limits.</summary>
public sealed class ConnectionTests(SqlServerServer server) : IServerTests
{
    private const string SessionSettings =
        "SELECT CONCAT(CASE WHEN (@@OPTIONS & 16384) <> 0 THEN 'abort' ELSE 'no-abort' END, '|', " +
        "transaction_isolation_level, '|', lock_timeout, '|', deadlock_priority) " +
        "FROM sys.dm_exec_sessions WHERE session_id = @@SPID";

    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(3);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "SQL-006")]
    [InlineData("Data")]
    [InlineData("Heartbeat")]
    [InlineData("InstanceLoop")]
    [InlineData("Leader")]
    public async Task Connection_OfEachPlane_AbortsOnErrorAndReadsCommitted(string planeName)
    {
        var database = await server.CreateDatabaseAsync();
        await using var services = Services(database.App);
        await using var connection = await OpenAsync(services, Plane(planeName));

        var settings = (await TextAsync(connection, SessionSettings)).Split('|');

        // 2 is read committed.
        Assert.Equal(("abort", "2"), (settings[0], settings[1]));
    }

    [Theory]
    [Trait("Req", "SQL-006")]
    [Trait("Req", "STO-032")]
    [InlineData("Heartbeat", null, 2000, 2)]
    [InlineData("InstanceLoop", null, 2000, 2)]
    [InlineData("Leader", null, 2000, 2)]
    [InlineData("Heartbeat", 3.5, 3500, 4)]
    [InlineData("Leader", 3.5, 3500, 4)]
    public async Task ControlConnection_WithTheControlTimeout_LimitsLocksAndCommandsAndWinsDeadlocks(
        string planeName, double? configured, int lockTimeout, int commandTimeout)
    {
        var database = await server.CreateDatabaseAsync();
        await using var services = Services(database.App, configure: options =>
        {
            if (configured is { } seconds)
            {
                options.ControlStatementTimeout = TimeSpan.FromSeconds(seconds);
            }
        });
        await using var connection = await OpenAsync(services, Plane(planeName));
        await using var command = connection.CreateCommand();

        // Deadlock priority 5 is HIGH.
        Assert.Equal($"abort|2|{lockTimeout}|5", await TextAsync(connection, SessionSettings));
        Assert.Equal(commandTimeout, command.CommandTimeout);
    }

    [Theory]
    [Trait("Req", "SQL-006")]
    [Trait("Req", "STO-032")]
    [InlineData("Data", null, 5)]
    [InlineData("Data", 7.2, 8)]
    [InlineData("Data", 5.0, 5)]
    [InlineData("Leader", 7.2, 8)]
    public async Task Connection_WithACommandTimeoutInItsConnectionString_UsesTheOptionRoundedUp(
        string planeName, double? configured, int expected)
    {
        var plane = Plane(planeName);
        var database = await server.CreateDatabaseAsync();
        await using var services = Services(database.App + ";Command Timeout=11", configure: options =>
        {
            if (configured is { } seconds)
            {
                if (plane == ConnectionPlane.Data)
                {
                    options.DataStatementTimeout = TimeSpan.FromSeconds(seconds);
                }
                else
                {
                    options.ControlStatementTimeout = TimeSpan.FromSeconds(seconds);
                }
            }
        });
        await using var connection = await OpenAsync(services, plane);
        await using var command = connection.CreateCommand();

        Assert.Equal(expected, command.CommandTimeout);
    }

    [Theory]
    [Trait("Req", "SQL-006")]
    [InlineData("Data")]
    [InlineData("InstanceLoop")]
    [InlineData("Leader")]
    public async Task Connection_ReusedByThePool_HasItsSettingsAgain(string planeName)
    {
        var plane = Plane(planeName);
        var database = await server.CreateDatabaseAsync();
        await using var services = Services(database.App, configure: options => options.MainPoolMax = 1);
        string first;
        int session;
        await using (var connection = await OpenAsync(services, plane))
        {
            first = await TextAsync(connection, SessionSettings);
            session = ((SqlConnection)connection).ServerProcessId;
            await TextAsync(
                connection,
                "SET XACT_ABORT OFF; SET TRANSACTION ISOLATION LEVEL SERIALIZABLE; " +
                "SET LOCK_TIMEOUT 99; SET DEADLOCK_PRIORITY LOW; SELECT 'changed'");
        }

        await using var again = await OpenAsync(services, plane);
        var second = await TextAsync(again, SessionSettings);

        // The pool handed out the same session.
        Assert.Equal(session, ((SqlConnection)again).ServerProcessId);
        if (plane == ConnectionPlane.Data)
        {
            Assert.StartsWith("abort|2|", second, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(first, second);
            Assert.Equal("abort|2|2000|5", second);
        }
    }

    [Theory]
    [Trait("Req", "SQL-007")]
    [InlineData("Heartbeat", "mcptasks-heartbeat", "orders")]
    [InlineData("InstanceLoop", "mcptasks-instance-loop", "orders")]
    [InlineData("Leader", "mcptasks-leader", "orders")]
    [InlineData("Heartbeat", "mcptasks-heartbeat", null)]
    [InlineData("InstanceLoop", "mcptasks-instance-loop", null)]
    [InlineData("Leader", "mcptasks-leader", null)]
    public async Task ControlConnection_ApplicationName_IsTheConfiguredOneWithThePlane(
        string planeName, string suffix, string? configured)
    {
        var database = await server.CreateDatabaseAsync();
        await using var services = Services(
            configured is null ? database.App : $"{database.App};Application Name={configured}");
        await using var connection = await OpenAsync(services, Plane(planeName));

        Assert.Equal($"{configured ?? "McpTasks"} ({suffix})", await TextAsync(connection, "SELECT APP_NAME()"));
    }

    [Theory]
    [Trait("Req", "SQL-007")]
    [InlineData("Heartbeat", "mcptasks-heartbeat")]
    [InlineData("InstanceLoop", "mcptasks-instance-loop")]
    [InlineData("Leader", "mcptasks-leader")]
    public async Task ControlConnection_WithAnApplicationNameOf128Characters_CutsItAndKeepsThePlane(
        string planeName, string suffix)
    {
        var database = await server.CreateDatabaseAsync();
        await using var services = Services($"{database.App};Application Name={new string('a', 128)}");
        await using var connection = await OpenAsync(services, Plane(planeName));

        var ending = $" ({suffix})";
        Assert.Equal(new string('a', 128 - ending.Length) + ending, await TextAsync(connection, "SELECT APP_NAME()"));
    }

    [Theory]
    [Trait("Req", "SQL-008")]
    [InlineData("")]
    [InlineData(";Max Pool Size=50;Min Pool Size=10")]
    [InlineData(";Max Pool Size=1;Pooling=false")]
    public async Task DataConnection_PoolSettings_ComeFromMainPoolMax(string configured)
    {
        var database = await server.CreateDatabaseAsync();
        await using var services = Services(
            database.App + configured, configure: options => options.MainPoolMax = 3);
        await using var connection = await OpenAsync(services, ConnectionPlane.Data);

        var settings = new SqlConnectionStringBuilder(connection.ConnectionString);

        Assert.Equal((true, 3), (settings.Pooling, settings.MaxPoolSize));
        Assert.InRange(settings.MinPoolSize, 0, 3);
        if (configured.Contains("Min Pool Size", StringComparison.Ordinal))
        {
            Assert.Equal(3, settings.MinPoolSize);
        }
    }

    [Fact]
    [Trait("Req", "SQL-008")]
    [Trait("Req", "SQL-007")]
    [Trait("Req", "STO-032")]
    public async Task DataPlane_PastMainPoolMax_WaitsAndTheControlPlanesStillOpen()
    {
        var database = await server.CreateDatabaseAsync();
        await using var services = Services(
            database.App + ";Max Pool Size=50", configure: options => options.MainPoolMax = 2);
        await using var first = await OpenAsync(services, ConnectionPlane.Data);
        await using var second = await OpenAsync(services, ConnectionPlane.Data);

        var third = OpenAsync(services, ConnectionPlane.Data).AsTask();

        await AssertPendingAsync(third);
        foreach (var plane in new[] { ConnectionPlane.Heartbeat, ConnectionPlane.InstanceLoop, ConnectionPlane.Leader })
        {
            await using var control = await OpenAsync(services, plane).AsTask().WaitAsync(Margin, Token);
        }

        await first.DisposeAsync();
        await using var opened = await third.WaitAsync(TimeSpan.FromSeconds(10), Token);
    }

    [Theory]
    [Trait("Req", "SQL-013")]
    [InlineData("InstanceLoop")]
    [InlineData("Leader")]
    public async Task SingleConnectionPlane_SecondOpen_WaitsUntilTheFirstIsDisposed(string planeName)
    {
        var plane = Plane(planeName);
        await using var db = await CreateAsync(server);
        await using var first = await db.OpenAsync(plane);

        var second = db.OpenAsync(plane).AsTask();

        await AssertPendingAsync(second);
        await first.DisposeAsync();
        await using var opened = await second.WaitAsync(TimeSpan.FromSeconds(10), Token);
    }

    [Theory]
    [Trait("Req", "SQL-013")]
    [InlineData("InstanceLoop")]
    [InlineData("Leader")]
    // Own: external mode forces Connect Timeout >= 60 s, which replaces the default under test.
    [Trait("Server", "Own")]
    public async Task SingleConnectionPlane_SecondOpenWhileTheFirstStaysOpen_FailsAfterTheConnectTimeout(
        string planeName)
    {
        var plane = Plane(planeName);
        await using var db = await CreateAsync(server);
        await using var first = await db.OpenAsync(plane);
        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<Exception>(
            () => db.OpenAsync(plane).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Token));

        // The connect timeout is the control statement timeout of 2 s plus 3 s (SQL-014).
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(5) + Margin);
    }

    [Fact]
    [Trait("Req", "SQL-013")]
    [Trait("Req", "STO-032")]
    public async Task HeartbeatConnection_Disposed_IsClosedAtTheServer()
    {
        await using var db = await CreateAsync(server);
        var connection = db.Provider.OpenHeartbeatConnection();
        var session = ((SqlConnection)connection).ServerProcessId;
        var open =
            $"SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE session_id = {session} " +
            "AND database_id = DB_ID() AND program_name LIKE '%(mcptasks-heartbeat)'";
        Assert.Equal(1, await db.Admin.ScalarAsync<int>(open));
        Assert.False(new SqlConnectionStringBuilder(connection.ConnectionString).Pooling);

        await connection.DisposeAsync();

        // A pooled connection would keep its session.
        await EventuallyAsync(async () => await db.Admin.ScalarAsync<int>(open) == 0, "the session to end");
    }

    [Theory]
    [Trait("Req", "SQL-013")]
    [InlineData("Heartbeat")]
    [InlineData("InstanceLoop")]
    [InlineData("Leader")]
    [Trait("Server", "Own")]
    public async Task ControlPlane_AfterFailedOpens_OpensAsSoonAsTheDatabaseIsThere(string planeName)
    {
        var plane = Plane(planeName);
        await server.StartAsync();
        var name = $"late_{Guid.NewGuid():N}";
        await using var services = Services(server.Admin(name));
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await Assert.ThrowsAnyAsync<Exception>(async () => await OpenAsync(services, plane));
        }

        await server.ExecuteAloneAsync("master", $"CREATE DATABASE {name}");

        await using var connection = await OpenAsync(services, plane);
        Assert.Equal(System.Data.ConnectionState.Open, connection.State);
    }

    [Theory]
    [Trait("Req", "SQL-014")]
    [Trait("Req", "STO-046")]
    [InlineData(2.0, 2, 5)]
    [InlineData(3.5, 4, 7)]
    // Own: external mode forces Connect Timeout >= 60 s, which replaces the default under test.
    [Trait("Server", "Own")]
    public async Task ControlConnection_Defaults_LimitTheClientFromTheStatementTimeout(
        double statementSeconds, int command, int connect)
    {
        var database = await server.CreateDatabaseAsync();
        await using var services = Services(
            database.App,
            configure: options => options.ControlStatementTimeout = TimeSpan.FromSeconds(statementSeconds));
        foreach (var plane in new[] { ConnectionPlane.Heartbeat, ConnectionPlane.InstanceLoop, ConnectionPlane.Leader })
        {
            await using var connection = await OpenAsync(services, plane);
            var settings = new SqlConnectionStringBuilder(connection.ConnectionString);
            await using var statement = connection.CreateCommand();

            Assert.Equal(
                (command, connect, 0),
                (statement.CommandTimeout, settings.ConnectTimeout, settings.ConnectRetryCount));
        }
    }

    [Theory]
    [Trait("Req", "SQL-014")]
    [Trait("Req", "STO-046")]
    [InlineData("Heartbeat")]
    [InlineData("InstanceLoop")]
    [InlineData("Leader")]
    public async Task ControlConnection_WithConnectSettingsNamedByTheUser_KeepsThem(string planeName)
    {
        var database = await server.CreateDatabaseAsync();
        await using var services = Services(
            database.App + ";Connect Timeout=9;ConnectRetryCount=2;Command Timeout=11");
        await using var connection = await OpenAsync(services, Plane(planeName));
        var settings = new SqlConnectionStringBuilder(connection.ConnectionString);
        await using var statement = connection.CreateCommand();

        // The command timeout always comes from the option.
        Assert.Equal(
            (9, 2, 2), (settings.ConnectTimeout, settings.ConnectRetryCount, statement.CommandTimeout));
    }

    [Theory]
    [Trait("Req", "SQL-014")]
    [Trait("Req", "STO-046")]
    [InlineData("Heartbeat")]
    [InlineData("InstanceLoop")]
    [InlineData("Leader")]
    public async Task ControlStatement_RunningTooLong_EndsAtTheStatementTimeout(string planeName)
    {
        await using var db = await CreateAsync(server);
        await using var connection = await db.OpenAsync(Plane(planeName));
        await using var command = connection.CreateCommand();
        command.CommandText = "WAITFOR DELAY '00:00:30'";
        var clock = Stopwatch.StartNew();

        var failure = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync(Token));

        // -2 is the command timeout, which is also the server-side limit.
        Assert.Equal(-2, failure.Number);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(2) + Margin);
    }

    [Theory]
    [Trait("Req", "SQL-014")]
    [Trait("Req", "STO-046")]
    [InlineData("Heartbeat")]
    [InlineData("Leader")]
    [Trait("Server", "Own")]
    public async Task ControlOpen_AgainstASilentServer_EndsWithinItsBound(string planeName)
    {
        var database = await server.CreateDatabaseAsync();
        await using var forwarder = Forwarder(database.App, out var through);
        forwarder.FallSilent();
        await using var services = Services(through);
        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<Exception>(
            () => OpenAsync(services, Plane(planeName)).AsTask().WaitAsync(TimeSpan.FromSeconds(40), Token));

        // The connect timeout (5 s) plus the statement timeout (2 s) plus 10 s.
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(17) + Margin);
    }

    [Theory]
    [Trait("Req", "SQL-014")]
    [Trait("Req", "STO-046")]
    [InlineData("Statement", 12)]
    [InlineData("Begin", 10)]
    [InlineData("Commit", 10)]
    [InlineData("Rollback", 10)]
    [Trait("Server", "Own")]
    public async Task ControlRoundTrip_AgainstASilentServer_EndsWithinItsBound(string roundTrip, int boundSeconds)
    {
        var database = await server.CreateDatabaseAsync();
        await using var forwarder = Forwarder(database.App, out var through);
        await using var services = Services(through);
        await using var connection = await OpenAsync(services, ConnectionPlane.Leader);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        DbTransaction? transaction = null;
        if (roundTrip is "Commit" or "Rollback")
        {
            transaction = await connection.BeginTransactionAsync(Token);
            command.Transaction = transaction;
            await command.ExecuteScalarAsync(Token);
        }

        forwarder.FallSilent();
        var clock = Stopwatch.StartNew();

        // Without a token: cancelling is a limit of its own.
        Func<Task> call = roundTrip switch
        {
            "Statement" => () => command.ExecuteScalarAsync(CancellationToken.None),
            "Begin" => async () => await connection.BeginTransactionAsync(CancellationToken.None),
            "Commit" => () => transaction!.CommitAsync(CancellationToken.None),
            _ => () => transaction!.RollbackAsync(CancellationToken.None),
        };
        await Assert.ThrowsAnyAsync<Exception>(
            () => Task.Run(call, Token).WaitAsync(TimeSpan.FromSeconds(40), Token));

        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(boundSeconds) + Margin);
    }

    [Fact]
    [Trait("Req", "SQL-014")]
    [Trait("Server", "Own")]
    public async Task DataStatement_AgainstASilentServer_EndsWithinItsBound()
    {
        var database = await server.CreateDatabaseAsync();
        await using var forwarder = Forwarder(database.App, out var through);
        await using var services = Services(through);
        await using var connection = await OpenAsync(services, ConnectionPlane.Data);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        forwarder.FallSilent();
        var clock = Stopwatch.StartNew();

        // Without a token: cancelling is a limit of its own.
        await Assert.ThrowsAnyAsync<Exception>(
            () => command.ExecuteScalarAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(40), Token));

        // The command timeout (5 s) plus 10 s.
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(15) + Margin);
    }

    /// <summary>
    /// Every call of the provider, cancelled while the server is silent. The statement and connect
    /// timeouts are long, so that only the cancellation can end the call in time.
    /// </summary>
    [Theory]
    [Trait("Req", "SQL-014")]
    [InlineData("OpenData")]
    [InlineData("OpenHeartbeat")]
    [InlineData("OpenLeader")]
    [InlineData("Enqueue")]
    [InlineData("Read")]
    [InlineData("Heartbeat")]
    [InlineData("Claim")]
    [InlineData("Poll")]
    [InlineData("Sweep")]
    [InlineData("StartupChecks")]
    [InlineData("SchemaVersion")]
    [InlineData("Diagnostics")]
    [Trait("Server", "Own")]
    public async Task ProviderCall_CancelledAgainstASilentServer_EndsWithinFiveSeconds(string call)
    {
        var database = await server.CreateDatabaseAsync();
        await using var forwarder = Forwarder(database.App + ";Connect Timeout=30", out var through);
        await using var services = Services(through, configure: options =>
        {
            options.DataStatementTimeout = TimeSpan.FromSeconds(30);
            options.ControlStatementTimeout = TimeSpan.FromSeconds(30);
        });
        var provider = services.GetRequiredService<ITaskStorageProvider>();
        ConnectionPlane? plane = call switch
        {
            "Enqueue" or "Read" => ConnectionPlane.Data,
            "Heartbeat" => ConnectionPlane.Heartbeat,
            "Claim" or "Poll" => ConnectionPlane.InstanceLoop,
            "Sweep" => ConnectionPlane.Leader,
            _ => null,
        };
        await using var connection = plane is { } p ? await OpenAsync(services, p) : null;
        forwarder.FallSilent();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var running = Task.Run(() => RunAsync(provider, connection, call, cancel.Token), Token);
        await Task.Delay(TimeSpan.FromMilliseconds(500), Token);
        Assert.False(running.IsCompleted, "The call ended before it was cancelled.");
        var clock = Stopwatch.StartNew();
        await cancel.CancelAsync();
        var failure = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(60), Token));

        Assert.NotNull(failure);
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5) + Margin);
        if (connection is not null)
        {
            // A dialect call (SQL-002).
            Assert.IsAssignableFrom<OperationCanceledException>(failure);
        }
    }

    private static async Task RunAsync(
        ITaskStorageProvider provider, DbConnection? connection, string call, CancellationToken token)
    {
        var dialect = provider.Dialect;
        switch (call)
        {
            case "OpenData":
                await (await provider.OpenConnectionAsync(ConnectionPlane.Data, token)).DisposeAsync();
                break;
            case "OpenHeartbeat":
                await (await provider.OpenConnectionAsync(ConnectionPlane.Heartbeat, token)).DisposeAsync();
                break;
            case "OpenLeader":
                await (await provider.OpenConnectionAsync(ConnectionPlane.Leader, token)).DisposeAsync();
                break;
            case "Enqueue":
                await dialect.EnqueueAsync(
                    connection!,
                    new NewTask(StorageIds.NewTaskId(), "i", "s", "t", "1", new byte[] { 1 }, Hour),
                    token);
                break;
            case "Read":
                await dialect.ReadAsync(connection!, StorageIds.NewTaskId(), "i", "s", token);
                break;
            case "Heartbeat":
                await dialect.HeartbeatAsync(connection!, StorageIds.NewInstanceId(), Lease, 0, token);
                break;
            case "Claim":
                await dialect.ClaimAsync(connection!, StorageIds.NewInstanceId(), [Tool], 1, token);
                break;
            case "Poll":
                await dialect.PollInstanceAsync(connection!, StorageIds.NewInstanceId(), token);
                break;
            case "Sweep":
                await dialect.SweepOrphanedTasksAsync(
                    connection!, new ReaperMoveRequest(500, Hour, Hour), token);
                break;
            case "StartupChecks":
                await provider.RunStartupChecksAsync(token);
                break;
            case "SchemaVersion":
                await provider.GetSchemaVersionAsync(token);
                break;
            case "Diagnostics":
                await provider.GetDiagnosticsAsync(token);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(call));
        }
    }

    private static ConnectionPlane Plane(string name) => Enum.Parse<ConnectionPlane>(name);

    private static ValueTask<DbConnection> OpenAsync(ServiceProvider services, ConnectionPlane plane) =>
        services.GetRequiredService<ITaskStorageProvider>().OpenConnectionAsync(plane, Token);

    /// <summary>Holds that the open has not completed after a second.</summary>
    private static async Task AssertPendingAsync(Task open)
    {
        var first = await Task.WhenAny(open, Task.Delay(TimeSpan.FromSeconds(1), Token));
        Assert.NotSame(open, first);
    }

    private static async Task<string> TextAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (string)(await command.ExecuteScalarAsync(Token))!;
    }
}
