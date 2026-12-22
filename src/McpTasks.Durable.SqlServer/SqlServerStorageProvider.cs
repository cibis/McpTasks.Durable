using System.Data.Common;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.SqlServer.Connections;
using McpTasks.Durable.SqlServer.Diagnostics;
using McpTasks.Durable.SqlServer.Dialect;
using McpTasks.Durable.SqlServer.Guardrails;
using McpTasks.Durable.SqlServer.Schema;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Data.SqlClient;

namespace McpTasks.Durable.SqlServer;

/// <summary>The SQL Server provider.</summary>
/// <remarks>STO-031…037, STO-043, STO-044, STO-046, SQL-001</remarks>
internal sealed class SqlServerStorageProvider : ITaskStorageProvider
{
    // Set on every open, because a pooled connection is reset before it is used again.
    private const string DataSessionSql =
        "SET XACT_ABORT ON; SET TRANSACTION ISOLATION LEVEL READ COMMITTED;";

    private readonly SqlServerConnectionStrings _connectionStrings;
    private readonly string _controlSessionSql;

    /// <summary>Creates the provider. Does not connect, so the database need not exist yet.</summary>
    /// <exception cref="ArgumentException">The connection string is not valid.</exception>
    /// <remarks>SQL-012</remarks>
    public SqlServerStorageProvider(string connectionString, DurableTasksOptions options)
    {
        _connectionStrings = new SqlServerConnectionStrings(connectionString, options);
        var lockTimeout = (long)Math.Max(1, Math.Ceiling(options.ControlStatementTimeout.TotalMilliseconds));
        _controlSessionSql = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{DataSessionSql} SET LOCK_TIMEOUT {lockTimeout}; SET DEADLOCK_PRIORITY HIGH;");
    }

    /// <inheritdoc />
    public string Name => "sqlserver";

    /// <inheritdoc />
    public ITaskDialect Dialect { get; } = new SqlServerTaskDialect();

    /// <inheritdoc />
    public int ExpectedSchemaVersion => SqlServerSchema.ExpectedVersion;

    /// <inheritdoc />
    /// <remarks>STO-044. <c>CURRENT_TIMESTAMP</c> is the server's local time here.</remarks>
    public string UtcNowSql => "SYSUTCDATETIME()";

    /// <inheritdoc />
    /// <remarks>STO-061</remarks>
    public string SubtractSecondsSql(string timeSql, string secondsParameter) =>
        $"DATEADD(second, -{secondsParameter}, {timeSql})";

    /// <inheritdoc />
    /// <remarks>STO-032, STO-046, SQL-006</remarks>
    public async ValueTask<DbConnection> OpenConnectionAsync(
        ConnectionPlane plane,
        CancellationToken cancellationToken) =>
        await OpenAsync(plane, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>STO-043, SQL-006</remarks>
    public DbConnection OpenHeartbeatConnection()
    {
        var connection = new SqlConnection(_connectionStrings.Heartbeat);
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = _controlSessionSql;
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    /// <remarks>STO-043</remarks>
    public int Heartbeat(
        DbConnection connection,
        DbTransaction? transaction,
        Guid instanceId,
        TimeSpan lease,
        int claims15m) =>
        SqlServerTaskDialect.Heartbeat(connection, transaction, instanceId, lease, claims15m);

    /// <inheritdoc />
    /// <remarks>STO-037, SQL-003, SQL-004</remarks>
    public Task<IReadOnlyList<StartupCheckFinding>> RunStartupChecksAsync(CancellationToken cancellationToken) =>
        OnDataConnectionAsync(SqlServerStartupChecks.RunAsync, cancellationToken);

    /// <inheritdoc />
    /// <remarks>STO-007, STO-037</remarks>
    public Task<int?> GetSchemaVersionAsync(CancellationToken cancellationToken) =>
        OnDataConnectionAsync(SqlServerSchema.ReadVersionAsync, cancellationToken);

    /// <inheritdoc />
    /// <remarks>STO-036, SQL-011</remarks>
    public Task ApplySchemaAsync(CancellationToken cancellationToken) =>
        SqlServerSchemaRunner.ApplyAsync(_connectionStrings.Schema, cancellationToken);

    /// <inheritdoc />
    /// <remarks>SQL-010</remarks>
    public Task<StorageDiagnostics> GetDiagnosticsAsync(CancellationToken cancellationToken) =>
        OnDataConnectionAsync(SqlServerDiagnostics.ReadAsync, cancellationToken);

    private async Task<T> OnDataConnectionAsync<T>(
        Func<SqlConnection, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        var connection = await OpenAsync(ConnectionPlane.Data, cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            return await SqlServerCommands.CancellableAsync(
                connection,
                () => read(connection, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<SqlConnection> OpenAsync(ConnectionPlane plane, CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionStrings.For(plane));
        try
        {
            // SqlClient ends a cancelled open by itself; the session setup is a command like any other.
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await SqlServerCommands.CancellableAsync(
                connection,
                async () =>
                {
                    var command = connection.CreateCommand();
                    await using (command.ConfigureAwait(false))
                    {
                        command.CommandText =
                            plane == ConnectionPlane.Data ? DataSessionSql : _controlSessionSql;
                        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                },
                cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
