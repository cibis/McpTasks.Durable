using System.Data;
using System.Data.Common;
using System.Globalization;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Storage.Shared;

/// <summary>
/// The shared statements, in SQL meant to run unchanged on both SQL providers. The caller's token is
/// checked before each round trip and never handed to the driver: a driver may wait without limit
/// for a server that does not confirm a cancel, while the connection's limits always end the call.
/// </summary>
/// <remarks>STO-017, STO-018, STO-019, STO-024, STO-027, STO-031, STO-049</remarks>
internal sealed class SharedTaskStatements(IOptions<DurableTasksOptions> options) : ITaskStatements
{
    // An owner filter compares twice. SQL Server's = ignores trailing spaces under every collation:
    // the plain equalities seek the index, those with a character appended make the spaces count.
    // The status is a literal so that the filtered index ix_active_owner_q applies (STO-003).
    private const string _countQueuedTasks =
        """
        SELECT COUNT(*) FROM mcptasks.active_tasks
        WHERE owner_issuer = @owner_issuer AND owner_subject = @owner_subject AND status = 'queued'
          AND CONCAT(owner_issuer, '.') = CONCAT(@owner_issuer, '.')
          AND CONCAT(owner_subject, '.') = CONCAT(@owner_subject, '.')
        """;

    private const string _readOutstandingInputRequests =
        """
        SELECT r.request_id, r.request
        FROM mcptasks.input_requests r
        INNER JOIN mcptasks.active_tasks t ON t.task_id = r.task_id
        WHERE r.task_id = @task_id AND r.answered_at IS NULL
          AND t.owner_issuer = @owner_issuer AND t.owner_subject = @owner_subject
          AND CONCAT(t.owner_issuer, '.') = CONCAT(@owner_issuer, '.')
          AND CONCAT(t.owner_subject, '.') = CONCAT(@owner_subject, '.')
        """;

    private const string _updateStatusAndMessage =
        """
        UPDATE mcptasks.active_tasks
        SET status = @status, status_message = @message
        WHERE task_id = @task_id AND instance_id = @instance_id
        """;

    private const string _updateMessage =
        """
        UPDATE mcptasks.active_tasks
        SET status_message = @message
        WHERE task_id = @task_id AND instance_id = @instance_id
        """;

    // One statement, so the checks and the write are atomic: a concurrent input request sets the
    // status first (STO-018), a move deletes the row, a claim by another instance changes it; in each
    // case the predicate no longer holds when the row lock is granted and nothing changes.
    private const string _requeueTask =
        """
        UPDATE mcptasks.active_tasks
        SET status = 'queued', instance_id = NULL, claimed_at = NULL
        WHERE task_id = @task_id AND instance_id = @instance_id AND status = 'working'
          AND NOT EXISTS (SELECT 1 FROM mcptasks.input_requests r WHERE r.task_id = @task_id)
        """;

    private const string _insertInputRequest =
        """
        INSERT INTO mcptasks.input_requests (request_id, task_id, request)
        VALUES (@request_id, @task_id, @request)
        """;

    private const string _readAnswer =
        """
        SELECT answer FROM mcptasks.input_requests
        WHERE request_id = @request_id AND delivered_at IS NOT NULL
        """;

    private const string _readEndedTask =
        """
        SELECT owner_issuer, owner_subject, tool_name, queued_ms, run_ms, ended_at
        FROM mcptasks.finished_tasks
        WHERE task_id = @task_id
        """;

    public async Task<int> CountQueuedTasksAsync(
        DbConnection connection,
        string ownerIssuer,
        string ownerSubject,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, _countQueuedTasks);
        await using (command.ConfigureAwait(false))
        {
            Add(command, "@owner_issuer", DbType.String, ownerIssuer);
            Add(command, "@owner_subject", DbType.String, ownerSubject);
            cancellationToken.ThrowIfCancellationRequested();
            var count = await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);

