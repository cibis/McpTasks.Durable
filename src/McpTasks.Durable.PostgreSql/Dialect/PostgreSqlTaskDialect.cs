using System.Data;
using System.Data.Common;
using McpTasks.Durable.Storage.Contracts;
using Npgsql;
using NpgsqlTypes;

namespace McpTasks.Durable.PostgreSql.Dialect;

/// <summary>
/// The thirteen guarantee statements in PostgreSQL. None of them leaves session state behind
/// (PG-006), every time comparison uses the database clock (STO-016), and every duration added to a
/// time is exact elapsed time (PG-012).
/// </summary>
/// <remarks>PG-002, PG-006, PG-012, STO-030</remarks>
internal sealed class PostgreSqlTaskDialect : ITaskDialect
{
    private const string EnqueueSql = """
        INSERT INTO mcptasks.active_tasks
          (task_id, owner_issuer, owner_subject, status, instance_id, tool_name, tool_version,
           request, queued_at, created_at, expires_at)
        VALUES (@id, @issuer, @subject, 'queued', NULL, @tool_name, @tool_version,
           @request, now(), now(), now() + @ttl)
        """;

    private const string LockOwnInstanceSql = """
        SELECT 1 FROM mcptasks.instances
        WHERE instance_id = @me AND state = 'active'
        FOR SHARE
        """;

    // MATERIALIZED: the locking subquery must run once, or the join could exceed its LIMIT.
    // greatest: now() is the start of the claim transaction, which can begin before the enqueue of a
    // task this statement sees has committed; claimed_at is never before queued_at (PG-014), so the
    // queued duration RETURNING gives is never negative (STO-047).
    private const string ClaimSql = """
        WITH next AS MATERIALIZED (
          SELECT task_id FROM mcptasks.active_tasks
          WHERE status = 'queued' AND tool_name = ANY(@my_tools)
          ORDER BY queued_at
          LIMIT least(@free_slots, 16)
          FOR UPDATE SKIP LOCKED)
        UPDATE mcptasks.active_tasks t
        SET status = 'working', instance_id = @me, claimed_at = greatest(now(), t.queued_at),
            status_message = NULL
        FROM next WHERE t.task_id = next.task_id
        RETURNING t.task_id, t.request, t.tool_name, t.tool_version, t.claimed_at - t.queued_at
        """;

    private const string MoveHead = """
        WITH moved AS (
          DELETE FROM mcptasks.active_tasks
          WHERE task_id = @id
        """;

    // ended_at: greatest for the same reason as in the claim. A move can wait on the row lock of a
    // claim that began after it, or see an enqueue or claim that committed after its own start, so
    // now() alone could be before the row's queued_at or claimed_at (PG-014). greatest() ignores the
    // null claimed_at of a queued task. The durations are still clamped at zero: a row claimed by
    // 1.0.0-preview.1, whose claim stored now() as is, can have claimed_at before queued_at. CASE:
    // greatest() ignores nulls, so alone it would give a never-claimed task a run time of zero.
    private const string MoveTail = """

          RETURNING task_id, owner_issuer, owner_subject, instance_id, tool_name,
                    created_at, queued_at, claimed_at, expires_at,
                    greatest(now(), queued_at, claimed_at) AS ended_at)
        INSERT INTO mcptasks.finished_tasks
          (task_id, owner_issuer, owner_subject, instance_id, tool_name, status, terminal_reason,
           status_message, created_at, queued_ms, run_ms, ended_at, result, result_expires_at,
           delete_after)
        SELECT task_id, owner_issuer, owner_subject, instance_id, tool_name, @status, @reason,
               @message, created_at,
               greatest(extract(epoch FROM coalesce(claimed_at, ended_at) - queued_at) * 1000, 0),
               CASE WHEN claimed_at IS NOT NULL
                    THEN greatest(extract(epoch FROM ended_at - claimed_at) * 1000, 0) END,
               ended_at, @result, expires_at, now() + greatest(@ttl, @retention)
        FROM moved
        """;

    private const string MoveSql = MoveHead + MoveTail;

