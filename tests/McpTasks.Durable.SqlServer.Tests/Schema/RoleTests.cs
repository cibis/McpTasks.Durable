using McpTasks.Durable.Storage.Contracts;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using static McpTasks.Durable.SqlServer.Tests.Database.SqlServerServer;

namespace McpTasks.Durable.SqlServer.Tests.Schema;

/// <summary>The role <c>mcptasks_app</c> and the logins (SQL-016).</summary>
public sealed class RoleTests(SqlServerServer server) : IServerTests
{
    private const string SchemaGrants =
        "SELECT p.permission_name FROM sys.database_permissions p " +
        "JOIN sys.database_principals r ON r.principal_id = p.grantee_principal_id " +
        "WHERE r.name = 'mcptasks_app' AND r.type = 'R' AND p.class_desc = 'SCHEMA' " +
        "AND p.major_id = SCHEMA_ID('mcptasks') AND p.state_desc = 'GRANT'";

    private static readonly string[] Granted = ["DELETE", "EXECUTE", "INSERT", "SELECT", "UPDATE"];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "SQL-016")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Migrate_WithOrWithoutTheRole_LeavesItWithItsGrantsOnTheSchema(bool existing)
    {
        var database = await server.CreateEmptyDatabaseAsync();
        if (existing)
        {
            await server.ExecuteAloneAsync(database.Name, "CREATE ROLE mcptasks_app");
        }

        Assert.Equal(0, await MigrateAsync(Unpooled(database.Admin)));

        await using var admin = await Probe.OpenAsync(database.Admin);
        Assert.Equal(Granted, (await admin.RowsAsync(SchemaGrants)).Order(StringComparer.Ordinal));
        SqlConnection.ClearPool(admin);
    }

    [Theory]
    [Trait("Req", "SQL-016")]
    [InlineData("instances")]
    [InlineData("active_tasks")]
    [InlineData("input_requests")]
    [InlineData("finished_tasks")]
    public async Task ApplicationMember_OnEveryTable_ReadsAndWrites(string table)
    {
        var database = await server.CreateDatabaseAsync();
        await using var app = await Probe.OpenAsync(database.App);

        await app.ExecuteAsync($"SELECT * FROM mcptasks.{table}");
        await app.ExecuteAsync($"DELETE FROM mcptasks.{table} WHERE 1 = 0");
        Assert.Equal(1, await app.ScalarAsync<int>(
            $"SELECT HAS_PERMS_BY_NAME('mcptasks.{table}', 'OBJECT', 'INSERT') & " +
            $"HAS_PERMS_BY_NAME('mcptasks.{table}', 'OBJECT', 'UPDATE')"));
    }

    [Fact]
    [Trait("Req", "SQL-016")]
    [Trait("Req", "STO-036")]
    [Trait("Server", "Own")]
    public async Task Migrate_ByALoginThatOwnsTheDatabase_CreatesSchemaAndRoleAndSetsTheOptions()
    {
        var database = await server.CreateEmptyDatabaseAsync();
        var login = $"migrator_{database.Name}";
        await server.ExecuteAloneAsync(
            "master", $"CREATE LOGIN {login} WITH PASSWORD = '{Password}', CHECK_POLICY = OFF");
        await server.ExecuteAloneAsync(
            "master",
            $"ALTER DATABASE {database.Name} SET READ_COMMITTED_SNAPSHOT OFF WITH ROLLBACK IMMEDIATE");
        await server.ExecuteAloneAsync(
            database.Name, $"CREATE USER {login} FOR LOGIN {login}; ALTER ROLE db_owner ADD MEMBER {login}");

        var exitCode = await MigrateAsync(Unpooled(server.As(login, database.Name)));

        Assert.Equal(0, exitCode);
        await using var services = Services(database.App);
        var provider = services.GetRequiredService<ITaskStorageProvider>();
        await using var admin = await Probe.OpenAsync(Unpooled(database.Admin));
        Assert.Equal(1, await admin.ScalarAsync<int>(
            "SELECT CAST(is_read_committed_snapshot_on AS int) FROM sys.databases WHERE database_id = DB_ID()"));
        Assert.Equal(Granted, (await admin.RowsAsync(SchemaGrants)).Order(StringComparer.Ordinal));
        Assert.Equal(provider.ExpectedSchemaVersion, await admin.ScalarAsync<int>("SELECT mcptasks.schema_version()"));
        Token.ThrowIfCancellationRequested();
    }
}
