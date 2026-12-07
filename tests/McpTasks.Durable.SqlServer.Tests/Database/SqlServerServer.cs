using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Testcontainers.MsSql;

namespace McpTasks.Durable.SqlServer.Tests.Database;

/// <summary>
/// One SQL Server container, started when a test first needs it and removed with the fixture. Each
/// test takes its own database. The image is <c>mcr.microsoft.com/mssql/server:2022-latest</c>, or
/// the value of <c>MCPTASKS_SQLSERVER_IMAGE</c> (SQL-001). With <c>MCPTASKS_SQLSERVER_CONNECTION</c>
/// set it starts no container: the one existing database is reset for each test instead, and test
/// classes wait for each other (<see cref="ExternalClassGate"/>).
/// </summary>
public class SqlServerServer : IAsyncLifetime
{
    public const string AppLogin = "mcptasks_service";
    public const string ReaderLogin = "mcptasks_reader";
    public const string Password = "Test-passw0rd!";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private MsSqlContainer? _container;
    private bool _ready;
    private bool _azure;
    private string _externalName = string.Empty;

    public static string DefaultImage =>
        Environment.GetEnvironmentVariable("MCPTASKS_SQLSERVER_IMAGE")
        ?? "mcr.microsoft.com/mssql/server:2022-latest";

    protected virtual string Image => DefaultImage;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// Removes the container and leaves the connection pools alone. A class fixture is disposed while
    /// other tests run, and <c>SqlConnection.ClearAllPools</c> empties their pools too: a connection
    /// in use is then destroyed when it is disposed, and SqlClient does not wake an open that already
    /// waits for the pool's maximum, which fails only after its connect timeout.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }

        _gate.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// The connection string of the one existing database the tests share, from
    /// <c>MCPTASKS_SQLSERVER_CONNECTION</c>; null (unset or empty) is container mode.
    /// </summary>
    public static string? ExternalConnectionString
    {
        get
        {
            var value = Environment.GetEnvironmentVariable("MCPTASKS_SQLSERVER_CONNECTION");
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
    }

    /// <summary>
    /// The external database of this fixture. A server of a test's own (its own container, image or
    /// time zone) returns null: the test is marked <c>Server=Own</c> and keeps its container.
    /// </summary>
    protected virtual string? External => ExternalConnectionString;

    /// <summary>True when the tests run against the one existing database and no container is started.</summary>
    public bool IsExternal => External is not null;

    protected virtual MsSqlBuilder Configure(MsSqlBuilder builder) => builder;

    /// <summary>A connection string of the container's administrator (<c>sa</c>), or of the external database.</summary>
    public string Admin(string database)
    {
        if (External is { } external)
        {
            if (string.Equals(database, "master", StringComparison.OrdinalIgnoreCase))
            {
                throw new NotSupportedException(
                    "No server-level access in external database mode: mark the test [Trait(\"Server\", \"Own\")].");
            }

            return external;
        }

        return new SqlConnectionStringBuilder(_container!.GetConnectionString()) { InitialCatalog = database }
            .ConnectionString;
    }

    /// <summary>The connection string of a login created by this fixture.</summary>
    public string As(string login, string database)
    {
        var settings = new SqlConnectionStringBuilder(Admin(database))
        {
            UserID = login,
            Password = Password,
            IntegratedSecurity = false,
            Authentication = SqlAuthenticationMethod.NotSpecified,
        };
        if (_azure)
        {
            // Azure SQL Database names the server in the user of a SQL login.
            settings.UserID = $"{login}@{ShortServerName(settings.DataSource)}";
        }

        return settings.ConnectionString;
    }

    private static string ShortServerName(string dataSource) =>
        dataSource.Replace("tcp:", string.Empty, StringComparison.OrdinalIgnoreCase).Split(',')[0].Split('.')[0];

    public async Task StartAsync()
    {
        await _gate.WaitAsync(Token);
        try
        {
            if (_ready)
            {
                return;
            }

            if (External is { } external)
            {
                await StartExternalAsync(external);
                _ready = true;
                return;
            }

            _container = Configure(new MsSqlBuilder(Image)).Build();
            await _container.StartAsync(Token);
            await using var master = await Probe.OpenAsync(Admin("master"));
            foreach (var login in new[] { AppLogin, ReaderLogin })
            {
                await master.ExecuteAsync(
                    $"CREATE LOGIN {login} WITH PASSWORD = '{Password}', CHECK_POLICY = OFF");
            }

            await master.ExecuteAsync($"GRANT VIEW SERVER STATE TO {AppLogin}");
            _ready = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StartExternalAsync(string external)
    {
        await using var admin = await Probe.OpenAsync(Unpooled(external));
        // 5 is Azure SQL Database: no server logins, no USE, no sa.
        _azure = await admin.ScalarAsync<int>("SELECT CAST(SERVERPROPERTY('EngineEdition') AS int)") == 5;
        _externalName = (await admin.ScalarAsync<string>("SELECT DB_NAME()"))!;
        if (_azure)
        {
            return;
        }

        var master = new SqlConnectionStringBuilder(external) { InitialCatalog = "master", Pooling = false };
        await using var server = await Probe.OpenAsync(master.ConnectionString);
        foreach (var login in new[] { AppLogin, ReaderLogin })
        {
            await server.ExecuteAsync(
                $"IF SUSER_ID('{login}') IS NULL CREATE LOGIN {login} WITH PASSWORD = '{Password}', CHECK_POLICY = OFF");
        }

        await server.ExecuteAsync($"GRANT VIEW SERVER STATE TO {AppLogin}");
    }

    /// <summary>
    /// Empties the external database of everything the product and the tests created, and gives the
    /// logins (Azure: contained users) their users back. Never creates or drops a database.
    /// </summary>
    private async Task<TestDatabase> ResetExternalAsync()
    {
        // Classes run one at a time in this mode, so no other test's pooled connection is lost.
        SqlConnection.ClearAllPools();
        await using (var connection = await Probe.OpenAsync(Unpooled(External!)))
        {
            foreach (var statement in ResetStatements)
            {
                await connection.ExecuteAsync(statement);
            }

            if (_azure)
            {
                await connection.ExecuteAsync(
                    $"CREATE USER {AppLogin} WITH PASSWORD = '{Password}'; " +
                    $"CREATE USER {ReaderLogin} WITH PASSWORD = '{Password}'; " +
                    $"GRANT VIEW DATABASE STATE TO {AppLogin}");
            }
            else
            {
                await connection.ExecuteAsync(
                    $"CREATE USER {AppLogin} FOR LOGIN {AppLogin}; CREATE USER {ReaderLogin} FOR LOGIN {ReaderLogin}");
            }
        }

        return new TestDatabase(
            _externalName, External!, As(AppLogin, _externalName), As(ReaderLogin, _externalName));
    }

    /// <summary>
    /// What a reset runs, each statement as a batch of its own: the database triggers, the foreign
    /// keys, every object a user created (tables before the sequences and functions they use), every
    /// user schema, then the users and the role.
    /// </summary>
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
        // Table types (the product's lists of tool names).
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
        $"IF USER_ID('{AppLogin}') IS NOT NULL DROP USER {AppLogin}; " +
        $"IF USER_ID('{ReaderLogin}') IS NOT NULL DROP USER {ReaderLogin}; " +
        "IF DATABASE_PRINCIPAL_ID('mcptasks_app') IS NOT NULL DROP ROLE mcptasks_app",
    ];

    private static string DropObjects(string types, string keyword) =>
        "DECLARE @s nvarchar(max) = N''; " +
        $"SELECT @s += N'DROP {keyword} ' + QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name) + N'; ' " +
        $"FROM sys.objects WHERE is_ms_shipped = 0 AND type IN ({types}); EXEC (@s)";

    /// <summary>
    /// Sets read committed snapshot and accelerated database recovery on, as a migrated database has
    /// them, for a database whose schema is not applied.
    /// </summary>
    public async Task TurnOptionsOnAsync(TestDatabase database)
    {
        if (External is null)
        {
            await ExecuteAloneAsync(
                "master",
                $"ALTER DATABASE {database.Name} SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE; " +
                $"ALTER DATABASE {database.Name} SET ACCELERATED_DATABASE_RECOVERY = ON WITH ROLLBACK IMMEDIATE");
            return;
        }

        // The database exists and is not ours to alter beyond its options; Azure has them on.
        await using var admin = await Probe.OpenAsync(Unpooled(External));
        if (await admin.ScalarAsync<int>(
                "SELECT CAST(is_read_committed_snapshot_on AS int) FROM sys.databases WHERE database_id = DB_ID()") == 0)
        {
            await admin.ExecuteAsync("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE");
        }

        if (await admin.ScalarAsync<int>(
                "SELECT CAST(is_accelerated_database_recovery_on AS int) FROM sys.databases WHERE database_id = DB_ID()") == 0)
        {
            await admin.ExecuteAsync(
                "ALTER DATABASE CURRENT SET ACCELERATED_DATABASE_RECOVERY = ON WITH ROLLBACK IMMEDIATE");
        }
    }

    /// <summary>A new database without the schema; the logins have users in it.</summary>
    public async Task<TestDatabase> CreateEmptyDatabaseAsync()
    {
        await StartAsync();
        if (External is not null)
        {
            return await ResetExternalAsync();
        }

        var name = $"test_{Guid.NewGuid():N}";
        await _gate.WaitAsync(Token);
        try
        {
            // One at a time: creating a database locks the model database.
            await using var master = await Probe.OpenAsync(Admin("master"));
            await master.ExecuteAsync($"CREATE DATABASE {name}");
        }
        finally
        {
            _gate.Release();
        }

        await ExecuteAloneAsync(
            name,
            $"CREATE USER {AppLogin} FOR LOGIN {AppLogin}; CREATE USER {ReaderLogin} FOR LOGIN {ReaderLogin};");
        return new TestDatabase(name, Admin(name), As(AppLogin, name), As(ReaderLogin, name));
    }

    /// <summary>A new database with the schema applied; the application login is in <c>mcptasks_app</c>.</summary>
    public async Task<TestDatabase> CreateDatabaseAsync()
    {
        var database = await CreateEmptyDatabaseAsync();
        Assert.Equal(0, await MigrateAsync(Unpooled(database.Admin)));
        await ExecuteAloneAsync(
            database.Name,
            $"ALTER ROLE mcptasks_app ADD MEMBER {AppLogin}; " +
            $"GRANT SELECT ON SCHEMA::mcptasks TO {ReaderLogin};");
        return database;
    }

    /// <summary>Runs on a connection that leaves no session in the database (SQL-011).</summary>
    public async Task ExecuteAloneAsync(string database, string sql)
    {
        await using var connection = await Probe.OpenAsync(Unpooled(Admin(database)));
        await connection.ExecuteAsync(sql);
    }

    public static string Unpooled(string connectionString) =>
        new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;

    /// <summary>Runs the server's <c>migrate</c> command (HST-036) and returns its exit code.</summary>
    public static async Task<int?> MigrateAsync(
        string connectionString, Action<DurableTasksOptions>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddMcpServer().WithDurableTasks(options =>
        {
            options.UseSqlServer(connectionString);
            configure?.Invoke(options);
        });
        using var host = builder.Build();
        return await host.RunDurableTasksCommandAsync(["migrate"], Token);
    }
}

/// <summary>One database and the connection strings of the administrator and the two test logins.</summary>
public sealed record TestDatabase(string Name, string Admin, string App, string Reader);
