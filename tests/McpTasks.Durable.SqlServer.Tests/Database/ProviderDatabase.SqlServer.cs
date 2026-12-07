using System.Data.Common;
using System.Globalization;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.SqlServer.Tests.Provider;

/// <summary>The SQL Server part: the administrator's connection and everything said in T-SQL.</summary>
internal sealed partial class ProviderDatabase
{
    /// <summary>Nothing listens on port 1.</summary>
    public const string Unreachable =
        "Server=127.0.0.1,1;Database=none;User Id=nobody;Password=nothing;Connect Timeout=2;" +
        "ConnectRetryCount=0;TrustServerCertificate=True";

    /// <summary>A statement ends within the control statement timeout plus 10 s (SQL-014).</summary>
    public static readonly TimeSpan SilentControlStatementBound = TimeSpan.FromSeconds(12);

    private ServiceProvider? _readOnly;

    private ProviderDatabase(ServiceProvider services, TestDatabase database, SqlConnection admin)
    {
        _services = services;
        Database = database;
        Admin = admin;
    }

    public SqlConnection Admin { get; }

    public static async Task<ProviderDatabase> CreateAsync(SqlServerServer server)
    {
        var database = await server.CreateDatabaseAsync();
        var admin = await Probe.OpenAsync(database.Admin);
        return new ProviderDatabase(Services(database.App), database, admin);
    }

