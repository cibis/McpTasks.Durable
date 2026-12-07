using System.Data.Common;
using System.Diagnostics;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace McpTasks.Durable.PostgreSql.Tests.Provider;

/// <summary>The connection planes and their limits.</summary>
public sealed class ConnectionTests(PostgreSqlServer server) : IClassFixture<PostgreSqlServer>
{
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(3);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "STO-032")]
    [Trait("Req", "PG-005")]
    [InlineData("Data", "5s")]
    [InlineData("Heartbeat", "2s")]
    [InlineData("InstanceLoop", "2s")]
    [InlineData("Leader", "2s")]
    public async Task Connection_OfEachPlane_HasItsServerStatementTimeout(string planeName, string timeout)
    {
        var plane = Plane(planeName);
        await using var db = await ProviderDatabase.CreateAsync(server);
        await using var connection = await db.OpenAsync(plane);

        Assert.Equal(timeout, await SettingAsync(connection, "statement_timeout"));
    }

    [Theory]
    [Trait("Req", "PG-005")]
    [Trait("Req", "STO-032")]
    [InlineData("Heartbeat")]
    [InlineData("InstanceLoop")]
    [InlineData("Leader")]
    public async Task ControlConnection_WithAConfiguredTimeout_OverridesTheRoleSetting(string planeName)
    {
        var plane = Plane(planeName);
        var database = await server.CreateDatabaseAsync();
        await using var services = ProviderDatabase.Services(
            database.App, configure: options => options.ControlStatementTimeout = TimeSpan.FromSeconds(3));
        await using var connection = await OpenAsync(services, plane);

        Assert.Equal("3s", await SettingAsync(connection, "statement_timeout"));
    }

    [Fact]
    [Trait("Req", "PG-006")]
    [Trait("Req", "PG-005")]
    public async Task DataConnection_OfARoleWithoutSettings_SetsNoStatementTimeoutItself()
    {
        var database = await server.CreateDatabaseAsync();
        await using var services = ProviderDatabase.Services(database.Admin);
        await using var connection = await OpenAsync(services, ConnectionPlane.Data);

        Assert.Equal("0", await SettingAsync(connection, "statement_timeout"));
    }

    [Theory]
    [Trait("Req", "STO-046")]
    [InlineData("Heartbeat")]
    [InlineData("InstanceLoop")]
    [InlineData("Leader")]
    public async Task ControlStatement_RunningTooLong_IsCancelledByTheServer(string planeName)
    {
        var plane = Plane(planeName);
        await using var db = await ProviderDatabase.CreateAsync(server);
        await using var connection = await db.OpenAsync(plane);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT pg_sleep(30)";
        var clock = Stopwatch.StartNew();

        var failure = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Token));

        Assert.Equal(PostgresErrorCodes.QueryCanceled, failure.SqlState);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(2) + Margin);
    }

    [Theory]
    [Trait("Req", "PG-007")]
    [InlineData("Data", "main")]
    [InlineData("Heartbeat", "direct")]
    [InlineData("InstanceLoop", "direct")]
    [InlineData("Leader", "direct")]
    public async Task Connection_WithAControlConnectionString_IsUsedByTheControlPlanes(
        string planeName, string expected)
    {
        var plane = Plane(planeName);
        var database = await server.CreateDatabaseAsync();
        await using var services = ProviderDatabase.Services(
            database.App + ";Application Name=main", database.App + ";Application Name=direct");
        await using var connection = await OpenAsync(services, plane);

        Assert.Equal(expected, await SettingAsync(connection, "application_name"));
    }

    [Theory]
    [Trait("Req", "PG-007")]
    [InlineData("Heartbeat")]
    [InlineData("InstanceLoop")]
    [InlineData("Leader")]
    public async Task ControlConnection_WithoutAControlConnectionString_UsesTheMainOne(string planeName)
    {
        var plane = Plane(planeName);
        var database = await server.CreateDatabaseAsync();
        await using var services = ProviderDatabase.Services(database.App + ";Application Name=main");
        await using var connection = await OpenAsync(services, plane);

        Assert.Equal("main", await SettingAsync(connection, "application_name"));
    }

    [Fact]
    [Trait("Req", "PG-011")]
    public async Task DataPlane_PastMainPoolMax_WaitsWhateverTheConnectionStringSays()
    {
        var database = await server.CreateDatabaseAsync();
        await using var services = ProviderDatabase.Services(
            database.App + ";Maximum Pool Size=50", configure: options => options.MainPoolMax = 2);
        await using var first = await OpenAsync(services, ConnectionPlane.Data);
        await using var second = await OpenAsync(services, ConnectionPlane.Data);

        var third = OpenAsync(services, ConnectionPlane.Data).AsTask();

        await AssertPendingAsync(third);
        await first.DisposeAsync();
        await using var opened = await third.WaitAsync(TimeSpan.FromSeconds(10), Token);
    }

    [Theory]
    [Trait("Req", "PG-011")]
    [Trait("Req", "PG-010")]
    [InlineData("Minimum Pool Size=5")]
    [InlineData("Minimum Pool Size=5;Maximum Pool Size=50")]
    [InlineData("Pooling=false")]
    public async Task MainPool_WithPoolSettingsBeyondTheBound_OpensEveryPlaneAndHoldsAtMostMainPoolMax(
        string settings)
    {
        var database = await server.CreateDatabaseAsync();
        await using var services = ProviderDatabase.Services(
            database.App + ";" + settings, configure: options => options.MainPoolMax = 2);
        foreach (var plane in new[] { ConnectionPlane.Heartbeat, ConnectionPlane.InstanceLoop, ConnectionPlane.Leader })
        {
            await using var control = await OpenAsync(services, plane);
            Assert.Equal(System.Data.ConnectionState.Open, control.State);
        }

        await using (var heartbeat = services.GetRequiredService<ITaskStorageProvider>().OpenHeartbeatConnection())
        {
            Assert.Equal(System.Data.ConnectionState.Open, heartbeat.State);
        }

        await using var first = await OpenAsync(services, ConnectionPlane.Data);
        await using var second = await OpenAsync(services, ConnectionPlane.Data);

        var third = OpenAsync(services, ConnectionPlane.Data).AsTask();

        await AssertPendingAsync(third);
        await first.DisposeAsync();
        await using var opened = await third.WaitAsync(TimeSpan.FromSeconds(10), Token);
    }

    [Fact]
    [Trait("Req", "PG-011")]
    public async Task MainPool_WithPoolingSwitchedOff_IsStillPooled()
    {
        var database = await server.CreateDatabaseAsync();
        await using var services = ProviderDatabase.Services(database.App + ";Pooling=false");
        var first = await OpenAsync(services, ConnectionPlane.Data);
        var backend = ((NpgsqlConnection)first).ProcessID;
        await first.DisposeAsync();

        await using var second = await OpenAsync(services, ConnectionPlane.Data);

        Assert.Equal(backend, ((NpgsqlConnection)second).ProcessID);
    }

    [Fact]
    [Trait("Req", "PG-011")]
    public async Task HeartbeatConnection_WithPoolingSwitchedOff_IsClosedAtTheServerWhenDisposed()
    {
        await using var db = await ProviderDatabase.CreateAsync(server);
        await using var services = ProviderDatabase.Services(db.Database.App + ";Pooling=false");
        var connection = services.GetRequiredService<ITaskStorageProvider>().OpenHeartbeatConnection();
        var backend = ((NpgsqlConnection)connection).ProcessID;

        await connection.DisposeAsync();

        await db.Admin.WaitUntilAsync(
            "SELECT NOT EXISTS (SELECT 1 FROM pg_stat_activity WHERE pid = $1)", backend);
    }

    [Theory]
    [Trait("Req", "PG-011")]
    [InlineData("InstanceLoop", "Pooling=false")]
    [InlineData("Leader", "Pooling=false")]
    [InlineData("InstanceLoop", "Minimum Pool Size=5")]
    [InlineData("Leader", "Minimum Pool Size=5")]
    public async Task SingleConnectionPlane_WithPoolSettings_StillHoldsOneConnection(
        string planeName, string settings)
    {
        var database = await server.CreateDatabaseAsync();
        await using var services = ProviderDatabase.Services(database.App + ";" + settings);
        await using var first = await OpenAsync(services, Plane(planeName));

        var second = OpenAsync(services, Plane(planeName)).AsTask();

        await AssertPendingAsync(second);
        await first.DisposeAsync();
        await using var opened = await second.WaitAsync(TimeSpan.FromSeconds(10), Token);
    }

    [Theory]
    [Trait("Req", "PG-011")]
    [InlineData("InstanceLoop")]
    [InlineData("Leader")]
    public async Task SingleConnectionPlane_SecondOpen_WaitsUntilTheFirstIsDisposed(string planeName)
    {
        var plane = Plane(planeName);
        await using var db = await ProviderDatabase.CreateAsync(server);
        await using var first = await db.OpenAsync(plane);

        var second = db.OpenAsync(plane).AsTask();

        await AssertPendingAsync(second);
        await first.DisposeAsync();
        await using var opened = await second.WaitAsync(TimeSpan.FromSeconds(10), Token);
    }

    [Fact]
    [Trait("Req", "PG-011")]
    [Trait("Req", "STO-032")]
    public async Task HeartbeatConnection_Disposed_IsClosedAtTheServer()
    {
        await using var db = await ProviderDatabase.CreateAsync(server);
        var connection = db.Provider.OpenHeartbeatConnection();
        var backend = ((NpgsqlConnection)connection).ProcessID;

        await connection.DisposeAsync();

        // A pooled connection would keep its server process.
        await db.Admin.WaitUntilAsync(
            "SELECT NOT EXISTS (SELECT 1 FROM pg_stat_activity WHERE pid = $1)", backend);
    }

    [Theory]
    [Trait("Req", "PG-013")]
    [Trait("Req", "STO-046")]
    [InlineData(2.0, 3, 5)]
    [InlineData(3.5, 5, 7)]
    public async Task ControlConnection_Defaults_LimitTheClientFromTheStatementTimeout(
        double statementSeconds, int command, int connect)
    {
        var database = await server.CreateDatabaseAsync();
        await using var services = ProviderDatabase.Services(
            database.App,
            configure: options => options.ControlStatementTimeout = TimeSpan.FromSeconds(statementSeconds));
        foreach (var plane in new[] { ConnectionPlane.Heartbeat, ConnectionPlane.InstanceLoop, ConnectionPlane.Leader })
        {
            await using var connection = await OpenAsync(services, plane);
            var settings = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
            await using var statement = connection.CreateCommand();

            Assert.Equal(command, statement.CommandTimeout);
            Assert.Equal(connect, settings.Timeout);
            Assert.Equal(-1, settings.CancellationTimeout);
        }
    }

    [Fact]
    [Trait("Req", "PG-013")]
    [Trait("Req", "STO-046")]
    public async Task ControlConnection_WithClientTimeoutsNamedByTheUser_KeepsThem()
    {
        var database = await server.CreateDatabaseAsync();
        await using var services = ProviderDatabase.Services(
            database.App,
            database.App + ";Timeout=9;Command Timeout=11;Cancellation Timeout=1500");
        await using var connection = await OpenAsync(services, ConnectionPlane.Leader);
        var settings = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
        await using var statement = connection.CreateCommand();

        Assert.Equal((9, 11, 1500), (settings.Timeout, statement.CommandTimeout, settings.CancellationTimeout));
    }

    [Fact]
    [Trait("Req", "PG-013")]
    public async Task DataConnection_ClientTimeouts_AreNotChanged()
    {
        var database = await server.CreateDatabaseAsync();
        await using var services = ProviderDatabase.Services(database.App + ";Timeout=9;Command Timeout=11");
        await using var connection = await OpenAsync(services, ConnectionPlane.Data);
        await using var statement = connection.CreateCommand();

        Assert.Equal(
            (9, 11),
            (new NpgsqlConnectionStringBuilder(connection.ConnectionString).Timeout, statement.CommandTimeout));
    }

    [Fact]
    [Trait("Req", "PG-013")]
    [Trait("Req", "STO-046")]
    public async Task ControlOpen_AgainstASilentServer_EndsWithinTheConnectTimeout()
    {
        var database = await server.CreateDatabaseAsync();
        await using var forwarder = Forwarder(database.App, out var through);
        forwarder.FallSilent();
        await using var services = ProviderDatabase.Services(through);
        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<Exception>(
            async () => await OpenAsync(services, ConnectionPlane.Leader));

        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5) + Margin);
    }

    [Theory]
    [Trait("Req", "PG-013")]
    [Trait("Req", "STO-046")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ControlRoundTrip_AgainstASilentServer_EndsWithinTheClientLimit(bool cancelled)
    {
        var database = await server.CreateDatabaseAsync();
        await using var forwarder = Forwarder(database.App, out var through);
        await using var services = ProviderDatabase.Services(through);
        await using var connection = await OpenAsync(services, ConnectionPlane.Leader);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        forwarder.FallSilent();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        if (cancelled)
        {
            cancel.CancelAfter(TimeSpan.FromMilliseconds(200));
        }

        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<Exception>(
            () => command.ExecuteScalarAsync(cancel.Token).WaitAsync(TimeSpan.FromSeconds(30), Token));

        // Command timeout 3 s plus twice the connect timeout of 5 s.
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(13) + Margin);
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

    private static async Task<string> SettingAsync(DbConnection connection, string setting)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT current_setting('{setting}')";
        return (string)(await command.ExecuteScalarAsync(Token))!;
    }
}
