using System.Data.Common;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Data.SqlClient;
using static McpTasks.Durable.SqlServer.Dialect.SqlServerCommands;

namespace McpTasks.Durable.SqlServer.Dialect;

/// <summary>The thirteen statements on SQL Server.</summary>
/// <remarks>STO-030, SQL-002</remarks>
internal sealed class SqlServerTaskDialect : ITaskDialect
{
    // One claim never takes more, so that a backlog spreads over instances and locks stay short.
    private const int MaxClaimBatch = 16;

    private const int OwnerLength = 400;
    private const int ToolLength = 256;
    private const int StatusLength = 16;

    /// <inheritdoc />
    /// <remarks>SQL-015: an owner, tool name or version longer than its column is refused.</remarks>
    public Task EnqueueAsync(DbConnection connection, NewTask task, CancellationToken cancellationToken) =>
        ExecuteAsync(
            connection,
            SqlServerStatements.Enqueue,
            command =>
            {
                RefuseTooLong(task.OwnerIssuer, OwnerLength, "owner issuer");
                RefuseTooLong(task.OwnerSubject, OwnerLength, "owner subject");
                RefuseTooLong(task.ToolName, ToolLength, "tool name");
                RefuseTooLong(task.ToolVersion, ToolLength, "tool version");
                command.AddGuid("@task_id", task.TaskId);
                AddOwner(command, task.OwnerIssuer, task.OwnerSubject);
                command.AddText("@tool_name", task.ToolName, ToolLength);
                command.AddText("@tool_version", task.ToolVersion, ToolLength);
                command.AddBytes("@request", task.Request);
                command.AddDuration("@ttl", task.Ttl);
            },
            cancellationToken);

