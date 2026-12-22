using System.Data;
using System.Data.Common;
using System.Globalization;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Storage.Shared;

/// <summary>
/// The shared control-plane statements, in SQL meant to run on both SQL providers: the only part that
/// differs, the current time, comes from <see cref="ITaskStorageProvider.UtcNowSql"/>. No command
/// sets a timeout: the control connection's limits apply. The caller's token is checked before the
/// round trip and not handed to the driver, so that a cancellation cannot lift those limits.
/// </summary>
/// <remarks>
/// STO-031, STO-040, STO-041, STO-042, STO-043, STO-044, STO-045, STO-046, STO-048, STO-049,
/// STO-056, STO-057, STO-058, STO-059, STO-061
/// </remarks>
internal sealed class SharedControlStatements(ITaskStorageProvider storage) : IControlStatements
{
    // STO-034.
    private const int _maxCleanerBatch = 1000;

    // STO-048.
    private const int _maxCountedBacklog = 500_000;

    // STO-057.
    private const int _maxUnfinishedBatch = 1000;

    // STO-061.
    private const int _maxStaleAgeSeconds = 3600;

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

    // The reads for the scheduled leader return the database's now with their rows: the one-row
    // derived table gives it, and the outer join keeps that row when nothing matches (the row's
    // other columns are then NULL). The order is the database's own, so the first live instance is
    // the leader by the rule of the leader check.
    private readonly string _readLiveInstances =
        $"""
        SELECT n.db_now, i.instance_id, i.lease_expires_at
        FROM (SELECT {storage.UtcNowSql} AS db_now) AS n
        LEFT JOIN mcptasks.instances AS i
            ON i.state = 'active' AND i.lease_expires_at > n.db_now
        ORDER BY i.instance_id
        """;

    // Two texts rather than "@after IS NULL OR ...", so that each pages along the primary key.
    private readonly string _readFirstUnfinishedTasks = UnfinishedTasksSql(storage.UtcNowSql, string.Empty);

    private readonly string _readNextUnfinishedTasks =
        UnfinishedTasksSql(storage.UtcNowSql, "WHERE task_id > @after");

    private const string _readUnfinishedTask =
        """
        SELECT task_id, tool_name, status, expires_at
        FROM mcptasks.active_tasks
        WHERE task_id = @task_id
        """;

    // The one-row derived table gives the database's now and the join keeps it when nothing matches
    // (tool_name is then NULL). The age test is inside the join, against that same now, with the
    // literal status of the claim index so that the filtered index applies.
    private readonly string _readStaleQueuedTools =
        $"""
        SELECT DISTINCT n.db_now, t.tool_name
        FROM (SELECT {storage.UtcNowSql} AS db_now) AS n
        LEFT JOIN mcptasks.active_tasks AS t
            ON t.status = 'queued' AND t.queued_at <= {storage.SubtractSecondsSql("n.db_now", "@min_age_seconds")}
        ORDER BY t.tool_name
        """;

