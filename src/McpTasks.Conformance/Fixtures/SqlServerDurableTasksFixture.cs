using System.Globalization;
using System.Security.Cryptography;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;
using Xunit;

namespace McpTasks.Conformance;

/// <summary>
/// McpTasks on a SQL Server container: the schema is applied by the <c>migrate</c> command, with the
/// container's administrator, into a new database, and each instance logs in as an application user
/// of the role <c>mcptasks_app</c> through its own in-process TCP forwarder. A derived class only
/// selects the provider.
/// </summary>
/// <remarks>
/// When the environment variable <c>MCPTASKS_SQLSERVER_CONNECTION</c> is set and not empty, the fixture
/// runs against that one existing, empty database (SQL Server or Azure SQL Database) instead and starts
/// no container (CNF-011). It never creates or drops a database; it resets the given one when it
/// starts, and fixtures of one process take turns (CNF-013).
/// </remarks>
public abstract class SqlServerDurableTasksFixture : DurableTasksFixture
{
    private const string Database = "mcptasks";
    private const string ApplicationRole = "mcptasks_app";
    private const string ApplicationLogin = "mcptasks_service";
    private const string ExternalVariable = "MCPTASKS_SQLSERVER_CONNECTION";
    private const int AzureSqlDatabaseEdition = 5;

    // One database per process in external mode: fixtures wait for each other (CNF-013).
    private static readonly SemaphoreSlim ExternalTurn = new(1, 1);

    private readonly InstanceForwarders _forwarders = new();

    // The suffix meets the server's password policy, which hexadecimal digits alone do not.
    private readonly string _password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "-aZ9";
    private readonly string? _externalConnection = Environment.GetEnvironmentVariable(ExternalVariable) is { Length: > 0 } value
        && !string.IsNullOrWhiteSpace(value) ? value : null;

    private MsSqlContainer? _container;
    private bool _holdsTurn;
    private bool _azure;
    private string _externalHost = string.Empty;
    private int _externalPort;
    private string _externalDatabase = string.Empty;

    /// <summary>The container image.</summary>
    protected virtual string Image => "mcr.microsoft.com/mssql/server:2022-latest";

    private MsSqlContainer Container =>
        _container ?? throw new InvalidOperationException("The fixture has not been initialized.");

    /// <inheritdoc />
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        var cancellationToken = TestContext.Current.CancellationToken;

        if (_externalConnection is not null)
        {
            await ExternalTurn.WaitAsync(cancellationToken);
            _holdsTurn = true;
            try
            {
                await InitializeExternalAsync(_externalConnection, cancellationToken);
            }
            catch
            {
                ReleaseTurn();
                throw;
            }

            return;
        }

        _container = new MsSqlBuilder(Image).WithPassword(_password).Build();
        await _container.StartAsync(cancellationToken);

        await ExecuteAsync($"CREATE DATABASE {Database};", cancellationToken);

        // Nothing else may use the new database while migrate sets its options (SQL-011).
        var administrator = ConnectionString(
            Container.Hostname, Container.GetMappedPublicPort(MsSqlBuilder.MsSqlPort), MsSqlBuilder.DefaultUsername);
        await ApplySchemaAsync(options => UseProvider(options, administrator), cancellationToken);