    private const string OwnerMoveSql = MoveHead + " AND instance_id = @me" + MoveTail;

    // CASE: greatest() ignores nulls, so alone it would give a queued task a running time of zero.
    private const string ReadActiveSql = """
        SELECT task_id, owner_issuer, owner_subject, status, instance_id, tool_name, tool_version,
               request, status_message, queued_at, claimed_at, created_at, expires_at,
               CASE WHEN claimed_at IS NOT NULL THEN greatest(now() - claimed_at, interval '0') END
        FROM mcptasks.active_tasks
        WHERE task_id = @id AND owner_issuer = @issuer AND owner_subject = @subject
        """;

    private const string ReadFinishedSql = """
        SELECT task_id, owner_issuer, owner_subject, instance_id, tool_name, status,
               terminal_reason, status_message, created_at, queued_ms, run_ms, ended_at, result,
               result_expires_at, delete_after, result_expires_at - now()
        FROM mcptasks.finished_tasks
        WHERE task_id = @id AND owner_issuer = @issuer AND owner_subject = @subject
          AND result_expires_at > now()
        """;

    private const string HeartbeatSql = """
        UPDATE mcptasks.instances
        SET lease_expires_at = now() + make_interval(secs => @lease_s), claims_15m = @claims_15m
        WHERE instance_id = @me AND state = 'active'
        """;

    private const string ClaimDeliverySql = """
        UPDATE mcptasks.input_requests
        SET delivered_at = now()
        WHERE request_id = @request_id AND delivered_at IS NULL
        """;

    // The request row is locked first. A request removed by a concurrent move is then not found
    // (task not active) instead of looking answered; the task row is not locked, so no deadlock
    // with the move's cascade.
    private const string WriteAnswerSql = """
        WITH target AS MATERIALIZED (
          SELECT ir.request_id
          FROM mcptasks.input_requests ir
          JOIN mcptasks.active_tasks t ON t.task_id = ir.task_id
          WHERE ir.request_id = @request_id AND ir.task_id = @id
            AND t.owner_issuer = @issuer AND t.owner_subject = @subject
          FOR UPDATE OF ir),
        written AS (
          UPDATE mcptasks.input_requests ir
          SET answer = @answer, answered_at = now()
          FROM target
          WHERE ir.request_id = target.request_id AND ir.answered_at IS NULL
          RETURNING ir.request_id)
        SELECT EXISTS (SELECT 1 FROM target), EXISTS (SELECT 1 FROM written)
        """;

    private const string PollInstanceSql = """
        SELECT t.task_id, ir.request_id
        FROM mcptasks.active_tasks t
        LEFT JOIN mcptasks.input_requests ir
               ON ir.task_id = t.task_id AND ir.answered_at IS NOT NULL AND ir.delivered_at IS NULL
        WHERE t.instance_id = @me
        """;

    // The schema records claims only as each instance's claims_15m, so that sum is both numbers.
    private const string AdmissionStatisticsSql = """
        SELECT q.depth,
               CASE WHEN q.oldest IS NOT NULL THEN greatest(now() - q.oldest, interval '0') END,
               c.claims,
               now()
        FROM (SELECT count(*) AS depth, min(queued_at) AS oldest
              FROM mcptasks.active_tasks WHERE status = 'queued') q
        CROSS JOIN (SELECT coalesce(sum(claims_15m), 0)::bigint AS claims
                    FROM mcptasks.instances WHERE state = 'active') c
        """;

    private const string MarkDeadInstancesSql = """
        UPDATE mcptasks.instances
        SET state = 'dead', dead_reason = 'expired'
        WHERE state = 'active' AND lease_expires_at < now()
        """;

