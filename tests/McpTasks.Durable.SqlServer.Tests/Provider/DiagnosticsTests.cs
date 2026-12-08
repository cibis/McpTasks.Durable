using McpTasks.Durable.Storage.Contracts;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.MsSql;

namespace McpTasks.Durable.SqlServer.Tests.Provider;

/// <summary>
/// A server of this class's own, because the diagnostics see every session of the server. Its local
/// time is 14 hours ahead of UTC.
/// </summary>
public sealed class ServerOfItsOwn : SqlServerServer
{
    protected override string? External => null;

    protected override MsSqlBuilder Configure(MsSqlBuilder builder) =>
        builder.WithEnvironment("TZ", "Pacific/Kiritimati");
}

/// <summary>
/// Diagnostics (SQL-010) and the database clock (STO-044). The tests run one at a time. Own server:
/// a container, a time zone, server logins, <c>ALTER DATABASE</c> on its own databases.
/// </summary>
[Trait("Server", "Own")]
public sealed class DiagnosticsTests(ServerOfItsOwn ownServer) : IClassFixture<ServerOfItsOwn>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SQL-010")]
    [Trait("Req", "STO-033")]
    public async Task Diagnostics_WithoutAnotherOpenTransaction_ReportNoAge()
    {
        await using var db = await CreateAsync(ownServer);

        Assert.Null((await db.Provider.GetDiagnosticsAsync(Token)).OldestTransactionAge);
    }

    [Theory]
    [Trait("Req", "SQL-010")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Diagnostics_WithAnotherSessionsOpenTransaction_ReportItsAge(bool inAnotherDatabase)
    {
        await using var db = await CreateAsync(ownServer);
        await using var elsewhere = inAnotherDatabase ? await CreateAsync(ownServer) : null;
        await using var held = await (elsewhere ?? db).HoldOldTransactionAsync();

        var age = (await db.Provider.GetDiagnosticsAsync(Token)).OldestTransactionAge;

        Assert.NotNull(age);
        Assert.InRange(age.Value, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
    }

    [Fact]
    [Trait("Req", "SQL-010")]
    public async Task Diagnostics_WithAnOpenRowVersionReader_ReportItsAge()
    {
        await using var db = await CreateAsync(ownServer);
        await db.Admin.ExecuteAsync($"ALTER DATABASE {db.Database.Name} SET ALLOW_SNAPSHOT_ISOLATION ON");
        await using var reader = await ReadSnapshotAsync(db);
        // The age is the point of the test: let it grow.
        await Task.Delay(TimeSpan.FromMilliseconds(1200), Token);

        var age = (await db.Provider.GetDiagnosticsAsync(Token)).OldestTransactionAge;

        Assert.NotNull(age);
        Assert.InRange(age.Value, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
    }

    [Theory]
    [Trait("Req", "SQL-010")]
    [Trait("Req", "STO-033")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Diagnostics_CleanupDebt_IsTheVersionStoreInBytes(bool accelerated)
    {
        var database = await ownServer.CreateDatabaseAsync();
        if (!accelerated)
        {
            await ownServer.ExecuteAloneAsync(
                "master",
                $"ALTER DATABASE {database.Name} SET ACCELERATED_DATABASE_RECOVERY = OFF WITH ROLLBACK IMMEDIATE");
        }

        await using var admin = await Probe.OpenAsync(database.Admin);
        await admin.ExecuteAsync($"ALTER DATABASE {database.Name} SET ALLOW_SNAPSHOT_ISOLATION ON");
        await admin.ExecuteAsync(
            "CREATE TABLE dbo.churn (id int IDENTITY PRIMARY KEY, filler char(4000) NOT NULL); " +
            "INSERT INTO dbo.churn (filler) SELECT TOP (500) 'a' FROM sys.all_columns");
        await using var reader = await Probe.OpenAsync(database.Admin);
        await reader.ExecuteAsync(
            "SET TRANSACTION ISOLATION LEVEL SNAPSHOT; BEGIN TRANSACTION; SELECT COUNT(*) FROM dbo.churn");
        for (var i = 0; i < 20; i++)
        {
            await admin.ExecuteAsync($"UPDATE dbo.churn SET filler = '{i}'");
        }

        // This database's persistent version store, or its part of the version store in tempdb.
        var store = accelerated
            ? "SELECT persistent_version_store_size_kb * 1024 FROM sys.dm_tran_persistent_version_store_stats " +
              "WHERE database_id = DB_ID()"
            : "SELECT reserved_space_kb * 1024 FROM sys.dm_tran_version_store_space_usage " +
              "WHERE database_id = DB_ID()";
        await using var services = Services(database.App);
        var provider = services.GetRequiredService<ITaskStorageProvider>();

        var before = await admin.ScalarAsync<long>(store);
        var debt = (await provider.GetDiagnosticsAsync(Token)).CleanupDebt;
        var after = await admin.ScalarAsync<long>(store);
        await reader.ExecuteAsync("ROLLBACK TRANSACTION");
        SqlConnection.ClearPool(admin);

        Assert.True(Math.Max(before, after) > 0, "The test produced no row versions.");
        Assert.InRange(debt, Math.Min(before, after), Math.Max(before, after));
    }

    [Fact]
    [Trait("Req", "SQL-010")]
    public async Task Diagnostics_WithoutThePermissionToSeeTheServer_Throw()
    {
        var database = await ownServer.CreateDatabaseAsync();
        await ownServer.ExecuteAloneAsync(
            "master",
            $"CREATE LOGIN no_state WITH PASSWORD = '{SqlServerServer.Password}', CHECK_POLICY = OFF");
        await ownServer.ExecuteAloneAsync(
            database.Name, "CREATE USER no_state FOR LOGIN no_state; ALTER ROLE mcptasks_app ADD MEMBER no_state");
        await using var services = Services(ownServer.As("no_state", database.Name));
        var provider = services.GetRequiredService<ITaskStorageProvider>();
        // The login can do the rest.
        Assert.NotNull(await provider.GetSchemaVersionAsync(Token));

        await Assert.ThrowsAnyAsync<Exception>(() => provider.GetDiagnosticsAsync(Token));
    }

    [Fact]
    [Trait("Req", "STO-044")]
    [Trait("Req", "STO-016")]
    [Trait("Req", "SQL-005")]
    public async Task DatabaseClock_OnAServerAheadOfUtc_ComparesWithTheStoredTimes()
    {
        await using var db = await CreateAsync(ownServer);
        Assert.Equal(
            14, await db.Admin.ScalarAsync<int>("SELECT DATEDIFF(hour, SYSUTCDATETIME(), SYSDATETIME())"));
        var instance = await db.RegisterAsync();
        var task = await db.EnqueueAsync();
        await using var connection = await db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT DATEDIFF(second, {db.Provider.UtcNowSql}, expires_at) FROM mcptasks.active_tasks";

        var secondsLeft = (int)(await command.ExecuteScalarAsync(Token))!;

        Assert.InRange(secondsLeft, 3580, 3600);
        Assert.NotNull(await db.ReadAsync(task));
        Assert.InRange(await db.SecondsFromNowAsync("instances", "lease_expires_at"), 80, 95);
        await using var leader = await db.OpenAsync(ConnectionPlane.Leader);
        Assert.True(await db.Control.IsLeaderAsync(leader, instance, Token));
        Assert.Empty(await db.Dialect.ExpireTasksAsync(leader, new ReaperMoveRequest(500, Hour, Hour), Token));
        Assert.Equal(0, await db.Dialect.MarkDeadInstancesAsync(leader, Token));
    }

    private static async Task<HeldTransaction> ReadSnapshotAsync(ProviderDatabase db)
    {
        await db.EnqueueAsync();
        var reader = await db.BeginAsync();
        await reader.ExecuteAsync(
            "ROLLBACK TRANSACTION; SET TRANSACTION ISOLATION LEVEL SNAPSHOT; BEGIN TRANSACTION; " +
            "SELECT COUNT(*) FROM mcptasks.active_tasks");
        return reader;
    }
}
