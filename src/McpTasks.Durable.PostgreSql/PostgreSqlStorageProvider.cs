using System.Data.Common;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.PostgreSql.Connections;
using McpTasks.Durable.PostgreSql.Diagnostics;
using McpTasks.Durable.PostgreSql.Dialect;
using McpTasks.Durable.PostgreSql.Schema;
using McpTasks.Durable.Storage.Contracts;
using Npgsql;

namespace McpTasks.Durable.PostgreSql;

/// <summary>
/// The PostgreSQL storage provider, with one connection source per plane. Creating it does not
/// connect, so it works before the schema exists.
/// </summary>
/// <remarks>PG-002, PG-010, STO-031</remarks>
internal sealed class PostgreSqlStorageProvider : ITaskStorageProvider, IAsyncDisposable, IDisposable
{
    private readonly string _connectionString;
    private readonly TimeSpan _dataStatementTimeout;
    private readonly IReadOnlyList<PostgreSqlSchemaScript> _scripts = PostgreSqlSchema.ReadScripts();
    private readonly NpgsqlDataSource _data;
    private readonly NpgsqlDataSource _heartbeat;
    private readonly NpgsqlDataSource _instanceLoop;
    private readonly NpgsqlDataSource _leader;

    /// <summary>Creates the provider. The options are read once.</summary>
    /// <param name="connectionString">The main connection string.</param>
    /// <param name="controlConnectionString">
    /// A direct connection string for the control planes; null to use the main one.
    /// </param>
    /// <param name="options">Statement timeouts and main pool size.</param>
    /// <remarks>PG-005, PG-007, PG-011, STO-032</remarks>
    public PostgreSqlStorageProvider(
        string connectionString,
        string? controlConnectionString,
        DurableTasksOptions options)
    {
        _connectionString = connectionString;
        _dataStatementTimeout = options.DataStatementTimeout;
        _data = CreateDataSource(ConnectionPlane.Data);
        _heartbeat = CreateDataSource(ConnectionPlane.Heartbeat);
        _instanceLoop = CreateDataSource(ConnectionPlane.InstanceLoop);
        _leader = CreateDataSource(ConnectionPlane.Leader);

        NpgsqlDataSource CreateDataSource(ConnectionPlane plane) => NpgsqlDataSource.Create(
            PostgreSqlConnectionStrings.ForPlane(connectionString, controlConnectionString, plane, options));
    }

    /// <inheritdoc/>
    /// <remarks>STO-033</remarks>
    public string Name => "postgresql";

    /// <inheritdoc/>
    /// <remarks>PG-002, STO-030</remarks>
    public ITaskDialect Dialect { get; } = new PostgreSqlTaskDialect();

    /// <inheritdoc/>
    /// <remarks>PG-009, STO-006</remarks>
    public int ExpectedSchemaVersion => _scripts[^1].Version;

    /// <inheritdoc/>
    /// <remarks>PG-005, PG-011, STO-032</remarks>
    public async ValueTask<DbConnection> OpenConnectionAsync(
        ConnectionPlane plane,
        CancellationToken cancellationToken)
    {
        var dataSource = plane switch
        {
            ConnectionPlane.Data => _data,
            ConnectionPlane.Heartbeat => _heartbeat,
            ConnectionPlane.InstanceLoop => _instanceLoop,
            ConnectionPlane.Leader => _leader,
            _ => throw new ArgumentOutOfRangeException(nameof(plane), plane, null),
        };

        return await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The data source of the <see cref="ConnectionPlane.Heartbeat"/> plane, opened with Npgsql's
    /// synchronous calls. PG-005, PG-007, PG-011, STO-043, CTL-003
    /// </remarks>
    public DbConnection OpenHeartbeatConnection() => _heartbeat.OpenConnection();

    /// <inheritdoc/>
    /// <remarks>PG-002, STO-030, STO-043, CTL-003</remarks>
    public int Heartbeat(
        DbConnection connection,
        DbTransaction? transaction,
        Guid instanceId,
        TimeSpan lease,
        int claims15m) =>
        PostgreSqlTaskDialect.Heartbeat(connection, transaction, instanceId, lease, claims15m);

    /// <inheritdoc/>
    /// <remarks>
    /// PostgreSQL has no check of its own: the list is always empty, and the database is not queried.
    /// STO-033, STO-037
    /// </remarks>
    public Task<IReadOnlyList<StartupCheckFinding>> RunStartupChecksAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<StartupCheckFinding>>([]);

    /// <inheritdoc/>
    /// <remarks>PG-009, STO-033, STO-037</remarks>
    public async Task<int?> GetSchemaVersionAsync(CancellationToken cancellationToken)
    {
        var connection = await _data.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = new NpgsqlCommand(PostgreSqlSchema.VersionSql, connection);
            await using (command.ConfigureAwait(false))
            {
                try
                {
                    return (int?)await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (PostgresException exception) when (
                    exception.SqlState is PostgresErrorCodes.InvalidSchemaName
                        or PostgresErrorCodes.UndefinedFunction)
                {
                    return null;
                }
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>PG-009, STO-036</remarks>
    public Task ApplySchemaAsync(CancellationToken cancellationToken) => PostgreSqlSchemaRunner.ApplyAsync(
        _connectionString, _scripts, _dataStatementTimeout, cancellationToken);

    /// <inheritdoc/>
    /// <remarks>PG-008, STO-033</remarks>
    public async Task<StorageDiagnostics> GetDiagnosticsAsync(CancellationToken cancellationToken)
    {
        var connection = await _data.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            return await PostgreSqlDiagnostics.ReadAsync(connection, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Closes the connection pools.</summary>
    public async ValueTask DisposeAsync()
    {
        await _data.DisposeAsync().ConfigureAwait(false);
        await _heartbeat.DisposeAsync().ConfigureAwait(false);
        await _instanceLoop.DisposeAsync().ConfigureAwait(false);
        await _leader.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Closes the connection pools, for a container disposed synchronously.</summary>
    public void Dispose()
    {
        _data.Dispose();
        _heartbeat.Dispose();
        _instanceLoop.Dispose();
        _leader.Dispose();
    }
}
