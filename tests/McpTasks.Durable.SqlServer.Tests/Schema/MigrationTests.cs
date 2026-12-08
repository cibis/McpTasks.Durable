using System.Diagnostics;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Extensions.DependencyInjection;
using static McpTasks.Durable.SqlServer.Tests.Database.SqlServerServer;

namespace McpTasks.Durable.SqlServer.Tests.Schema;

/// <summary>Applying the schema: the <c>migrate</c> command (SQL-011).</summary>
public sealed class MigrationTests(SqlServerServer server) : IServerTests
{
    private const string Options =
        "SELECT is_read_committed_snapshot_on, is_accelerated_database_recovery_on " +
        "FROM sys.databases WHERE database_id = DB_ID()";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SQL-011")]
    [Trait("Req", "STO-036")]
    [Trait("Server", "Own")]
    public async Task Migrate_OnADatabaseWithTheOptionsOff_TurnsThemOn()
    {
        var database = await server.CreateEmptyDatabaseAsync();
        await TurnOffAsync(database);
        await using var admin = await Probe.OpenAsync(Unpooled(database.Admin));
        Assert.Equal(["False|False"], await admin.RowsAsync(Options));
        await admin.DisposeAsync();

        Assert.Equal(0, await MigrateAsync(Unpooled(database.Admin)));

        await using var after = await Probe.OpenAsync(Unpooled(database.Admin));
        Assert.Equal(["True|True"], await after.RowsAsync(Options));
    }

    [Fact]
    [Trait("Req", "SQL-011")]
    [Trait("Req", "STO-036")]
    [Trait("Req", "HST-036")]
    public async Task Migrate_RunAgainWhileTheDatabaseIsInUse_SucceedsAndKeepsVersionAndRows()
    {
        var database = await server.CreateDatabaseAsync();
        // Another session stays in the database: with the options on, that is no obstacle.
        await using var admin = await Probe.OpenAsync(database.Admin);
        var version = await admin.ScalarAsync<int>("SELECT mcptasks.schema_version()");
        await admin.ExecuteAsync(
            "INSERT INTO mcptasks.instances (instance_id, state, lease_expires_at, claims_15m) " +
            "VALUES (NEWID(), 'active', SYSUTCDATETIME(), 0)");

        var exitCode = await MigrateAsync(Unpooled(database.Admin));

        Assert.Equal(0, exitCode);
        Assert.Equal(version, await admin.ScalarAsync<int>("SELECT mcptasks.schema_version()"));
        Assert.Equal(1, await admin.ScalarAsync<int>("SELECT COUNT(*) FROM mcptasks.instances"));
    }

    [Fact]
    [Trait("Req", "SQL-011")]
    [Trait("Req", "STO-036")]
    [Trait("Server", "Own")]
    public async Task Migrate_OnANewerSchema_ChangesNothingTheOptionsIncluded()
    {
        var database = await server.CreateDatabaseAsync();
        await using (var admin = await Probe.OpenAsync(Unpooled(database.Admin)))
        {
            await SetSchemaVersionAsync(admin, 999);
            await admin.ExecuteAsync("DROP INDEX ix_input_task ON mcptasks.input_requests");
        }

        await TurnOffAsync(database);

        var exitCode = await MigrateAsync(Unpooled(database.Admin));

        Assert.Equal(0, exitCode);
        await using var after = await Probe.OpenAsync(Unpooled(database.Admin));
        Assert.Equal(999, await after.ScalarAsync<int>("SELECT mcptasks.schema_version()"));
        Assert.Equal(0, await after.ScalarAsync<int>("SELECT COUNT(*) FROM sys.indexes WHERE name = 'ix_input_task'"));
        Assert.Equal(["False|False"], await after.RowsAsync(Options));
    }