    /// <inheritdoc />
    /// <remarks>STO-047, SQL-002, SQL-017</remarks>
    public Task<ClaimResult> ClaimAsync(
        DbConnection connection,
        Guid instanceId,
        IReadOnlyCollection<string> toolNames,
        int maxTasks,
        CancellationToken cancellationToken) =>
        CancellableAsync(
            connection,
            async () =>
            {
                var command = Create(connection, SqlServerStatements.Claim);
                await using (command.ConfigureAwait(false))
                {
                    command.AddGuid("@instance_id", instanceId);
                    command.AddInt("@max_tasks", Math.Min(maxTasks, MaxClaimBatch));
                    command.AddToolNames("@tools", toolNames, ToolLength);

                    var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    await using (reader.ConfigureAwait(false))
                    {
                        var active = await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                            && reader.GetBoolean(0);
                        var tasks = new List<ClaimedTask>();
                        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                tasks.Add(new ClaimedTask(
                                    reader.GetGuid(0),
                                    reader.GetFieldValue<byte[]>(1),
                                    reader.GetString(2),
                                    reader.GetString(3))
                                {
                                    QueuedFor = reader.GetMicroseconds(4),
                                });
                            }

                            // The commit follows the rows: its failure must surface before the
                            // tasks are reported as claimed.
                            while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                            {
                            }
                        }

                        return active ? new ClaimResult(true, tasks) : ClaimResult.InstanceNotActive;
                    }
                }
            },
            cancellationToken);

    /// <inheritdoc />
    /// <remarks>STO-010, STO-011, STO-012, STO-013, SQL-017</remarks>
    public async Task<MoveOutcome> MoveAsync(
        DbConnection connection,
        MoveRequest request,
        CancellationToken cancellationToken)
    {
        var moved = await ScalarAsync(
            connection,
            request.OwnerInstanceId is null ? SqlServerStatements.Move : SqlServerStatements.OwnerMove,
            command =>
            {
                command.AddGuid("@task_id", request.TaskId);
                command.AddText("@status", StoredValues.From(request.Status), StatusLength);
                command.AddText("@reason", StoredValues.From(request.Reason), StatusLength);
                command.AddText("@message", request.StatusMessage, -1);
                command.AddBytes("@result", request.Result);
                AddKeep(command, request.TaskTtl, request.FinishedRetention);
                if (request.OwnerInstanceId is { } owner)
                {
                    command.AddGuid("@owner_instance_id", owner);
                }
            },
            cancellationToken).ConfigureAwait(false);
        return moved > 0 ? MoveOutcome.Moved : MoveOutcome.AlreadyEnded;
    }

    /// <inheritdoc />
    /// <remarks>STO-015, STO-021, STO-026</remarks>
    public Task<TaskSnapshot?> ReadAsync(
        DbConnection connection,
        Guid taskId,
        string ownerIssuer,
        string ownerSubject,
        CancellationToken cancellationToken) =>
        CancellableAsync(
            connection,
            async () =>
            {
                var command = Create(connection, SqlServerStatements.Read);
                await using (command.ConfigureAwait(false))
                {
                    command.AddGuid("@task_id", taskId);
                    AddOwner(command, ownerIssuer, ownerSubject);

                    var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    await using (reader.ConfigureAwait(false))
                    {
                        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            return ReadActive(reader);
                        }

                        return await reader.NextResultAsync(cancellationToken).ConfigureAwait(false)
                            && await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                                ? ReadFinished(reader)
                                : (TaskSnapshot?)null;
                    }
                }
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<int> HeartbeatAsync(
        DbConnection connection,
        Guid instanceId,
        TimeSpan lease,
        int claims15m,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            connection,
            SqlServerStatements.Heartbeat,
            command => BindHeartbeat(command, instanceId, lease, claims15m),
            cancellationToken);

    /// <summary>
    /// Operation 5 with SqlClient's synchronous call, joining <paramref name="transaction"/>.
    /// </summary>
    /// <remarks>STO-043</remarks>
    public static int Heartbeat(
        DbConnection connection,
        DbTransaction? transaction,
        Guid instanceId,
        TimeSpan lease,
        int claims15m)
    {
        using var command = Create(connection, SqlServerStatements.Heartbeat);
        command.Transaction = (SqlTransaction?)transaction;
        BindHeartbeat(command, instanceId, lease, claims15m);
        return command.ExecuteNonQuery();
    }

    /// <inheritdoc />
    public async Task<DeliveryClaimOutcome> ClaimDeliveryAsync(
        DbConnection connection,
        Guid requestId,
        CancellationToken cancellationToken)
    {
        var rows = await ExecuteAsync(
            connection,
            SqlServerStatements.ClaimDelivery,
            command => command.AddGuid("@request_id", requestId),
            cancellationToken).ConfigureAwait(false);
        return rows == 1 ? DeliveryClaimOutcome.Claimed : DeliveryClaimOutcome.AlreadyDelivered;
    }

    /// <inheritdoc />
    public async Task<AnswerWriteOutcome> WriteAnswerAsync(
        DbConnection connection,
        Guid taskId,
        Guid requestId,
        string ownerIssuer,
        string ownerSubject,
        ReadOnlyMemory<byte> answer,
        CancellationToken cancellationToken)
    {
        var outcome = await ScalarAsync(
            connection,
            SqlServerStatements.WriteAnswer,
            command =>
            {
                command.AddGuid("@task_id", taskId);
                command.AddGuid("@request_id", requestId);
                AddOwner(command, ownerIssuer, ownerSubject);
                command.AddBytes("@answer", answer);
            },
            cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            0 => AnswerWriteOutcome.Written,
            1 => AnswerWriteOutcome.AlreadyAnswered,
            _ => AnswerWriteOutcome.TaskNotActive,
        };
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<InstancePollRow>> PollInstanceAsync(
        DbConnection connection,
        Guid instanceId,
        CancellationToken cancellationToken) =>
        CancellableAsync<IReadOnlyList<InstancePollRow>>(
            connection,
            async () =>
            {
                var command = Create(connection, SqlServerStatements.PollInstance);
                await using (command.ConfigureAwait(false))
                {
                    command.AddGuid("@instance_id", instanceId);
                    var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    await using (reader.ConfigureAwait(false))
                    {
                        var rows = new List<InstancePollRow>();
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            rows.Add(new InstancePollRow(
                                reader.GetGuid(0),
                                reader.IsDBNull(1) ? null : reader.GetGuid(1)));
                        }

                        return rows;
                    }
                }
            },
            cancellationToken);

    /// <inheritdoc />
    /// <remarks>STO-039</remarks>
    public Task<QueueStatistics> ReadAdmissionStatisticsAsync(
        DbConnection connection,
        CancellationToken cancellationToken) =>
        CancellableAsync(
            connection,
            async () =>
            {
                var command = Create(connection, SqlServerStatements.AdmissionStatistics);
                await using (command.ConfigureAwait(false))
                {
                    var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    await using (reader.ConfigureAwait(false))
                    {
                        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                        var claims = reader.GetInt64(2);
                        return new QueueStatistics(
                            reader.GetInt64(0),
                            reader.GetMicroseconds(1),
                            claims,
                            claims,
                            reader.GetUtcTime(3));
                    }
                }
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<int> MarkDeadInstancesAsync(DbConnection connection, CancellationToken cancellationToken) =>
        ExecuteAsync(connection, SqlServerStatements.MarkDead, _ => { }, cancellationToken);

    /// <inheritdoc />
    /// <remarks>STO-030, STO-034, STO-038, STO-050, SQL-009, SQL-017</remarks>
    public async Task<SweepResult> SweepOrphanedTasksAsync(
        DbConnection connection,
        ReaperMoveRequest request,
        CancellationToken cancellationToken) =>
        new(await ReapAsync(connection, SqlServerStatements.Sweep, request, cancellationToken)
            .ConfigureAwait(false));

    /// <inheritdoc />
    /// <remarks>STO-013, STO-034, STO-038, STO-050, SQL-009, SQL-017</remarks>
    public Task<IReadOnlyList<ReapedTask>> ExpireTasksAsync(
        DbConnection connection,
        ReaperMoveRequest request,
        CancellationToken cancellationToken) =>
        ReapAsync(connection, SqlServerStatements.Expire, request, cancellationToken);

    /// <inheritdoc />
    public Task<int> DeleteDeadInstancesAsync(DbConnection connection, CancellationToken cancellationToken) =>
        ExecuteAsync(connection, SqlServerStatements.DeleteDeadInstances, _ => { }, cancellationToken);

    // The server would refuse a longer value only unless the excess is spaces, which it cuts off
    // without an error. The message does not hold the value: an owner is personal data.
    private static void RefuseTooLong(string value, int columnLength, string what)
    {
        if (value.Length > columnLength)
        {
            throw new ArgumentException($"The {what} is longer than {columnLength} characters.");
        }
    }

    private static void AddOwner(SqlCommand command, string issuer, string subject)
    {
        command.AddText("@owner_issuer", issuer, OwnerLength);
        command.AddText("@owner_subject", subject, OwnerLength);
    }

    // delete_after is the end time plus the longer of the two (STO-013).
    private static void AddKeep(SqlCommand command, TimeSpan taskTtl, TimeSpan finishedRetention) =>
        command.AddDuration("@keep", taskTtl > finishedRetention ? taskTtl : finishedRetention);

    private static void BindReaperMove(SqlCommand command, ReaperMoveRequest request)
    {
        command.AddInt("@batch_size", request.BatchSize);
        AddKeep(command, request.TaskTtl, request.FinishedRetention);
    }

    private static void BindHeartbeat(SqlCommand command, Guid instanceId, TimeSpan lease, int claims15m)
    {
        command.AddGuid("@instance_id", instanceId);
        command.AddDuration("@lease", lease);
        command.AddInt("@claims_15m", claims15m);
    }

    // Runs a reaper statement and returns the tasks of all its results. The server sends them
    // before it commits, so they are returned only after the response has been read to its end: an
    // error of a later move or of the commit is thrown from that reading, and the caller then gets
    // nothing (STO-050).
    private static Task<IReadOnlyList<ReapedTask>> ReapAsync(
        DbConnection connection,
        string sql,
        ReaperMoveRequest request,
        CancellationToken cancellationToken) =>
        CancellableAsync<IReadOnlyList<ReapedTask>>(
            connection,
            async () =>
            {
                var command = Create(connection, sql);
                await using (command.ConfigureAwait(false))
                {
                    BindReaperMove(command, request);
                    var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    await using (reader.ConfigureAwait(false))
                    {
                        var tasks = new List<ReapedTask>();
                        do
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                tasks.Add(ReadReaped(reader));
                            }
                        }
                        while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));

                        return tasks;
                    }
                }
            },
            cancellationToken);

    private static ReapedTask ReadReaped(SqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            StoredValues.ToTerminalReason(reader.GetString(1)),
            new EndedTaskSummary(
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetMilliseconds(5)!.Value,
                reader.GetMilliseconds(6),
                reader.GetUtcTime(7)))
        {
            InstanceId = reader.IsDBNull(8) ? null : reader.GetGuid(8),
        };

    private static ActiveTaskSnapshot ReadActive(SqlDataReader reader) =>
        new(new ActiveTaskRow(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            StoredValues.ToActiveTaskStatus(reader.GetString(3)),
            reader.IsDBNull(4) ? null : reader.GetGuid(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetFieldValue<byte[]>(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.GetUtcTime(9),
            reader.IsDBNull(10) ? null : reader.GetUtcTime(10),
            reader.GetUtcTime(11),
            reader.GetUtcTime(12)))
        {
            RunningTime = reader.GetMicroseconds(13),
        };

    private static FinishedTaskSnapshot ReadFinished(SqlDataReader reader) =>
        new(new FinishedTaskRow(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetGuid(3),
            reader.GetString(4),
            StoredValues.ToTerminalStatus(reader.GetString(5)),
            StoredValues.ToTerminalReason(reader.IsDBNull(6) ? null : reader.GetString(6)),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.GetUtcTime(8),
            reader.GetInt64(9),
            reader.IsDBNull(10) ? null : reader.GetInt64(10),
            reader.GetUtcTime(11),
            reader.IsDBNull(12) ? (ReadOnlyMemory<byte>?)null : reader.GetFieldValue<byte[]>(12),
            reader.GetUtcTime(13),
            reader.GetUtcTime(14)))
        {
            ResultLifetimeRemaining = reader.GetMicroseconds(15),
        };

    private static Task<int> ExecuteAsync(
        DbConnection connection,
        string sql,
        Action<SqlCommand> bind,
        CancellationToken cancellationToken) =>
        CancellableAsync(
            connection,
            async () =>
            {
                var command = Create(connection, sql);
                await using (command.ConfigureAwait(false))
                {
                    bind(command);
                    return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            },
            cancellationToken);

    // For a statement whose last result is one int.
    private static Task<int> ScalarAsync(
        DbConnection connection,
        string sql,
        Action<SqlCommand> bind,
        CancellationToken cancellationToken) =>
        CancellableAsync(
            connection,
            async () =>
            {
                var command = Create(connection, sql);
                await using (command.ConfigureAwait(false))
                {
                    bind(command);
                    return (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
                }
            },
            cancellationToken);
}