    public static void Select(
        DurableTasksOptions options, string connectionString, string? controlConnectionString = null)
    {
        if (controlConnectionString is not null)
        {
            throw new NotSupportedException("The SQL Server provider has one connection string.");
        }

        options.UseSqlServer(connectionString);
    }

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearPool(Admin);
        await Admin.DisposeAsync();
        await _services.DisposeAsync();
        if (_readOnly is not null)
        {
            await _readOnly.DisposeAsync();
        }
    }

    /// <summary>A forwarder to the database, and the connection string that goes through it.</summary>
    public static SilencingForwarder Forwarder(string connectionString, out string through)
    {
        var settings = new SqlConnectionStringBuilder(connectionString);
        var address = settings.DataSource.Replace("tcp:", string.Empty, StringComparison.Ordinal).Split(',');
        var forwarder = new SilencingForwarder(address[0], int.Parse(address[1], CultureInfo.InvariantCulture));
        settings.DataSource = $"127.0.0.1,{forwarder.Port}";
        through = settings.ConnectionString;
        return forwarder;
    }

    /// <summary>
    /// An instance whose connections go through this connection string: the provider has no separate
    /// one for the control connections, and the instance has no tools, so no data traffic.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance", "CA1822", Justification = "The shared tests call it on a database, as PostgreSQL needs.")]
    public RunningControlPlane PlaneWithControlThrough(string through, Action<DurableTasksOptions> configure) =>
        new(through, configure);

    public static Task<int> SetSchemaVersionAsync(SqlConnection admin, int version) =>
        admin.ExecuteAsync(
            "ALTER FUNCTION mcptasks.schema_version() RETURNS int AS " +
            $"BEGIN RETURN {version} END");

    /// <summary>The control statement was ended by the lock timeout or the command timeout (SQL-006).</summary>
    public static void AssertServerLimit(DbException failure) =>
        Assert.Contains(Assert.IsType<SqlException>(failure).Number, new[] { 1222, -2 });

    /// <summary>Sets a time column to this many seconds from the database's now.</summary>
    public Task<int> SetTimeAsync(string table, string column, int secondsFromNow, string? where = null) =>
        Admin.ExecuteAsync(
            $"UPDATE mcptasks.{table} SET {column} = DATEADD(second, {secondsFromNow}, SYSUTCDATETIME())" +
            Where(where));

    /// <summary>The time minus the database's now, in seconds.</summary>
    public Task<double> SecondsFromNowAsync(string table, string column, string? where = null) =>
        Admin.ScalarAsync<double>(
            $"SELECT CAST(DATEDIFF_BIG(microsecond, SYSUTCDATETIME(), {column}) AS float) / 1000000 " +
            $"FROM mcptasks.{table}" + Where(where));

    /// <summary>The second time minus the first, in seconds.</summary>
    public Task<double> SecondsBetweenAsync(string table, string from, string to, string? where = null) =>
        Admin.ScalarAsync<double>(
            $"SELECT CAST(DATEDIFF_BIG(microsecond, {from}, {to}) AS float) / 1000000 " +
            $"FROM mcptasks.{table}" + Where(where));

    public Task<DateTime> NowAsync() => Admin.ScalarAsync<DateTime>("SELECT SYSUTCDATETIME()");

    /// <summary>Inserts finished rows whose <c>delete_after</c> is this many seconds from now.</summary>
    public async Task InsertFinishedAsync(int secondsToDelete, int count = 1)
    {
        for (var left = count; left > 0; left -= 50_000)
        {
            await Admin.ExecuteAsync(
                "INSERT INTO mcptasks.finished_tasks (task_id, owner_issuer, owner_subject, tool_name, status, " +
                "created_at, queued_ms, ended_at, result_expires_at, delete_after) " +
                "SELECT TOP (@p2) NEWID(), 'i', 's', 't', 'completed', SYSUTCDATETIME(), 0, SYSUTCDATETIME(), " +
                "SYSUTCDATETIME(), DATEADD(second, @p1, SYSUTCDATETIME()) " +
                "FROM sys.all_columns a CROSS JOIN sys.all_columns b",
                secondsToDelete,
                Math.Min(left, 50_000));
        }
    }

    /// <summary>Inserts copies of an active task under new ids.</summary>
    public Task<int> CopyTaskAsync(Guid task, int copies)
    {
        const string Columns =
            "owner_issuer, owner_subject, status, instance_id, tool_name, tool_version, request, " +
            "status_message, queued_at, claimed_at, created_at, expires_at";
        return Admin.ExecuteAsync(
            $"INSERT INTO mcptasks.active_tasks (task_id, {Columns}) " +
            $"SELECT NEWID(), {Columns} FROM mcptasks.active_tasks " +
            "CROSS JOIN (SELECT TOP (@p2) 1 AS n FROM sys.all_columns) AS copies WHERE task_id = @p1",
            task,
            copies);
    }

    public Task<int> RefreshFinishedStatisticsAsync() =>
        Admin.ExecuteAsync("UPDATE STATISTICS mcptasks.finished_tasks");

    /// <summary>A leader connection on which nothing can be written: its login may only read.</summary>
    public async Task<DbConnection> OpenReadOnlyLeaderAsync()
    {
        _readOnly ??= Services(Database.Reader);
        return await _readOnly.GetRequiredService<ITaskStorageProvider>()
            .OpenConnectionAsync(ConnectionPlane.Leader, Token);
    }

    /// <summary>A transaction of another session, to hold locks with.</summary>
    public async Task<HeldTransaction> BeginAsync() => await HeldTransaction.BeginAsync(Database.Admin);

    /// <summary>A transaction that has written and has been open for more than a second.</summary>
    public async Task<HeldTransaction> HoldOldTransactionAsync()
    {
        var held = await BeginAsync();
        var table = $"dbo.held_{Guid.NewGuid():N}";
        await held.ExecuteAsync($"CREATE TABLE {table} (x int); INSERT INTO {table} VALUES (1)");
        await EventuallyAsync(
            async () => await Admin.ScalarAsync<int>(
                "SELECT DATEDIFF(millisecond, t.transaction_begin_time, GETDATE()) " +
                "FROM sys.dm_tran_session_transactions s " +
                "JOIN sys.dm_tran_active_transactions t ON t.transaction_id = s.transaction_id " +
                $"WHERE s.session_id = {held.SessionId}") > 1100,
            "the transaction to be a second old");
        return held;
    }

    /// <summary>Every instance insert fails; the attempts are counted.</summary>
    public async Task RefuseRegistrationsAsync()
    {
        // A sequence is not rolled back with the refused registration: it counts the attempts.
        await Admin.ExecuteAsync("CREATE SEQUENCE dbo.attempts AS bigint START WITH 1 NO CACHE");
        await Admin.ExecuteAsync("GRANT UPDATE ON OBJECT::dbo.attempts TO public");
        await Admin.ExecuteAsync(
            "CREATE TRIGGER mcptasks.refuse_insert ON mcptasks.instances AFTER INSERT AS " +
            "BEGIN SET NOCOUNT ON; DECLARE @attempt bigint = NEXT VALUE FOR dbo.attempts; " +
            "THROW 50000, 'refused', 1; END");
    }

    public Task<long> RegistrationAttemptsAsync() =>
        Admin.ScalarAsync<long>(
            "SELECT COALESCE(CAST(last_used_value AS bigint), 0) FROM sys.sequences " +
            "WHERE object_id = OBJECT_ID('dbo.attempts')");

    public Task<int> AllowRegistrationsAsync() => Admin.ExecuteAsync("DROP TRIGGER mcptasks.refuse_insert");

    /// <summary>
    /// Every update of an instance row fails; with an id, only an update that leaves that row active.
    /// </summary>
    public Task<int> RefuseInstanceUpdatesAsync(Guid? instance = null) =>
        Admin.ExecuteAsync(
            "CREATE TRIGGER mcptasks.refuse ON mcptasks.instances AFTER UPDATE AS BEGIN SET NOCOUNT ON; " +
            (instance is null
                ? string.Empty
                : $"IF EXISTS (SELECT 1 FROM inserted WHERE instance_id = '{instance}' AND state = 'active') ") +
            "THROW 50000, 'refused', 1; END");

    /// <summary>Records every update of an instance row with its time and the lease it leaves.</summary>
    public async Task RecordBeatsAsync()
    {
        await Admin.ExecuteAsync("CREATE TABLE dbo.beats (at datetime2(6), lease_seconds float)");
        await Admin.ExecuteAsync(
            "CREATE TRIGGER mcptasks.record ON mcptasks.instances AFTER UPDATE AS BEGIN SET NOCOUNT ON; " +
            "INSERT INTO dbo.beats SELECT SYSUTCDATETIME(), " +
            "CAST(DATEDIFF_BIG(microsecond, SYSUTCDATETIME(), lease_expires_at) AS float) / 1000000 " +
            "FROM inserted; END");
    }

    public async Task<IReadOnlyList<(DateTime At, double LeaseSeconds)>> BeatsAsync()
    {
        await using var command = Admin.CreateCommand();
        command.CommandText = "SELECT at, lease_seconds FROM dbo.beats ORDER BY at";
        await using var reader = await command.ExecuteReaderAsync(Token);
        var beats = new List<(DateTime, double)>();
        while (await reader.ReadAsync(Token))
        {
            beats.Add((reader.GetDateTime(0), reader.GetDouble(1)));
        }

        return beats;
    }

    /// <summary>The heartbeat statements waiting for a lock, told apart by their application name (SQL-007).</summary>
    public Task<long> BlockedHeartbeatsAsync() =>
        Admin.ScalarAsync<long>(
            "SELECT COUNT(*) FROM sys.dm_exec_requests r " +
            "JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id " +
            "WHERE r.database_id = DB_ID() AND r.wait_type LIKE 'LCK%' " +
            "AND s.program_name LIKE '%(mcptasks-heartbeat)'");

    /// <summary>The statements waiting for a lock, each with a key of its own and its age.</summary>
    public async Task<IReadOnlyList<(string Key, double AgeSeconds)>> BlockedStatementsAsync() =>
        [.. (await Admin.RowsAsync(
                "SELECT CONCAT(r.session_id, ' ', CONVERT(varchar(30), r.start_time, 126)), " +
                "DATEDIFF(millisecond, r.start_time, GETDATE()) FROM sys.dm_exec_requests r " +
                "JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id " +
                // Not the server's own tasks, which are as old as the server.
                "WHERE s.is_user_process = 1 AND r.database_id = DB_ID() AND r.wait_type LIKE 'LCK%'"))
            .Select(row => row.Split('|'))
            .Select(columns => (columns[0], double.Parse(columns[1], CultureInfo.InvariantCulture) / 1000))];

    /// <summary>
    /// Logs the end time and the size of every delete statement on the finished tasks, each statement
    /// taking at least the delay. While the trigger exists no task can be moved: the move writes the
    /// table with <c>OUTPUT … INTO</c>.
    /// </summary>
    public async Task RecordCleanerBatchesAsync(double delaySeconds = 0)
    {
        await Admin.ExecuteAsync("CREATE TABLE dbo.batches (at datetime2(6), size int)");
        var delay = delaySeconds > 0
            ? string.Create(
                CultureInfo.InvariantCulture, $"WAITFOR DELAY '00:00:{delaySeconds:00.000}'; ")
            : string.Empty;
        await Admin.ExecuteAsync(
            "CREATE TRIGGER mcptasks.record_batch ON mcptasks.finished_tasks AFTER DELETE AS " +
            $"BEGIN SET NOCOUNT ON; {delay}INSERT INTO dbo.batches " +
            "SELECT SYSUTCDATETIME(), COUNT(*) FROM deleted; END");
    }

    /// <summary>The recorded delete statements that deleted rows, in order.</summary>
    public async Task<IReadOnlyList<(DateTime At, int Size)>> CleanerBatchesAsync()
    {
        await using var command = Admin.CreateCommand();
        command.CommandText = "SELECT at, size FROM dbo.batches WHERE size > 0 ORDER BY at";
        await using var reader = await command.ExecuteReaderAsync(Token);
        var batches = new List<(DateTime, int)>();
        while (await reader.ReadAsync(Token))
        {
            batches.Add((reader.GetDateTime(0), reader.GetInt32(1)));
        }

        return batches;
    }

    /// <summary>Gives each finished row the id of the transaction that wrote it.</summary>
    public Task<int> RecordMoveTransactionsAsync() =>
        Admin.ExecuteAsync(
            "ALTER TABLE mcptasks.finished_tasks ADD probe_transaction bigint NOT NULL " +
            "CONSTRAINT df_probe_transaction DEFAULT CURRENT_TRANSACTION_ID()");

    /// <summary>The most finished rows one transaction wrote.</summary>
    public Task<long> LargestMoveTransactionAsync() =>
        Admin.ScalarAsync<long>(
            "SELECT MAX(size) FROM " +
            "(SELECT COUNT(*) AS size FROM mcptasks.finished_tasks GROUP BY probe_transaction) AS batches");

    private static string Where(string? where) => where is null ? string.Empty : $" WHERE {where}";
}