    // The head of a reaper move selects and locks one batch; MATERIALIZED as in the claim. Rows
    // another writer holds are skipped and found by a later run.
    private const string SweepHead = """
        WITH batch AS MATERIALIZED (
          SELECT t.task_id,
                 CASE WHEN i.dead_reason IN ('fenced', 'drained') THEN i.dead_reason
                      ELSE 'instance_dead' END AS reason
          FROM mcptasks.active_tasks t
          LEFT JOIN mcptasks.instances i ON i.instance_id = t.instance_id
          WHERE t.instance_id IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM mcptasks.instances a
                            WHERE a.instance_id = t.instance_id AND a.state = 'active')
          LIMIT least(@batch_size, 500)
          FOR UPDATE OF t SKIP LOCKED),
        """;

    private const string ExpireHead = """
        WITH batch AS MATERIALIZED (
          SELECT task_id, 'ttl' AS reason
          FROM mcptasks.active_tasks
          WHERE expires_at < now()
          ORDER BY expires_at
          LIMIT least(@batch_size, 500)
          FOR UPDATE SKIP LOCKED),
        """;

    // The move (§5.2) for a locked batch: the delete, then the insert. No status message: the
    // reason is what clients are told. RETURNING gives the moved tasks from the moving statement
    // itself, as stored (STO-050). ended_at as in the move (PG-014).
    // result_expires_at of a ttl move (STO-013): the row's TTL, a difference of two times and so an
    // interval with days, is added as seconds to stay exact elapsed time (PG-012).
    private const string ReaperDeleteCte = """

        moved AS (
          DELETE FROM mcptasks.active_tasks d
          USING batch
          WHERE d.task_id = batch.task_id
          RETURNING d.task_id, d.owner_issuer, d.owner_subject, d.instance_id, d.tool_name,
                    d.created_at, d.queued_at, d.claimed_at, d.expires_at, batch.reason,
                    greatest(now(), d.queued_at, d.claimed_at) AS ended_at)
        """;

    private const string ReaperInsert = """

        INSERT INTO mcptasks.finished_tasks
          (task_id, owner_issuer, owner_subject, instance_id, tool_name, status, terminal_reason,
           status_message, created_at, queued_ms, run_ms, ended_at, result, result_expires_at,
           delete_after)
        SELECT task_id, owner_issuer, owner_subject, instance_id, tool_name, 'failed', reason,
               NULL, created_at,
               greatest(extract(epoch FROM coalesce(claimed_at, ended_at) - queued_at) * 1000, 0),
               CASE WHEN claimed_at IS NOT NULL
                    THEN greatest(extract(epoch FROM ended_at - claimed_at) * 1000, 0) END,
               ended_at, NULL,
               CASE WHEN reason = 'ttl'
                    THEN least(
                           now() + make_interval(secs => extract(epoch FROM expires_at - created_at)),
                           now() + greatest(@ttl, @retention))
                    ELSE expires_at END,
               now() + greatest(@ttl, @retention)
        FROM moved
        RETURNING task_id, terminal_reason, owner_issuer, owner_subject, tool_name, queued_ms,
                  run_ms, ended_at, instance_id
        """;

    private const string SweepSql = SweepHead + ReaperDeleteCte + ReaperInsert;

    private const string ExpireSql = ExpireHead + ReaperDeleteCte + ReaperInsert;

    private const string DeleteDeadInstancesSql = """
        DELETE FROM mcptasks.instances i
        WHERE i.state = 'dead'
          AND NOT EXISTS (SELECT 1 FROM mcptasks.active_tasks t WHERE t.instance_id = i.instance_id)
        """;