        // The scripts create the role (SQL-016); diagnostics need the server permission too (SQL-010).
        await ExecuteAsync(
            $"""
            CREATE LOGIN {ApplicationLogin} WITH PASSWORD = '{_password}';
            GRANT VIEW SERVER STATE TO {ApplicationLogin};
            GO
            USE {Database};
            CREATE USER {ApplicationLogin} FOR LOGIN {ApplicationLogin};
            ALTER ROLE {ApplicationRole} ADD MEMBER {ApplicationLogin};
            """,
            cancellationToken);
    }

    /// <inheritdoc />
    public override async ValueTask ResetAsync(CancellationToken cancellationToken)
    {
        _forwarders.CloseAll();

        if (_externalConnection is not null)
        {
            await RunAsync(AdministratorString(_externalDatabase), EmptyTablesScript, cancellationToken);
            return;
        }

        // A referenced table cannot be truncated, so the rows are deleted, children first. The command
        // line tool leaves QUOTED_IDENTIFIER off, which tables with filtered indexes refuse.
        await ExecuteAsync(
            $"""
            SET QUOTED_IDENTIFIER ON;
            SET XACT_ABORT ON;
            USE {Database};
            {EmptyTablesScript}
            """,
            cancellationToken);
    }

    /// <inheritdoc />
    public override async ValueTask CrashAsync(ConformanceInstance instance, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(instance);

        _forwarders.CutOff(instance.Name);
        if (_externalConnection is not null)
        {
            // A session that the server redirected past the forwarder is ended on the server.
            await KillSessionsAsync(
                AdministratorString(_externalDatabase), "program_name = @name", ApplicationName(instance), cancellationToken);
        }
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        _forwarders.CloseAll();
        if (_container is not null)
        {
            await _container.DisposeAsync();
            _container = null;
        }

        ReleaseTurn();
        await base.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>Selects the SQL Server provider, e.g. <c>options.UseSqlServer(connectionString)</c>.</summary>
    /// <param name="options">The options of an instance, or of the schema command.</param>
    /// <param name="connectionString">The connection string to use.</param>
    protected abstract void UseProvider(DurableTasksOptions options, string connectionString);

    /// <inheritdoc />
    protected sealed override void ConfigureProvider(DurableTasksOptions options, ConformanceInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);

        if (_externalConnection is not null)
        {
            var port = _forwarders.PortFor(instance.Name, _externalHost, _externalPort);
            UseProvider(options, ExternalInstanceString(port, instance));
            return;
        }

        var containerPort = _forwarders.PortFor(
            instance.Name, Container.Hostname, Container.GetMappedPublicPort(MsSqlBuilder.MsSqlPort));
        UseProvider(options, ConnectionString("127.0.0.1", containerPort, ApplicationLogin));
    }

    private const string EmptyTablesScript =
        """
        DELETE FROM mcptasks.input_requests;
        DELETE FROM mcptasks.active_tasks;
        DELETE FROM mcptasks.finished_tasks;
        DELETE FROM mcptasks.instances;
        """;

    // Removes what the product created in the database, in an order that satisfies dependencies. Every
    // step tests for existence, so a clean or half-reset database passes (CNF-011).
    private const string ResetSchemaScript =
        """
        SET QUOTED_IDENTIFIER ON;
        DECLARE @sql nvarchar(max);
        IF SCHEMA_ID(N'mcptasks') IS NOT NULL
        BEGIN
            SET @sql = (SELECT STRING_AGG(CAST(N'ALTER TABLE ' + QUOTENAME(s.name) + N'.' + QUOTENAME(t.name)
                + N' DROP CONSTRAINT ' + QUOTENAME(f.name) + N';' AS nvarchar(max)), N' ')
                FROM sys.foreign_keys f
                JOIN sys.tables t ON t.object_id = f.parent_object_id
                JOIN sys.schemas s ON s.schema_id = t.schema_id
                WHERE s.name = N'mcptasks');
            IF @sql IS NOT NULL EXEC (@sql);

            SET @sql = (SELECT STRING_AGG(CAST(CASE o.type
                    WHEN 'U' THEN N'DROP TABLE ' WHEN 'V' THEN N'DROP VIEW ' WHEN 'P' THEN N'DROP PROCEDURE '
                    WHEN 'SO' THEN N'DROP SEQUENCE ' WHEN 'SN' THEN N'DROP SYNONYM ' ELSE N'DROP FUNCTION ' END
                    + QUOTENAME(s.name) + N'.' + QUOTENAME(o.name) + N';' AS nvarchar(max)), N' ')
                    WITHIN GROUP (ORDER BY CASE o.type WHEN 'U' THEN 1 ELSE 0 END)
                FROM sys.objects o
                JOIN sys.schemas s ON s.schema_id = o.schema_id
                WHERE s.name = N'mcptasks' AND o.type IN ('U', 'V', 'P', 'FN', 'IF', 'TF', 'SO', 'SN'));
            IF @sql IS NOT NULL EXEC (@sql);

            SET @sql = (SELECT STRING_AGG(CAST(N'DROP TYPE ' + QUOTENAME(s.name) + N'.' + QUOTENAME(y.name) + N';' AS nvarchar(max)), N' ')
                FROM sys.types y JOIN sys.schemas s ON s.schema_id = y.schema_id
                WHERE s.name = N'mcptasks' AND y.is_user_defined = 1);
            IF @sql IS NOT NULL EXEC (@sql);

            DROP SCHEMA mcptasks;
        END;

        IF DATABASE_PRINCIPAL_ID(N'mcptasks_service') IS NOT NULL DROP USER mcptasks_service;

        IF DATABASE_PRINCIPAL_ID(N'mcptasks_app') IS NOT NULL
        BEGIN
            SET @sql = (SELECT STRING_AGG(CAST(N'ALTER ROLE mcptasks_app DROP MEMBER ' + QUOTENAME(m.name) + N';' AS nvarchar(max)), N' ')
                FROM sys.database_role_members rm
                JOIN sys.database_principals m ON m.principal_id = rm.member_principal_id
                WHERE rm.role_principal_id = DATABASE_PRINCIPAL_ID(N'mcptasks_app'));
            IF @sql IS NOT NULL EXEC (@sql);
            DROP ROLE mcptasks_app;
        END;
        """;

    private async Task InitializeExternalAsync(string connection, CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder(connection);
        _externalDatabase = builder.InitialCatalog;
        if (string.IsNullOrEmpty(_externalDatabase))
        {
            throw new InvalidOperationException($"{ExternalVariable} must name the database (Initial Catalog).");
        }

        var source = builder.DataSource;
        if (source.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
        {
            source = source[4..];
        }

        var comma = source.IndexOf(',', StringComparison.Ordinal);
        _externalHost = comma < 0 ? source : source[..comma];
        _externalPort = comma < 0 ? 1433 : int.Parse(source[(comma + 1)..], CultureInfo.InvariantCulture);

        var administrator = AdministratorString(_externalDatabase);
        _azure = await ScalarAsync(
            administrator, "SELECT CAST(SERVERPROPERTY('EngineEdition') AS int);", cancellationToken)
            == AzureSqlDatabaseEdition;

        // Reset first: sessions of an earlier run's application user go, then its objects.
        await KillSessionsAsync(administrator, "login_name = N'" + ApplicationLogin + "'", null, cancellationToken);
        await RunAsync(administrator, ResetSchemaScript, cancellationToken);
        if (!_azure)
        {
            var master = AdministratorString("master");
            await RunAsync(
                master,
                $"IF SUSER_ID(N'{ApplicationLogin}') IS NOT NULL DROP LOGIN {ApplicationLogin};",
                cancellationToken);
        }

        SqlConnection.ClearAllPools();

        // Nothing else may use the database while migrate sets its options (SQL-011).
        await ApplySchemaAsync(options => UseProvider(options, administrator), cancellationToken);

        if (_azure)
        {
            // No server logins: a contained user with a password. VIEW DATABASE STATE replaces
            // VIEW SERVER STATE (SQL-010).
            await RunAsync(
                administrator,
                $"""
                CREATE USER {ApplicationLogin} WITH PASSWORD = '{_password}';
                ALTER ROLE {ApplicationRole} ADD MEMBER {ApplicationLogin};
                GRANT VIEW DATABASE STATE TO {ApplicationLogin};
                """,
                cancellationToken);
        }
        else
        {
            await RunAsync(
                AdministratorString("master"),
                $"""
                CREATE LOGIN {ApplicationLogin} WITH PASSWORD = '{_password}';
                GRANT VIEW SERVER STATE TO {ApplicationLogin};
                """,
                cancellationToken);
            await RunAsync(
                administrator,
                $"""
                CREATE USER {ApplicationLogin} FOR LOGIN {ApplicationLogin};
                ALTER ROLE {ApplicationRole} ADD MEMBER {ApplicationLogin};
                """,
                cancellationToken);
        }
    }

    // The given string, for the given database, for short administrative commands.
    private string AdministratorString(string database)
    {
        var builder = new SqlConnectionStringBuilder(_externalConnection!)
        {
            InitialCatalog = database,
            Pooling = false,
            ConnectTimeout = Math.Max(new SqlConnectionStringBuilder(_externalConnection!).ConnectTimeout, 60),
        };
        return builder.ConnectionString;
    }

    private string ExternalInstanceString(int port, ConformanceInstance instance)
    {
        var builder = new SqlConnectionStringBuilder(_externalConnection!)
        {
            DataSource = "127.0.0.1," + port.ToString(CultureInfo.InvariantCulture),
            InitialCatalog = _externalDatabase,
            Password = _password,
            ApplicationName = ApplicationName(instance),
            ConnectTimeout = Math.Max(new SqlConnectionStringBuilder(_externalConnection!).ConnectTimeout, 60),
        };
        builder.Remove("Authentication");
        builder.IntegratedSecurity = false;

        // The gateway of Azure SQL Database needs the server in the user name when it is reached by
        // address, and the certificate names the real host.
        builder.UserID = _azure ? ApplicationLogin + "@" + _externalHost.Split('.')[0] : ApplicationLogin;
        if (string.IsNullOrEmpty(builder.HostNameInCertificate))
        {
            builder.HostNameInCertificate = _externalHost;
        }

        return builder.ConnectionString;
    }

    private static string ApplicationName(ConformanceInstance instance) => "mcptasks-conformance-" + instance.Name;

    private static async Task RunAsync(string connection, string script, CancellationToken cancellationToken)
    {
        await using var sql = new SqlConnection(connection);
        await sql.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(script, sql) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<int> ScalarAsync(string connection, string query, CancellationToken cancellationToken)
    {
        await using var sql = new SqlConnection(connection);
        await sql.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(query, sql);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private static async Task KillSessionsAsync(
        string connection, string predicate, string? name, CancellationToken cancellationToken)
    {
        var ids = new List<int>();
        await using var sql = new SqlConnection(connection);
        await sql.OpenAsync(cancellationToken);
        await using (var query = new SqlCommand(
            $"SELECT session_id FROM sys.dm_exec_sessions WHERE is_user_process = 1 AND session_id <> @@SPID AND {predicate};", sql))
        {
            if (name is not null)
            {
                query.Parameters.AddWithValue("@name", name);
            }

            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                ids.Add(reader.GetInt16(0));
            }
        }

        foreach (var id in ids)
        {
            try
            {
                await using var kill = new SqlCommand(
                    "KILL " + id.ToString(CultureInfo.InvariantCulture), sql);
                await kill.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (SqlException)
            {
                // The session ended on its own.
            }
        }
    }

    private void ReleaseTurn()
    {
        if (_holdsTurn)
        {
            _holdsTurn = false;
            ExternalTurn.Release();
        }
    }

    // The container's certificate is self-signed. Both logins have the fixture's password.
    private string ConnectionString(string host, int port, string login) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"Server={host},{port};Database={Database};User Id={login};Password={_password};TrustServerCertificate=True");

    private async Task ExecuteAsync(string script, CancellationToken cancellationToken)
    {
        var result = await Container.ExecScriptAsync(script, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"A fixture script failed: {result.Stderr}{result.Stdout}");
        }
    }
}
