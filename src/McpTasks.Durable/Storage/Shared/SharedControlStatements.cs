using System.Data;
using System.Data.Common;
using System.Globalization;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Storage.Shared;

/// <summary>
/// The shared control-plane statements, in SQL meant to run on both providers: the only part that
/// differs, the current time, comes from <see cref="ITaskStorageProvider.UtcNowSql"/>. No command
/// sets a timeout: the control connection's limits apply. The caller's token is checked before the
/// round trip and not handed to the driver, so that a cancellation cannot lift those limits.
/// </summary>
/// <remarks>
/// STO-031, STO-040, STO-041, STO-042, STO-043, STO-044, STO-045, STO-046, STO-048, STO-049
/// </remarks>
internal sealed class SharedControlStatements(ITaskStorageProvider storage) : IControlStatements
{
    // STO-034.
    private const int _maxCleanerBatch = 1000;

    // STO-048.
    private const int _maxCountedBacklog = 500_000;

    private const string _markDead =
        """
        UPDATE mcptasks.instances
        SET state = 'dead', dead_reason = @reason
        WHERE instance_id = @instance_id AND state = 'active'
        """;

    // The lease written here is never visible: the heartbeat in the same transaction replaces it.
    private readonly string _insertInstance =
        $"""
        INSERT INTO mcptasks.instances (instance_id, state, lease_expires_at, claims_15m, labels)
        VALUES (@instance_id, 'active', {storage.UtcNowSql}, 0, @labels)
        """;

    // The lowest id is compared by the caller, so the database's own order decides.
    private readonly string _readLowestLiveInstance =
        $"""
        SELECT instance_id FROM mcptasks.instances
        WHERE state = 'active' AND lease_expires_at > {storage.UtcNowSql}
        ORDER BY instance_id
        OFFSET 0 ROWS FETCH NEXT 1 ROWS ONLY
        """;

    // OFFSET ... FETCH is the row limit both databases accept.
    private readonly string _deleteDueFinishedTasks =
        $"""
        DELETE FROM mcptasks.finished_tasks
        WHERE task_id IN (
            SELECT task_id FROM mcptasks.finished_tasks
            WHERE delete_after < {storage.UtcNowSql}
            ORDER BY delete_after
            OFFSET 0 ROWS FETCH NEXT @batch_size ROWS ONLY)
        """;

    // The limit is inside the subquery, so the count stops reading there. ORDER BY follows the
    // delete_after index and is required by OFFSET ... FETCH on SQL Server.
    private readonly string _countDueFinishedTasks =
        $"""
        SELECT COUNT(*) FROM (
            SELECT delete_after FROM mcptasks.finished_tasks
            WHERE delete_after < {storage.UtcNowSql}
            ORDER BY delete_after
            OFFSET 0 ROWS FETCH NEXT @count_limit ROWS ONLY) AS due
        """;

    public void Register(DbConnection connection, Guid instanceId, TimeSpan lease, string? labels)
    {
        // Disposing an uncommitted transaction rolls it back.
        using var transaction = connection.BeginTransaction();

        using (var insert = CreateCommand(connection, _insertInstance))
        {
            insert.Transaction = transaction;
            Add(insert, "@instance_id", DbType.Guid, instanceId);
            Add(insert, "@labels", DbType.String, labels);
            insert.ExecuteNonQuery();
        }

        if (storage.Heartbeat(connection, transaction, instanceId, lease, claims15m: 0) != 1)
        {
            throw new InvalidOperationException("The lease of the new instance row was not set.");
        }

        transaction.Commit();
    }

    public void MarkDead(DbConnection connection, Guid instanceId, InstanceDeadReason reason)
    {
        using var command = CreateCommand(connection, _markDead);
        Add(command, "@reason", DbType.String, StoredValues.From(reason));
        Add(command, "@instance_id", DbType.Guid, instanceId);
        command.ExecuteNonQuery();
    }

    public async Task<bool> IsLeaderAsync(
        DbConnection connection,
        Guid instanceId,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, _readLowestLiveInstance);
        await using (command.ConfigureAwait(false))
        {
            // Null when no instance is live.
            cancellationToken.ThrowIfCancellationRequested();
            var lowest = await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
            return lowest is Guid id && id == instanceId;
        }
    }

    public async Task<int> DeleteDueFinishedTasksAsync(
        DbConnection connection,
        int batchSize,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        var command = CreateCommand(connection, _deleteDueFinishedTasks);
        await using (command.ConfigureAwait(false))
        {
            Add(command, "@batch_size", DbType.Int32, Math.Min(batchSize, _maxCleanerBatch));
            cancellationToken.ThrowIfCancellationRequested();
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task<long> CountDueFinishedTasksAsync(
        DbConnection connection,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, _countDueFinishedTasks);
        await using (command.ConfigureAwait(false))
        {
            Add(command, "@count_limit", DbType.Int32, _maxCountedBacklog);

            // COUNT(*) is a 64-bit value on one database and a 32-bit value on the other.
            cancellationToken.ThrowIfCancellationRequested();
            var count = await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
            return Convert.ToInt64(count, CultureInfo.InvariantCulture);
        }
    }

    private static void Add(DbCommand command, string name, DbType type, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    // No CommandTimeout: it would replace the client-side limit of the connection (STO-046).
    private static DbCommand CreateCommand(DbConnection connection, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        return command;
    }
}