    /// <inheritdoc/>
    /// <remarks>PG-002, STO-030</remarks>
    public async Task EnqueueAsync(DbConnection connection, NewTask task, CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, EnqueueSql);
        await using (command.ConfigureAwait(false))
        {
            var parameters = command.Parameters;
            parameters.AddWithValue("id", NpgsqlDbType.Uuid, task.TaskId);
            parameters.AddWithValue("issuer", NpgsqlDbType.Text, task.OwnerIssuer);
            parameters.AddWithValue("subject", NpgsqlDbType.Text, task.OwnerSubject);
            parameters.AddWithValue("tool_name", NpgsqlDbType.Text, task.ToolName);
            parameters.AddWithValue("tool_version", NpgsqlDbType.Text, task.ToolVersion);
            parameters.AddWithValue("request", NpgsqlDbType.Bytea, task.Request);
            AddElapsed(parameters, "ttl", task.Ttl);

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    /// <remarks>PG-002, PG-014, STO-030, STO-047</remarks>
    public async Task<ClaimResult> ClaimAsync(
        DbConnection connection,
        Guid instanceId,
        IReadOnlyCollection<string> toolNames,
        int maxTasks,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxTasks);

        // Disposing an uncommitted transaction rolls it back.
        var transaction = await ((NpgsqlConnection)connection)
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            var lockCommand = CreateCommand(connection, LockOwnInstanceSql, transaction);
            await using (lockCommand.ConfigureAwait(false))
            {
                lockCommand.Parameters.AddWithValue("me", NpgsqlDbType.Uuid, instanceId);

                if (await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
                {
                    return ClaimResult.InstanceNotActive;
                }
            }

            var tasks = new List<ClaimedTask>();

            var claimCommand = CreateCommand(connection, ClaimSql, transaction);
            await using (claimCommand.ConfigureAwait(false))
            {
                var parameters = claimCommand.Parameters;
                parameters.AddWithValue("me", NpgsqlDbType.Uuid, instanceId);
                parameters.AddWithValue("my_tools", NpgsqlDbType.Array | NpgsqlDbType.Text, toolNames.ToArray());
                parameters.AddWithValue("free_slots", NpgsqlDbType.Integer, maxTasks);

                var reader = await claimCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        tasks.Add(new ClaimedTask(
                            reader.GetGuid(0),
                            reader.GetFieldValue<byte[]>(1),
                            reader.GetString(2),
                            reader.GetString(3))
                        {
                            QueuedFor = reader.GetFieldValue<TimeSpan>(4),
                        });
                    }
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            return new ClaimResult(true, tasks);
        }
    }

