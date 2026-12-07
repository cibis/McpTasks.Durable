using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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
    private const string TraceVariable = "MCPTASKS_SQLCLIENT_TRACE";

    // One database per process in external mode: fixtures wait for each other (CNF-013).
    private static readonly SemaphoreSlim ExternalTurn = new(1, 1);

    private readonly InstanceForwarders _forwarders = new();
    private readonly ConcurrentQueue<string> _notes = new();

    // The suffix meets the server's password policy, which hexadecimal digits alone do not.
    private readonly string _password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "-aZ9";
    private readonly string? _externalConnection = Environment.GetEnvironmentVariable(ExternalVariable) is { Length: > 0 } value
        && !string.IsNullOrWhiteSpace(value) ? value : null;

    private MsSqlContainer? _container;
    private bool _holdsTurn;
    private bool _azure;
    private SqlClientTrace? _trace;
    private DateTime? _cutAt;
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

        // Created before any host starts. Failure diagnostics only; MCPTASKS_SQLCLIENT_TRACE=1 turns it on
        // for any database, so that it can be exercised without Azure.
        if (_externalConnection is not null || Environment.GetEnvironmentVariable(TraceVariable) == "1")
        {
            _trace ??= new SqlClientTrace();
        }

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
        _notes.Clear();
        _cutAt = null;
        _trace?.Reset();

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

        _cutAt ??= DateTime.UtcNow;
        _trace?.MarkCut();
        _forwarders.CutOff(instance.Name);
        Note($"crash of instance '{instance.Name}': forwarder cut");
        Note($"probe right after the cut: {await _forwarders.ProbeAsync(instance.Name)}");
        if (_externalConnection is not null)
        {
            // A session that the server redirected past the forwarder is ended on the server. The
            // product suffixes the application name for its own connections, e.g. ' (mcptasks-heartbeat)'.
            // First the instance's database user goes, so that no new login of it succeeds, even one that
            // the client reroutes to another forwarder; EnsureInstanceUser recreates it for the next test.
            var user = InstanceUser(instance);
            try
            {
                await RunAsync(
                    AdministratorString(_externalDatabase),
                    $"IF DATABASE_PRINCIPAL_ID(N'{user}') IS NOT NULL DROP USER {user};",
                    cancellationToken);
                Note($"dropped database user '{user}' of instance '{instance.Name}': new logins of it fail");
            }
            catch (SqlException error)
            {
                Note($"DROP USER '{user}' failed: {error.Message}");
                throw;
            }

            try
            {
                Note($"KILL of sessions of '{ApplicationName(instance)}': " + await KillSessionsAsync(
                    AdministratorString(_externalDatabase),
                    $"(program_name = @name OR program_name LIKE @pattern ESCAPE N'\\' OR login_name = N'{user}')",
                    ApplicationName(instance), cancellationToken));
            }
            catch (SqlException error)
            {
                Note($"KILL of sessions of '{ApplicationName(instance)}' did not run: {error.Message}");
                throw;
            }
        }
        else
        {
            Note("no KILL: the database is a container, where the forwarder cut ends the connections");
        }
    }

    /// <inheritdoc />
    public override async ValueTask<string> DescribeStateAsync(CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Runner UTC time: {DateTime.UtcNow:HH:mm:ss.fff}Z"));
        text.AppendLine("Fixture notes:");
        foreach (var note in _notes)
        {
            text.Append("  ").AppendLine(note);
        }

        text.AppendLine().AppendLine("-- TCP forwarders");
        text.AppendLine(_forwarders.Describe());
        foreach (var name in _forwarders.Names())
        {
            text.Append("  probe now of '").Append(name).Append("': ").AppendLine(await _forwarders.ProbeAsync(name));
        }

        text.AppendLine().AppendLine("-- TCP table of this process (forwarder ports, database port, database host)");
        try
        {
            DescribeTcpTable(text);
        }
        catch (Exception error) when (error is System.Net.NetworkInformation.NetworkInformationException or System.Net.Sockets.SocketException or InvalidOperationException)
        {
            text.Append("(TCP table failed: ").Append(error.Message).AppendLine(")");
        }

        try
        {
            await using var sql = new SqlConnection(AdministratorConnection());
            await sql.OpenAsync(cancellationToken);
            await DumpAsync(text, sql, "database time", "SELECT SYSUTCDATETIME() AS utc_now, SYSDATETIMEOFFSET() AS now_offset;", cancellationToken);
            await DumpAsync(
                text, sql, "mcptasks.instances (there is no heartbeat time column)",
                "SELECT instance_id, state, dead_reason, lease_expires_at, claims_15m, labels FROM mcptasks.instances ORDER BY instance_id;",
                cancellationToken);
            await DumpAsync(
                text, sql, "mcptasks.active_tasks",
                "SELECT TOP (50) task_id, status, instance_id, tool_name, queued_at, claimed_at, expires_at FROM mcptasks.active_tasks ORDER BY queued_at;",
                cancellationToken);
            await DumpAsync(
                text, sql, "sessions of the application login, with blocking info",
                $"""
                SELECT s.session_id, s.program_name, s.login_name, s.original_login_name, s.status, s.login_time, s.last_request_start_time,
                       s.last_request_end_time, s.open_transaction_count, r.status AS request_status,
                       r.command, r.wait_type, r.wait_time, r.blocking_session_id
                FROM sys.dm_exec_sessions s
                LEFT JOIN sys.dm_exec_requests r ON r.session_id = s.session_id
                WHERE s.is_user_process = 1 AND (s.login_name LIKE N'{ApplicationLogin}%' OR s.program_name LIKE N'mcptasks-conformance-%')
                ORDER BY s.program_name, s.session_id;
                """,
                cancellationToken);
            await DumpAsync(
                text, sql, "connections of those sessions (dm_exec_connections)",
                $"""
                SELECT c.session_id, s.program_name, c.client_net_address, c.local_net_address, c.local_tcp_port,
                       c.client_tcp_port, c.connect_time, c.net_transport, c.protocol_type
                FROM sys.dm_exec_connections c
                JOIN sys.dm_exec_sessions s ON s.session_id = c.session_id
                WHERE s.is_user_process = 1 AND (s.login_name LIKE N'{ApplicationLogin}%' OR s.program_name LIKE N'mcptasks-conformance-%')
                ORDER BY s.program_name, c.session_id;
                """,
                cancellationToken);
            await DumpAsync(
                text, sql, "requests that are blocked",
                "SELECT session_id, blocking_session_id, wait_type, wait_time, command FROM sys.dm_exec_requests WHERE blocking_session_id <> 0;",
                cancellationToken);
        }
        catch (Exception error) when (error is SqlException or InvalidOperationException)
        {
            text.Append("(administrator connection failed: ").Append(error.Message).AppendLine(")");
        }

        DescribeSqlClientTrace(text);
        return text.ToString();
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        _forwarders.CloseAll();
        _trace?.Dispose();
        _trace = null;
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
            // Its own loopback address: SqlClient caches DNS by host name only, so with a shared
            // 127.0.0.1 a login of a cut-off instance was retried on the other instance's port.
            var forwarder = _forwarders.ForwarderFor(instance.Name, _externalHost, _externalPort, ownAddress: true);
            var userName = InstanceUser(instance);
            EnsureInstanceUser(userName);
            Note($"host of instance '{instance.Name}' configured (ConfigureProvider): host {forwarder.Address}, forwarder port {forwarder.Port}, "
                + $"database user '{userName}'"
                + (forwarder.FellBack ? " (NOTE: the own loopback address could not be bound; fell back to 127.0.0.1, so the DNS cache can collide)" : string.Empty));
            var connection = ExternalInstanceString(forwarder, userName, instance);
            var parsed = new SqlConnectionStringBuilder(connection);
            Note($"connection string of instance '{instance.Name}': Data Source='{parsed.DataSource}', Application Name='{parsed.ApplicationName}', User ID='{parsed.UserID}'");
            UseProvider(options, connection);
            return;
        }

        var containerPort = _forwarders.PortFor(
            instance.Name, Container.Hostname, Container.GetMappedPublicPort(MsSqlBuilder.MsSqlPort));
        Note($"host of instance '{instance.Name}' configured (ConfigureProvider): host 127.0.0.1, forwarder port {containerPort}, database user '{ApplicationLogin}' (container: shared)");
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

        SET @sql = (SELECT STRING_AGG(CAST(N'DROP USER ' + QUOTENAME(name) + N';' AS nvarchar(max)), N' ')
            FROM sys.database_principals WHERE name LIKE N'mcptasks_service%' AND type IN ('S', 'U'));
        IF @sql IS NOT NULL EXEC (@sql);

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
        await KillSessionsAsync(administrator, "login_name LIKE N'" + ApplicationLogin + "%'", null, cancellationToken);
        await RunAsync(administrator, ResetSchemaScript, cancellationToken);
        if (!_azure)
        {
            var master = AdministratorString("master");
            await RunAsync(
                master,
                $"""
                DECLARE @sql nvarchar(max) = (SELECT STRING_AGG(CAST(N'DROP LOGIN ' + QUOTENAME(name) + N';' AS nvarchar(max)), N' ')
                    FROM sys.server_principals WHERE name LIKE N'{ApplicationLogin}%' AND type = 'S');
                IF @sql IS NOT NULL EXEC (@sql);
                """,
                cancellationToken);
        }

        SqlConnection.ClearAllPools();

        // Nothing else may use the database while migrate sets its options (SQL-011).
        await ApplySchemaAsync(options => UseProvider(options, administrator), cancellationToken);

        // The application users are created per instance, when an instance is configured
        // (EnsureInstanceUser): contained users with a password on Azure SQL Database (VIEW DATABASE STATE
        // replaces VIEW SERVER STATE, SQL-010), logins and users elsewhere.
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

    // One database user (and, on a server, login) per instance, so that a login of a crashed instance
    // fails at the database even if the client reroutes it to another instance's forwarder.
    private static string InstanceUser(ConformanceInstance instance) =>
        ApplicationLogin + "_" + string.Concat(instance.Name.Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_'));

    // Creates the instance's user if it does not exist (a crashed instance's user was dropped). Same
    // permissions as the former shared user: role mcptasks_app and the diagnostics permission (SQL-010).
    private void EnsureInstanceUser(string user)
    {
        if (!_azure)
        {
            RunSync(
                AdministratorString("master"),
                $"""
                IF SUSER_ID(N'{user}') IS NULL CREATE LOGIN {user} WITH PASSWORD = '{_password}';
                GRANT VIEW SERVER STATE TO {user};
                """);
        }

        RunSync(
            AdministratorString(_externalDatabase),
            _azure
                ? $"""
                  IF DATABASE_PRINCIPAL_ID(N'{user}') IS NULL CREATE USER {user} WITH PASSWORD = '{_password}';
                  ALTER ROLE {ApplicationRole} ADD MEMBER {user};
                  GRANT VIEW DATABASE STATE TO {user};
                  """
                : $"""
                  IF DATABASE_PRINCIPAL_ID(N'{user}') IS NULL CREATE USER {user} FOR LOGIN {user};
                  ALTER ROLE {ApplicationRole} ADD MEMBER {user};
                  """);
    }

    private static void RunSync(string connection, string script)
    {
        using var sql = new SqlConnection(connection);
        sql.Open();
        using var command = new SqlCommand(script, sql) { CommandTimeout = 120 };
        command.ExecuteNonQuery();
    }

    private string ExternalInstanceString(TcpForwarder forwarder, string userName, ConformanceInstance instance)
    {
        var builder = new SqlConnectionStringBuilder(_externalConnection!)
        {
            DataSource = forwarder.Address + "," + forwarder.Port.ToString(CultureInfo.InvariantCulture),
            InitialCatalog = _externalDatabase,
            Password = _password,
            ApplicationName = ApplicationName(instance),
            ConnectTimeout = Math.Max(new SqlConnectionStringBuilder(_externalConnection!).ConnectTimeout, 60),
        };
        builder.Remove("Authentication");
        builder.IntegratedSecurity = false;

        // The gateway of Azure SQL Database needs the server in the user name when it is reached by
        // address, and the certificate names the real host.
        builder.UserID = _azure ? userName + "@" + _externalHost.Split('.')[0] : userName;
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

    private static async Task<string> KillSessionsAsync(
        string connection, string predicate, string? name, CancellationToken cancellationToken)
    {
        var ids = new List<int>();
        var outcome = new List<string>();
        await using var sql = new SqlConnection(connection);
        await sql.OpenAsync(cancellationToken);
        await using (var query = new SqlCommand(
            $"SELECT session_id FROM sys.dm_exec_sessions WHERE is_user_process = 1 AND session_id <> @@SPID AND {predicate};", sql))
        {
            if (name is not null)
            {
                query.Parameters.AddWithValue("@name", name);
                var escaped = name.Replace("\\", "\\\\", StringComparison.Ordinal)
                    .Replace("%", "\\%", StringComparison.Ordinal)
                    .Replace("_", "\\_", StringComparison.Ordinal)
                    .Replace("[", "\\[", StringComparison.Ordinal);
                query.Parameters.AddWithValue("@pattern", escaped + " (%");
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
                outcome.Add($"KILL {id} succeeded");
            }
            catch (SqlException error)
            {
                // Often the session ended on its own; the diagnostics of a failed test say so.
                outcome.Add($"KILL {id} failed: {error.Message}");
            }
        }

        return ids.Count == 0
            ? "found no session to kill"
            : $"found {ids.Count} session(s): " + string.Join("; ", outcome);
    }

    private string AdministratorConnection() => _externalConnection is not null
        ? AdministratorString(_externalDatabase)
        : ConnectionString(
            Container.Hostname, Container.GetMappedPublicPort(MsSqlBuilder.MsSqlPort), MsSqlBuilder.DefaultUsername);

    private void DescribeTcpTable(StringBuilder text)
    {
        var host = _externalConnection is not null ? _externalHost : _container?.Hostname ?? string.Empty;
        var databasePort = _externalConnection is not null
            ? _externalPort
            : _container?.GetMappedPublicPort(MsSqlBuilder.MsSqlPort) ?? 0;
        var databaseAddresses = new HashSet<System.Net.IPAddress>();
        if (host.Length > 0)
        {
            try
            {
                foreach (var address in System.Net.Dns.GetHostAddresses(host))
                {
                    databaseAddresses.Add(address);
                }
            }
            catch (System.Net.Sockets.SocketException error)
            {
                text.Append("  (cannot resolve '").Append(host).Append("': ").Append(error.SocketErrorCode).AppendLine(")");
            }
        }

        text.Append("  database host '").Append(host).Append("' -> ").Append(string.Join(", ", databaseAddresses))
            .Append(", database port ").Append(databasePort).AppendLine();

        var forwarderPorts = _forwarders.Ports().GroupBy(p => p.Port).ToDictionary(g => g.Key, g => string.Join("/", g.Select(p => p.Name)));
        var lines = new List<string>();
        foreach (var connection in System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections())
        {
            var local = connection.LocalEndPoint;
            var remote = connection.RemoteEndPoint;
            var loopback = System.Net.IPAddress.IsLoopback(local.Address) && System.Net.IPAddress.IsLoopback(remote.Address);
            var notes = new List<string>();

            // Client side: the instance's connection to the forwarder (remote is the forwarder port).
            if (loopback && forwarderPorts.TryGetValue(remote.Port, out var clientOf))
            {
                notes.Add($"CLIENT side of forwarder '{clientOf}' (instance -> forwarder)");
            }

            // Accepted side: the forwarder's end of that same connection (local is the forwarder port).
            if (loopback && forwarderPorts.TryGetValue(local.Port, out var acceptedBy))
            {
                notes.Add($"ACCEPTED side of forwarder '{acceptedBy}' (forwarder end)");
            }

            // Upstream side: a connection to the database, from the forwarder or from anyone in this process.
            if (remote.Port == databasePort || remote.Port == 1433 || remote.Port is >= 11000 and <= 11999
                || databaseAddresses.Contains(remote.Address))
            {
                notes.Add("UPSTREAM side (process -> database; forwarder upstream or a direct connection)");
            }

            if (notes.Count > 0)
            {
                lines.Add($"  {local} -> {remote} {connection.State}: {string.Join("; ", notes)}");
            }
        }

        lines.Sort(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            text.AppendLine(line);
        }

        if (lines.Count == 0)
        {
            text.AppendLine("  (no matching connections)");
        }
    }

    private void DescribeSqlClientTrace(StringBuilder text)
    {
        if (_trace is null)
        {
            return;
        }

        text.AppendLine().Append("-- SqlClient event trace; sources enabled: ").AppendLine(_trace.EnabledSources);
        text.AppendLine("  pinned: every entry from 3 s before to 10 s after the first crash cut (up to 400 lines)");
        var ports = _forwarders.Ports().Select(p => p.Port.ToString(CultureInfo.InvariantCulture)).ToArray();
        string[] words = ["127.0.0.", "redirect", "routing", "reconnect", "retry"];
        bool Interesting(string line) =>
            words.Any(word => line.Contains(word, StringComparison.OrdinalIgnoreCase))
            || ports.Any(port => line.Contains(port, StringComparison.Ordinal));

        // The pinned window can hold more than 400 entries; then the connection-related ones come first.
        var allPinned = _trace.Pinned(int.MaxValue);
        var pinned = allPinned.Count <= 400
            ? allPinned
            : [.. allPinned.Where(entry => Interesting(entry.Text) || entry.Text.Contains("Login", StringComparison.Ordinal)
                || entry.Text.Contains("ProcessSNIError", StringComparison.Ordinal)).Take(400)];
        text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  ({allPinned.Count} pinned in all; {(allPinned.Count <= 400 ? "all shown" : "over 400, so only connection-related ones are shown")})"));
        foreach (var entry in pinned)
        {
            text.AppendLine(SqlClientTrace.Format(entry));
        }

        if (pinned.Count == 0)
        {
            text.AppendLine("  (nothing pinned: no crash cut yet, or no event in the window)");
        }

        foreach (var sni in new[] { false, true })
        {
            text.AppendLine().AppendLine(sni ? "-- last 20 of the SNI ring" : "-- last 20 of the main SqlClient ring");
            foreach (var entry in _trace.Ring(sni, 20))
            {
                text.AppendLine(SqlClientTrace.Format(entry));
            }
        }

        text.AppendLine().AppendLine("-- SqlClient event trace: whole ring, entries naming 127.0.0.1, a forwarder port, redirect, routing, reconnect or retry (up to 200)");
        foreach (var entry in _trace.Matching(Interesting, 200))
        {
            text.AppendLine(SqlClientTrace.Format(entry));
        }
    }

    private void Note(string text) =>
        _notes.Enqueue(string.Create(CultureInfo.InvariantCulture, $"{DateTime.UtcNow:HH:mm:ss.fff}Z {text}"));

    private static async Task DumpAsync(
        StringBuilder text, SqlConnection sql, string title, string query, CancellationToken cancellationToken)
    {
        text.AppendLine().Append("-- ").AppendLine(title);
        try
        {
            await using var command = new SqlCommand(query, sql) { CommandTimeout = 20 };
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            text.AppendLine(string.Join(" | ", Enumerable.Range(0, reader.FieldCount).Select(reader.GetName)));
            var rows = 0;
            while (await reader.ReadAsync(cancellationToken))
            {
                var values = new object[reader.FieldCount];
                reader.GetValues(values);
                text.AppendLine(string.Join(" | ", values.Select(value =>
                    value is DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture))));
                rows++;
            }

            if (rows == 0)
            {
                text.AppendLine("(no rows)");
            }
        }
        catch (Exception error) when (error is SqlException or InvalidOperationException)
        {
            text.Append("(query failed: ").Append(error.Message).AppendLine(")");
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