/// <summary>
/// An open transaction of another session. Disposing it rolls it back. It is opened in SQL, so that
/// any command of the connection belongs to it.
/// </summary>
internal sealed class HeldTransaction : IAsyncDisposable
{
    private readonly SqlConnection _connection;

    private HeldTransaction(SqlConnection connection) => _connection = connection;

    public int SessionId => _connection.ServerProcessId;

    public static async Task<HeldTransaction> BeginAsync(string connectionString)
    {
        var connection = await Probe.OpenAsync(connectionString);
        await connection.ExecuteAsync("BEGIN TRANSACTION");
        return new HeldTransaction(connection);
    }

    public Task<int> ExecuteAsync(string sql) => _connection.ExecuteAsync(sql);

    /// <summary>
    /// Holds update locks on the rows, through the clustered index on <c>seq</c>, one seek per row so
    /// that no other row is locked.
    /// </summary>
    public async Task LockRowsAsync(string table, string? where = null)
    {
        if (where is null)
        {
            await _connection.ExecuteAsync(
                $"SELECT * FROM mcptasks.{table} WITH (UPDLOCK, ROWLOCK, INDEX(1))");
            return;
        }

        foreach (var seq in await _connection.RowsAsync($"SELECT seq FROM mcptasks.{table} WHERE {where}"))
        {
            await _connection.ExecuteAsync(
                $"SELECT * FROM mcptasks.{table} WITH (UPDLOCK, ROWLOCK, FORCESEEK, INDEX(1)) WHERE seq = {seq}");
        }
    }

    /// <summary>
    /// Blocks every statement on the table, reads under row versioning included: an uncommitted
    /// column holds the schema modification lock. Only roll it back.
    /// </summary>
    public Task<int> LockTableAsync(string table) =>
        _connection.ExecuteAsync($"ALTER TABLE mcptasks.{table} ADD held_by_test int NULL");

    public Task<int> CommitAsync() => _connection.ExecuteAsync("COMMIT TRANSACTION");

    public Task<int> RollbackAsync() => _connection.ExecuteAsync("IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION");

    public async ValueTask DisposeAsync()
    {
        await RollbackAsync();
        await _connection.DisposeAsync();
    }
}
