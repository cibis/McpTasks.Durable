using McpTasks.Durable.SqlServer.Tests.Database;
using Microsoft.Data.SqlClient;

namespace McpTasks.AuthenticatedSample.Tests.Infrastructure;

/// <summary>
/// The one external Azure SQL database of the Azure variant (<c>MCPTASKS_SQLSERVER_CONNECTION</c>, admin rights,
/// empty, used by no other process): reset, migrated with the sample's <c>migrate</c> and given the application
/// user (a contained user with a password, as the SQL Server provider tests do), then served with that user's
/// connection string. Never creates or drops a database.
/// </summary>
public static class ExternalAzureSql
{
    public const string Variable = "MCPTASKS_SQLSERVER_CONNECTION";

    private const string AppUser = "mcptasks_service";
    private const string Password = "Test-passw0rd!";

    /// <summary>What a reset runs, each statement a batch of its own (as the provider tests' external mode).</summary>
    private static readonly string[] ResetStatements =
    [
        "DECLARE @s nvarchar(max) = N''; " +
        "SELECT @s += N'DROP TRIGGER ' + QUOTENAME(name) + N' ON DATABASE; ' FROM sys.triggers WHERE parent_class = 0; " +
        "EXEC (@s)",
        "DECLARE @s nvarchar(max) = N''; " +
        "SELECT @s += N'ALTER TABLE ' + QUOTENAME(OBJECT_SCHEMA_NAME(parent_object_id)) + N'.' + " +
        "QUOTENAME(OBJECT_NAME(parent_object_id)) + N' DROP CONSTRAINT ' + QUOTENAME(name) + N'; ' " +
        "FROM sys.foreign_keys; EXEC (@s)",
        DropObjects("'V'", "VIEW"),
        DropObjects("'P'", "PROCEDURE"),
        DropObjects("'U'", "TABLE"),
        DropObjects("'SO'", "SEQUENCE"),
        DropObjects("'FN', 'IF', 'TF'", "FUNCTION"),
        DropObjects("'SN'", "SYNONYM"),
        "DECLARE @s nvarchar(max) = N''; " +
        "SELECT @s += N'DROP TYPE ' + QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name) + N'; ' " +
        "FROM sys.types WHERE is_user_defined = 1; EXEC (@s)",
        "DECLARE @s nvarchar(max) = N''; " +
        "SELECT @s += N'DROP SCHEMA ' + QUOTENAME(name) + N'; ' FROM sys.schemas " +
        "WHERE schema_id > 4 AND schema_id < 16384; EXEC (@s)",
        "DECLARE @s nvarchar(max) = N''; " +
        "SELECT @s += N'ALTER ROLE mcptasks_app DROP MEMBER ' + QUOTENAME(m.name) + N'; ' " +
        "FROM sys.database_role_members r " +
        "JOIN sys.database_principals p ON p.principal_id = r.role_principal_id AND p.name = 'mcptasks_app' " +
        "JOIN sys.database_principals m ON m.principal_id = r.member_principal_id; EXEC (@s)",
        $"IF USER_ID('{AppUser}') IS NOT NULL DROP USER {AppUser}; " +
        "IF DATABASE_PRINCIPAL_ID('mcptasks_app') IS NOT NULL DROP ROLE mcptasks_app",
    ];

    /// <summary>Resets and migrates the database; returns the application user's connection string.</summary>
    public static async Task<string> PrepareAsync()
    {
        var admin = Environment.GetEnvironmentVariable(Variable);
        Assert.False(
            string.IsNullOrWhiteSpace(admin),
            $"{ServiceBusQueuePairs.NamespaceVariable} is set (Azure variant): {Variable} must name one empty Azure SQL database.");
        var unpooled = new SqlConnectionStringBuilder(admin) { Pooling = false }.ConnectionString;

        await using (var connection = new SqlConnection(unpooled))
        {
            await connection.OpenAsync();
            foreach (var statement in ResetStatements)
            {
                await ExecuteAsync(connection, statement);
            }

            await ExecuteAsync(
                connection,
                $"CREATE USER {AppUser} WITH PASSWORD = '{Password}'; GRANT VIEW DATABASE STATE TO {AppUser}");
        }

        using (var migrate = SampleProcess.Start(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings__Tasks"] = unpooled,
                ["Tasks__Provider"] = "sqlserver",
                ["ASPNETCORE_ENVIRONMENT"] = "Production",
                ["ASPNETCORE_URLS"] = $"http://127.0.0.1:{SampleProcess.FreePort()}",
            },
            "migrate"))
        {
            var code = await migrate.WaitForExitCodeAsync(TimeSpan.FromMinutes(5));
            Assert.True(code == 0, $"migrate exit code {code}:\n{migrate.Output}");
        }

        await using (var connection = new SqlConnection(unpooled))
        {
            await connection.OpenAsync();
            await ExecuteAsync(connection, $"ALTER ROLE mcptasks_app ADD MEMBER {AppUser}");
        }

        var settings = new SqlConnectionStringBuilder(admin)
        {
            UserID = $"{AppUser}@{ShortServerName(new SqlConnectionStringBuilder(admin).DataSource)}",
            Password = Password,
            IntegratedSecurity = false,
            Authentication = SqlAuthenticationMethod.NotSpecified,
        };
        return settings.ConnectionString;
    }

    private static string ShortServerName(string dataSource) =>
        dataSource.Replace("tcp:", string.Empty, StringComparison.OrdinalIgnoreCase).Split(',')[0].Split('.')[0];

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 120;
        await command.ExecuteNonQueryAsync();
    }

    private static string DropObjects(string types, string keyword) =>
        "DECLARE @s nvarchar(max) = N''; " +
        $"SELECT @s += N'DROP {keyword} ' + QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name) + N'; ' " +
        $"FROM sys.objects WHERE is_ms_shipped = 0 AND type IN ({types}); EXEC (@s)";
}