    // MIN follows the delete_after index.
    private readonly string _readEarliestDeleteAfter =
        $"""
        SELECT {storage.UtcNowSql}, (SELECT MIN(delete_after) FROM mcptasks.finished_tasks)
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

    public async Task<LiveInstances> ReadLiveInstancesAsync(
        DbConnection connection,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, _readLiveInstances);
        await using (command.ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reader = await command.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                var instances = new List<InstanceLease>();
                DateTimeOffset? now = null;
                while (await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    now ??= ReadUtc(reader, 0);
                    if (!reader.IsDBNull(1))
                    {
                        instances.Add(new InstanceLease(reader.GetGuid(1), ReadUtc(reader, 2)));
                    }
                }

                return new LiveInstances(
                    instances,
                    instances.Count > 0 ? instances[0].InstanceId : null,
                    now ?? throw new InvalidOperationException("The read returned no row."));
            }
        }
    }

    public async Task<UnfinishedTasksPage> ReadUnfinishedTasksAsync(
        DbConnection connection,
        Guid? after,
        int batchSize,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(batchSize, _maxUnfinishedBatch);

        var command = CreateCommand(
            connection, after is null ? _readFirstUnfinishedTasks : _readNextUnfinishedTasks);
        await using (command.ConfigureAwait(false))
        {
            Add(command, "@batch_size", DbType.Int32, batchSize);
            if (after is { } afterId)
            {
                Add(command, "@after", DbType.Guid, afterId);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var reader = await command.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                var tasks = new List<UnfinishedTask>();
                DateTimeOffset? now = null;
                while (await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    now ??= ReadUtc(reader, 0);
                    if (!reader.IsDBNull(1))
                    {
                        tasks.Add(ReadUnfinishedTask(reader, 1));
                    }
                }

                return new UnfinishedTasksPage(
                    tasks, now ?? throw new InvalidOperationException("The read returned no row."));
            }
        }
    }

    public async Task<UnfinishedTask?> ReadUnfinishedTaskAsync(
        DbConnection connection,
        Guid taskId,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, _readUnfinishedTask);
        await using (command.ConfigureAwait(false))
        {
            Add(command, "@task_id", DbType.Guid, taskId);
            cancellationToken.ThrowIfCancellationRequested();
            var reader = await command.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                return await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false)
                    ? ReadUnfinishedTask(reader, 0)
                    : null;
            }
        }
    }

    public async Task<StaleQueuedTools> ReadStaleQueuedToolsAsync(
        DbConnection connection,
        TimeSpan minAge,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minAge, TimeSpan.FromSeconds(1));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minAge, TimeSpan.FromSeconds(_maxStaleAgeSeconds));
        if (minAge.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minAge), minAge, "The age must be whole seconds.");
        }

        var command = CreateCommand(connection, _readStaleQueuedTools);
        await using (command.ConfigureAwait(false))
        {
            Add(command, "@min_age_seconds", DbType.Int32, (int)minAge.TotalSeconds);
            cancellationToken.ThrowIfCancellationRequested();
            var reader = await command.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                var names = new List<string>();
                DateTimeOffset? now = null;
                while (await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    now ??= ReadUtc(reader, 0);
                    if (!reader.IsDBNull(1))
                    {
                        names.Add(reader.GetString(1));
                    }
                }

                return new StaleQueuedTools(
                    names, now ?? throw new InvalidOperationException("The read returned no row."));
            }
        }
    }

    public async Task<EarliestDeleteAfter> ReadEarliestDeleteAfterAsync(
        DbConnection connection,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, _readEarliestDeleteAfter);
        await using (command.ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reader = await command.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("The read returned no row.");
                }

                return new EarliestDeleteAfter(
                    reader.IsDBNull(1) ? null : ReadUtc(reader, 1),
                    ReadUtc(reader, 0));
            }
        }
    }

    // Columns from `first`: task_id, tool_name, status, expires_at.
    private static UnfinishedTask ReadUnfinishedTask(DbDataReader reader, int first) =>
        new(
            reader.GetGuid(first),
            reader.GetString(first + 1),
            reader.GetString(first + 2) == StoredValues.From(ActiveTaskStatus.Queued),
            ReadUtc(reader, first + 3));

    // Time columns and the clock expression are read as DateTime and taken as UTC (contract README).
    private static DateTimeOffset ReadUtc(DbDataReader reader, int ordinal) =>
        new(DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc));

    private static string UnfinishedTasksSql(string utcNowSql, string where) =>
        $"""
        SELECT n.db_now, t.task_id, t.tool_name, t.status, t.expires_at
        FROM (SELECT {utcNowSql} AS db_now) AS n
        LEFT JOIN (
            SELECT task_id, tool_name, status, expires_at
            FROM mcptasks.active_tasks
            {where}
            ORDER BY task_id
            OFFSET 0 ROWS FETCH NEXT @batch_size ROWS ONLY) AS t ON 1 = 1
        ORDER BY t.task_id
        """;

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