    [Theory]
    [Trait("Req", "SQL-011")]
    [Trait("Req", "STO-036")]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Server", "Own")]
    public async Task Migrate_SeveralAtOnce_AllSucceed(bool optionsAlreadyOn)
    {
        var database = await server.CreateEmptyDatabaseAsync();
        if (optionsAlreadyOn)
        {
            await server.ExecuteAloneAsync(
                "master",
                $"ALTER DATABASE {database.Name} SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE; " +
                $"ALTER DATABASE {database.Name} SET ACCELERATED_DATABASE_RECOVERY = ON WITH ROLLBACK IMMEDIATE");
        }
        else
        {
            await TurnOffAsync(database);
        }

        var exitCodes = await Task.WhenAll(
            Enumerable.Range(0, 5).Select(_ => Task.Run(() => MigrateAsync(Unpooled(database.Admin)), Token)));

        Assert.All(exitCodes, exitCode => Assert.Equal(0, exitCode));
    }

    [Fact]
    [Trait("Req", "SQL-011")]
    [Trait("Req", "STO-036")]
    [Trait("Req", "HST-036")]
    public async Task Migrate_FailingPartWay_ReturnsNonZeroAndLeavesNoPartOfTheSchema()
    {
        var database = await server.CreateEmptyDatabaseAsync();
        // The scripts create the schema version function: refuse that, after other statements ran.
        await server.ExecuteAloneAsync(
            database.Name,
            "CREATE TRIGGER refuse_function ON DATABASE FOR CREATE_FUNCTION, ALTER_FUNCTION AS " +
            "THROW 50000, 'refused', 1;");

        var exitCode = await MigrateAsync(Unpooled(database.Admin));

        Assert.NotEqual(0, exitCode);
        await using var admin = await Probe.OpenAsync(Unpooled(database.Admin));
        Assert.Equal(0, await admin.ScalarAsync<int>(
            "SELECT (SELECT COUNT(*) FROM sys.schemas WHERE name = 'mcptasks') + " +
            "(SELECT COUNT(*) FROM sys.tables) + " +
            "(SELECT COUNT(*) FROM sys.database_principals WHERE name = 'mcptasks_app')"));
    }

    [Fact]
    [Trait("Req", "SQL-011")]
    [Trait("Server", "Own")]
    public async Task Apply_NeedingTheOptionsWhileAnotherSessionUsesTheDatabase_FailsSayingSoAndEndsNoSession()
    {
        var database = await server.CreateEmptyDatabaseAsync();
        await TurnOffAsync(database);
        await using var other = await Probe.OpenAsync(Unpooled(database.Admin));
        var session = other.ServerProcessId;
        await using var services = Services(Unpooled(database.Admin));
        var provider = services.GetRequiredService<ITaskStorageProvider>();
        var clock = Stopwatch.StartNew();

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => provider.ApplySchemaAsync(Token));

        // Migrate waits for the blocked ALTER DATABASE, a limit of about a minute. The lower side only
        // checks that it waited for a substantial part of its limit, because the server's timers set
        // the time.
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(100));
        TestContext.Current.TestOutputHelper?.WriteLine(failure.Message);
        Assert.Matches("(?i)(in use|session|connection|exclusive)", failure.Message);
        // The same session still answers, in a database without the schema.
        Assert.Equal(session, await other.ScalarAsync<int>("SELECT CAST(@@SPID AS int)"));
        Assert.Equal(0, await other.ScalarAsync<int>(
            "SELECT (SELECT COUNT(*) FROM sys.schemas WHERE name = 'mcptasks') + " +
            "(SELECT COUNT(*) FROM sys.database_principals WHERE name = 'mcptasks_app')"));
    }

    private Task TurnOffAsync(TestDatabase database) =>
        server.ExecuteAloneAsync(
            "master",
            $"ALTER DATABASE {database.Name} SET READ_COMMITTED_SNAPSHOT OFF WITH ROLLBACK IMMEDIATE; " +
            $"ALTER DATABASE {database.Name} SET ACCELERATED_DATABASE_RECOVERY = OFF WITH ROLLBACK IMMEDIATE");
}