            // COUNT(*) is bigint on PostgreSQL and int on SQL Server.
            return Convert.ToInt32(count, CultureInfo.InvariantCulture);
        }
    }

    public async Task<IReadOnlyList<OutstandingInputRequest>> ReadOutstandingInputRequestsAsync(
        DbConnection connection,
        Guid taskId,
        string ownerIssuer,
        string ownerSubject,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, _readOutstandingInputRequests);
        await using (command.ConfigureAwait(false))
        {
            Add(command, "@task_id", DbType.Guid, taskId);
            Add(command, "@owner_issuer", DbType.String, ownerIssuer);
            Add(command, "@owner_subject", DbType.String, ownerSubject);
            cancellationToken.ThrowIfCancellationRequested();
            var reader = await command.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                var requests = new List<OutstandingInputRequest>();
                while (await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    requests.Add(new OutstandingInputRequest(
                        reader.GetGuid(0),
                        reader.GetFieldValue<byte[]>(1)));
                }

                return requests;
            }
        }
    }

    public async Task<bool> InsertInputRequestAsync(
        DbConnection connection,
        Guid taskId,
        Guid instanceId,
        Guid requestId,
        ReadOnlyMemory<byte> request,
        string? statusMessage,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var transaction = await connection.BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            // The update comes first: it locks the task row, so a move waits for this transaction.
            var update = CreateCommand(connection, _updateStatusAndMessage);
            await using (update.ConfigureAwait(false))
            {
                update.Transaction = transaction;
                Add(update, "@status", DbType.String, StoredValues.From(ActiveTaskStatus.InputRequired));
                Add(update, "@message", DbType.String, statusMessage);
                Add(update, "@task_id", DbType.Guid, taskId);
                Add(update, "@instance_id", DbType.Guid, instanceId);

                cancellationToken.ThrowIfCancellationRequested();
                if (await update.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) == 0)
                {
                    return false;
                }
            }

            var insert = CreateCommand(connection, _insertInputRequest);
            await using (insert.ConfigureAwait(false))
            {
                insert.Transaction = transaction;
                Add(insert, "@request_id", DbType.Guid, requestId);
                Add(insert, "@task_id", DbType.Guid, taskId);
                Add(insert, "@request", DbType.Binary, request.ToArray());
                cancellationToken.ThrowIfCancellationRequested();
                await insert.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }
    }

    public async Task<bool> UpdateStatusAsync(
        DbConnection connection,
        Guid taskId,
        Guid instanceId,
        ActiveTaskStatus? status,
        string? statusMessage,
        CancellationToken cancellationToken)
    {
        if (status == ActiveTaskStatus.Queued)
        {
            throw new ArgumentException("A task never returns to queued.", nameof(status));
        }

        // Without a status change only the unindexed message is written (STO-017).
        var command = CreateCommand(
            connection, status is null ? _updateMessage : _updateStatusAndMessage);
        await using (command.ConfigureAwait(false))
        {
            if (status is { } value)
            {
                Add(command, "@status", DbType.String, StoredValues.From(value));
            }

            Add(command, "@message", DbType.String, statusMessage);
            Add(command, "@task_id", DbType.Guid, taskId);
            Add(command, "@instance_id", DbType.Guid, instanceId);
            cancellationToken.ThrowIfCancellationRequested();
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    public async Task<bool> RequeueTaskAsync(
        DbConnection connection,
        Guid taskId,
        Guid instanceId,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, _requeueTask);
        await using (command.ConfigureAwait(false))
        {
            Add(command, "@task_id", DbType.Guid, taskId);
            Add(command, "@instance_id", DbType.Guid, instanceId);
            cancellationToken.ThrowIfCancellationRequested();
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    public async Task<ReadOnlyMemory<byte>?> ReadAnswerAsync(
        DbConnection connection,
        Guid requestId,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, _readAnswer);
        await using (command.ConfigureAwait(false))
        {
            Add(command, "@request_id", DbType.Guid, requestId);
            cancellationToken.ThrowIfCancellationRequested();
            var value = await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);

            // A conditional expression would turn a missing answer into an empty one.
            if (value is byte[] answer)
            {
                return answer;
            }

            return null;
        }
    }

    public async Task<EndedTaskSummary?> ReadEndedTaskAsync(
        DbConnection connection,
        Guid taskId,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, _readEndedTask);
        await using (command.ConfigureAwait(false))
        {
            Add(command, "@task_id", DbType.Guid, taskId);
            cancellationToken.ThrowIfCancellationRequested();
            var reader = await command.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    return null;
                }

                // ended_at is UTC; SQL Server returns it without an offset.
                var endedAt = DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc);

                return new EndedTaskSummary(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    Milliseconds(reader.GetValue(3)),
                    reader.IsDBNull(4) ? null : Milliseconds(reader.GetValue(4)),
                    new DateTimeOffset(endedAt));
            }
        }
    }

    private static TimeSpan Milliseconds(object value) =>
        TimeSpan.FromMilliseconds(Convert.ToInt64(value, CultureInfo.InvariantCulture));

    private static void Add(DbCommand command, string name, DbType type, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    private DbCommand CreateCommand(DbConnection connection, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = (int)Math.Ceiling(
            StatementTimeouts.For(ConnectionPlane.Data, options.Value).TotalSeconds);
        return command;
    }
}