    /// <inheritdoc/>
    /// <remarks>PG-002, PG-014, STO-010, STO-011, STO-012, STO-013</remarks>
    public async Task<MoveOutcome> MoveAsync(
        DbConnection connection,
        MoveRequest request,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, request.OwnerInstanceId is null ? MoveSql : OwnerMoveSql);
        await using (command.ConfigureAwait(false))
        {
            var parameters = command.Parameters;
            parameters.AddWithValue("id", NpgsqlDbType.Uuid, request.TaskId);
            parameters.AddWithValue("status", NpgsqlDbType.Text, StoredValues.From(request.Status));
            parameters.AddWithValue("reason", NpgsqlDbType.Text, OrDbNull(StoredValues.From(request.Reason)));
            parameters.AddWithValue("message", NpgsqlDbType.Text, OrDbNull(request.StatusMessage));
            parameters.AddWithValue(
                "result",
                NpgsqlDbType.Bytea,
                request.Result is { } result ? result : DBNull.Value);
            AddElapsed(parameters, "ttl", request.TaskTtl);
            AddElapsed(parameters, "retention", request.FinishedRetention);

            if (request.OwnerInstanceId is { } owner)
            {
                parameters.AddWithValue("me", NpgsqlDbType.Uuid, owner);
            }

            var inserted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            return inserted == 0 ? MoveOutcome.AlreadyEnded : MoveOutcome.Moved;
        }
    }

    /// <inheritdoc/>
    /// <remarks>PG-002, STO-015, STO-021, STO-026</remarks>
    public async Task<TaskSnapshot?> ReadAsync(
        DbConnection connection,
        Guid taskId,
        string ownerIssuer,
        string ownerSubject,
        CancellationToken cancellationToken)
    {
        // Two statements, active first: a task that ends in between is found by the second.
        return await ReadOneAsync(
                connection, ReadActiveSql, taskId, ownerIssuer, ownerSubject, ToActive, cancellationToken)
                .ConfigureAwait(false)
            ?? await ReadOneAsync(
                connection, ReadFinishedSql, taskId, ownerIssuer, ownerSubject, ToFinished, cancellationToken)
                .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>PG-002, STO-016, STO-030</remarks>
    public async Task<int> HeartbeatAsync(
        DbConnection connection,
        Guid instanceId,
        TimeSpan lease,
        int claims15m,
        CancellationToken cancellationToken)
    {
        var command = CreateHeartbeatCommand(connection, null, instanceId, lease, claims15m);
        await using (command.ConfigureAwait(false))
        {
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// <see cref="HeartbeatAsync"/> with Npgsql's synchronous calls only, so that it runs on the
    /// calling thread. It joins <paramref name="transaction"/> when given and does not end it.
    /// </summary>
    /// <remarks>PG-002, STO-016, STO-030, STO-043</remarks>
    public static int Heartbeat(
        DbConnection connection,
        DbTransaction? transaction,
        Guid instanceId,
        TimeSpan lease,
        int claims15m)
    {
        using var command = CreateHeartbeatCommand(
            connection, (NpgsqlTransaction?)transaction, instanceId, lease, claims15m);

        return command.ExecuteNonQuery();
    }

    /// <inheritdoc/>
    /// <remarks>PG-002, STO-030</remarks>
    public async Task<DeliveryClaimOutcome> ClaimDeliveryAsync(
        DbConnection connection,
        Guid requestId,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, ClaimDeliverySql);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("request_id", NpgsqlDbType.Uuid, requestId);

            var updated = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            return updated == 0 ? DeliveryClaimOutcome.AlreadyDelivered : DeliveryClaimOutcome.Claimed;
        }
    }

    /// <inheritdoc/>
    /// <remarks>PG-002, STO-030</remarks>
    public async Task<AnswerWriteOutcome> WriteAnswerAsync(
        DbConnection connection,
        Guid taskId,
        Guid requestId,
        string ownerIssuer,
        string ownerSubject,
        ReadOnlyMemory<byte> answer,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, WriteAnswerSql);
        await using (command.ConfigureAwait(false))
        {
            var parameters = command.Parameters;
            parameters.AddWithValue("id", NpgsqlDbType.Uuid, taskId);
            parameters.AddWithValue("request_id", NpgsqlDbType.Uuid, requestId);
            parameters.AddWithValue("issuer", NpgsqlDbType.Text, ownerIssuer);
            parameters.AddWithValue("subject", NpgsqlDbType.Text, ownerSubject);
            parameters.AddWithValue("answer", NpgsqlDbType.Bytea, answer);

            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                // The statement always returns one row: found, written.
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

                if (reader.GetBoolean(1))
                {
                    return AnswerWriteOutcome.Written;
                }

                return reader.GetBoolean(0)
                    ? AnswerWriteOutcome.AlreadyAnswered
                    : AnswerWriteOutcome.TaskNotActive;
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>PG-002, STO-030</remarks>
    public async Task<IReadOnlyList<InstancePollRow>> PollInstanceAsync(
        DbConnection connection,
        Guid instanceId,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, PollInstanceSql);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("me", NpgsqlDbType.Uuid, instanceId);

            var rows = new List<InstancePollRow>();

            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    rows.Add(new InstancePollRow(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1)));
                }
            }

            return rows;
        }
    }

    /// <inheritdoc/>
    /// <remarks>PG-002, STO-016, STO-030</remarks>
    public async Task<QueueStatistics> ReadAdmissionStatisticsAsync(
        DbConnection connection,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, AdmissionStatisticsSql);
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                // Aggregates: always one row.
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

                var claims = reader.GetInt64(2);

                return new QueueStatistics(
                    Depth: reader.GetInt64(0),
                    OldestQueuedAge: reader.IsDBNull(1) ? null : reader.GetFieldValue<TimeSpan>(1),
                    Claims15mSum: claims,
                    ClaimsInWindow: claims,
                    ReadAt: reader.GetFieldValue<DateTimeOffset>(3));
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>PG-002, STO-016, STO-030</remarks>
    public Task<int> MarkDeadInstancesAsync(DbConnection connection, CancellationToken cancellationToken) =>
        ExecuteAsync(connection, MarkDeadInstancesSql, cancellationToken);

    /// <inheritdoc/>
    /// <remarks>PG-002, PG-014, STO-010, STO-013, STO-030, STO-034, STO-038, STO-050</remarks>
    public async Task<SweepResult> SweepOrphanedTasksAsync(
        DbConnection connection,
        ReaperMoveRequest request,
        CancellationToken cancellationToken) =>
        new(await ReapAsync(connection, SweepSql, request, cancellationToken).ConfigureAwait(false));

    /// <inheritdoc/>
    /// <remarks>PG-002, PG-014, STO-010, STO-013, STO-016, STO-030, STO-034, STO-038, STO-050</remarks>
    public Task<IReadOnlyList<ReapedTask>> ExpireTasksAsync(
        DbConnection connection,
        ReaperMoveRequest request,
        CancellationToken cancellationToken) =>
        ReapAsync(connection, ExpireSql, request, cancellationToken);

    /// <inheritdoc/>
    /// <remarks>PG-002, STO-030</remarks>
    public Task<int> DeleteDeadInstancesAsync(DbConnection connection, CancellationToken cancellationToken) =>
        ExecuteAsync(connection, DeleteDeadInstancesSql, cancellationToken);

    private static NpgsqlCommand CreateCommand(
        DbConnection connection,
        string sql,
        NpgsqlTransaction? transaction = null) =>
        new(sql, (NpgsqlConnection)connection, transaction);

    private static NpgsqlCommand CreateHeartbeatCommand(
        DbConnection connection,
        NpgsqlTransaction? transaction,
        Guid instanceId,
        TimeSpan lease,
        int claims15m)
    {
        var command = CreateCommand(connection, HeartbeatSql, transaction);
        var parameters = command.Parameters;
        parameters.AddWithValue("me", NpgsqlDbType.Uuid, instanceId);
        parameters.AddWithValue("lease_s", NpgsqlDbType.Double, lease.TotalSeconds);
        parameters.AddWithValue("claims_15m", NpgsqlDbType.Integer, claims15m);

        return command;
    }

    private static object OrDbNull(string? value) => value is null ? DBNull.Value : value;

    // A duration that is added to a time. Sent as time only: Npgsql sends a TimeSpan with its whole
    // days as interval days, and timestamptz + days follows the session time zone, so a day across a
    // clock change would be 23 or 25 hours (PG-012).
    private static void AddElapsed(NpgsqlParameterCollection parameters, string name, TimeSpan duration) =>
        parameters.AddWithValue(
            name,
            NpgsqlDbType.Interval,
            new NpgsqlInterval(months: 0, days: 0, time: duration.Ticks / TimeSpan.TicksPerMicrosecond));

    private static async Task<int> ExecuteAsync(
        DbConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, sql);
        await using (command.ConfigureAwait(false))
        {
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Runs a reaper move, one statement in its own transaction, and returns what it moved.
    private static async Task<IReadOnlyList<ReapedTask>> ReapAsync(
        DbConnection connection,
        string sql,
        ReaperMoveRequest request,
        CancellationToken cancellationToken)
    {
        var command = CreateReaperMoveCommand(connection, sql, request);
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                var tasks = new List<ReapedTask>();

                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    tasks.Add(ToReaped(reader));
                }

                // Reads to the end of the command: the rows arrive before the commit, and a failed
                // commit must throw before any task is returned (STO-050).
                await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);

                return tasks;
            }
        }
    }

    // Column order of ReaperInsert's RETURNING.
    private static ReapedTask ToReaped(NpgsqlDataReader reader) => new(
        TaskId: reader.GetGuid(0),
        Reason: StoredValues.ToTerminalReason(reader.GetString(1)),
        Ended: new EndedTaskSummary(
            OwnerIssuer: reader.GetString(2),
            OwnerSubject: reader.GetString(3),
            ToolName: reader.GetString(4),
            QueuedDuration: TimeSpan.FromMilliseconds(reader.GetInt64(5)),
            RunDuration: reader.IsDBNull(6) ? null : TimeSpan.FromMilliseconds(reader.GetInt64(6)),
            EndedAt: reader.GetFieldValue<DateTimeOffset>(7)))
    {
        InstanceId = reader.IsDBNull(8) ? null : reader.GetGuid(8),
    };

    private static NpgsqlCommand CreateReaperMoveCommand(
        DbConnection connection,
        string sql,
        ReaperMoveRequest request)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(request.BatchSize);

        var command = CreateCommand(connection, sql);
        var parameters = command.Parameters;
        parameters.AddWithValue("batch_size", NpgsqlDbType.Integer, request.BatchSize);
        AddElapsed(parameters, "ttl", request.TaskTtl);
        AddElapsed(parameters, "retention", request.FinishedRetention);

        return command;
    }

    private static async Task<TaskSnapshot?> ReadOneAsync(
        DbConnection connection,
        string sql,
        Guid taskId,
        string ownerIssuer,
        string ownerSubject,
        Func<NpgsqlDataReader, TaskSnapshot> map,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, sql);
        await using (command.ConfigureAwait(false))
        {
            var parameters = command.Parameters;
            parameters.AddWithValue("id", NpgsqlDbType.Uuid, taskId);
            parameters.AddWithValue("issuer", NpgsqlDbType.Text, ownerIssuer);
            parameters.AddWithValue("subject", NpgsqlDbType.Text, ownerSubject);

            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? map(reader) : null;
            }
        }
    }

    // Column order of ReadActiveSql.
    private static ActiveTaskSnapshot ToActive(NpgsqlDataReader reader) => new(new ActiveTaskRow(
        TaskId: reader.GetGuid(0),
        OwnerIssuer: reader.GetString(1),
        OwnerSubject: reader.GetString(2),
        Status: StoredValues.ToActiveTaskStatus(reader.GetString(3)),
        InstanceId: reader.IsDBNull(4) ? null : reader.GetGuid(4),
        ToolName: reader.GetString(5),
        ToolVersion: reader.GetString(6),
        Request: reader.GetFieldValue<byte[]>(7),
        StatusMessage: reader.IsDBNull(8) ? null : reader.GetString(8),
        QueuedAt: reader.GetFieldValue<DateTimeOffset>(9),
        ClaimedAt: reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
        CreatedAt: reader.GetFieldValue<DateTimeOffset>(11),
        ExpiresAt: reader.GetFieldValue<DateTimeOffset>(12)))
    {
        RunningTime = reader.IsDBNull(13) ? null : reader.GetFieldValue<TimeSpan>(13),
    };

    // Column order of ReadFinishedSql.
    private static FinishedTaskSnapshot ToFinished(NpgsqlDataReader reader)
    {
        // Not a conditional expression: a null byte[] would convert to an empty, non-null memory.
        ReadOnlyMemory<byte>? result = null;
        if (!reader.IsDBNull(12))
        {
            result = reader.GetFieldValue<byte[]>(12);
        }

        return new FinishedTaskSnapshot(new FinishedTaskRow(
            TaskId: reader.GetGuid(0),
            OwnerIssuer: reader.GetString(1),
            OwnerSubject: reader.GetString(2),
            InstanceId: reader.IsDBNull(3) ? null : reader.GetGuid(3),
            ToolName: reader.GetString(4),
            Status: StoredValues.ToTerminalStatus(reader.GetString(5)),
            TerminalReason: StoredValues.ToTerminalReason(reader.IsDBNull(6) ? null : reader.GetString(6)),
            StatusMessage: reader.IsDBNull(7) ? null : reader.GetString(7),
            CreatedAt: reader.GetFieldValue<DateTimeOffset>(8),
            QueuedMs: reader.GetInt64(9),
            RunMs: reader.IsDBNull(10) ? null : reader.GetInt64(10),
            EndedAt: reader.GetFieldValue<DateTimeOffset>(11),
            Result: result,
            ResultExpiresAt: reader.GetFieldValue<DateTimeOffset>(13),
            DeleteAfter: reader.GetFieldValue<DateTimeOffset>(14)))
        {
            ResultLifetimeRemaining = reader.GetFieldValue<TimeSpan>(15),
        };
    }
}
