using System.Data.Common;
using System.Text.Json.Nodes;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Protocol.Pipeline;
using McpTasks.Durable.Protocol.Polling;
using McpTasks.Durable.Protocol.Replay;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

#pragma warning disable MCPEXP002 // The SDK extensibility APIs; the version is pinned (DD-9).

namespace McpTasks.Durable.Protocol.Admission;

/// <summary>Turns a client's <c>tools/call</c> into a queued task, or refuses it.</summary>
/// <remarks>PRO-001, PRO-003, PRO-005, PRO-007, PRO-008, PRO-012, PRO-013, PRO-019</remarks>
internal sealed class TaskAdmission(
    IServiceProvider services,
    ITaskToolCatalog catalog,
    IInstanceState instance,
    AdmissionEstimate estimate,
    Refusals refusals,
    PollIntervals pollIntervals,
    RequestCipher cipher,
    ITaskStorageProvider storage,
    ITaskStatements statements,
    ITaskReader reader,
    IOptions<DurableTasksOptions> options,
    IMcpTasksMetrics metrics,
    TimeProvider timeProvider,
    ILogger<TaskAdmission> logger)
{
    private const string QueuedStatusMessage = "Queued";

    public async ValueTask<ResultOrAlternate<CallToolResult>> ReceiveAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken)
    {
        // The order of the checks is part of the contract: PRO-012, PRO-013, PRO-008, then admission.
        if (!TasksCapability.IsDeclared(request.JsonRpcRequest))
        {
            throw TasksCapability.Missing();
        }

        var toolName = request.Params?.Name;
        if (toolName is null || !catalog.ToolNames.Contains(toolName, StringComparer.Ordinal))
        {
            throw new McpProtocolException($"Unknown tool: '{toolName}'", McpErrorCode.InvalidParams);
        }

        if (instance.IsFenced)
        {
            throw refusals.Call(CallRejectionReason.Fenced);
        }

        var owner = await RequestOwners.ResolveAsync(request, services, cancellationToken).ConfigureAwait(false);
        var taskId = StorageIds.NewTaskId();
        var settings = options.Value;

        var inserted = false;
        try
        {
            var connection = await OpenOrShedAsync(cancellationToken).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                var queued = await statements
                    .CountQueuedTasksAsync(connection, owner.Issuer, owner.Subject, cancellationToken)
                    .ConfigureAwait(false);
                var snapshot = estimate.Read();
                if (queued >= settings.MaxQueuedPerOwner)
                {
                    throw refusals.Call(CallRejectionReason.OwnerQueueFull, snapshot.EstimatedWait);
                }

                if (snapshot.EstimatedWait is { } wait && wait > settings.AdmissionMaxWait!.Value)
                {
                    throw refusals.Call(CallRejectionReason.QueueWait, wait);
                }

                if (snapshot.Statistics is { } statistics && statistics.Depth >= settings.MaxQueuedTasks)
                {
                    throw refusals.Call(CallRejectionReason.QueueFull, snapshot.EstimatedWait);
                }

                var stored = await cipher
                    .EncryptAsync(owner, (JsonObject)request.JsonRpcRequest.Params!, cancellationToken)
                    .ConfigureAwait(false);
                await storage.Dialect
                    .EnqueueAsync(
                        connection,
                        new NewTask(
                            taskId,
                            owner.Issuer,
                            owner.Subject,
                            toolName,
                            cipher.Format,
                            stored,
                            settings.TaskTtl),
                        cancellationToken)
                    .ConfigureAwait(false);
                inserted = true;
            }
        }
        catch (Exception exception) when (inserted)
        {
            // Only releasing the connection is left to fail here, and the task is already queued.
            logger.StoredCallConnectionFailed(taskId, exception);
        }

        var (createdAt, ttl) = await ReadBackAsync(taskId, owner, cancellationToken).ConfigureAwait(false);

        return ResultOrAlternate<CallToolResult>.FromAlternate(
            new CreateTaskResult
            {
                TaskId = TaskIds.ToWire(taskId),
                Status = McpTaskStatus.Working,
                StatusMessage = QueuedStatusMessage,
                CreatedAt = createdAt,
                LastUpdatedAt = createdAt,
                TimeToLive = ttl,
                PollIntervalMs = pollIntervals.Queued(taskId),
            },
            McpTasksJsonContext.Default.CreateTaskResult);
    }

    /// <summary>
    /// The creation time and TTL of the task just stored, which the database sets, as read back. A read
    /// that fails, finds nothing or does not end in time does not fail the call: the task will run, and
    /// a client told otherwise would send it again. The reply then has this instance's time and the
    /// configured TTL. The time allowed is what a data read may take: <c>PoolWaitShedThreshold</c> for
    /// its connection plus <c>DataStatementTimeout</c> for its statement. All three cases are expected
    /// under load, so they are logged at Debug only and without the exception.
    /// </summary>
    /// <exception cref="OperationCanceledException">The client's request was cancelled.</exception>
    /// <remarks>PRO-001, PRO-019</remarks>
    private async Task<(DateTimeOffset CreatedAt, TimeSpan Ttl)> ReadBackAsync(
        Guid taskId,
        McpTaskOwner owner,
        CancellationToken cancellationToken)
    {
        var storedAt = timeProvider.GetUtcNow();
        var settings = options.Value;
        var abandon = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<TaskSnapshot?>? reading = null;
        try
        {
            reading = reader.GetAsync(taskId, owner.Issuer, owner.Subject, abandon.Token);
            var task = await reading
                .WaitAsync(
                    settings.PoolWaitShedThreshold + settings.DataStatementTimeout,
                    timeProvider,
                    cancellationToken)
                .ConfigureAwait(false);
            if (task is not null)
            {
                return (task.CreatedAt, task.Ttl);
            }

            logger.StoredTaskNotRead(taskId, null);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.StoredTaskNotRead(taskId, exception);
        }
        finally
        {
            _ = EndReadAsync(reading, abandon);
        }

        return (storedAt, settings.TaskTtl);
    }

    /// <summary>Cancels a read nobody waits for any more, and observes how it ends.</summary>
    private async Task EndReadAsync(Task? reading, CancellationTokenSource abandon)
    {
        try
        {
            if (reading is { IsCompletedSuccessfully: false })
            {
                await abandon.CancelAsync().ConfigureAwait(false);
                await reading.ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            logger.AbandonedReadFailed(exception);
        }
        finally
        {
            abandon.Dispose();
        }
    }

    /// <summary>
    /// Opens a main pool connection, giving up after <c>PoolWaitShedThreshold</c> whether or not the
    /// driver observes cancellation while it waits.
    /// </summary>
    /// <remarks>PRO-007</remarks>
    private async Task<DbConnection> OpenOrShedAsync(CancellationToken cancellationToken)
    {
        var startedAt = timeProvider.GetTimestamp();
        var abandon = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var opening = storage.OpenConnectionAsync(ConnectionPlane.Data, abandon.Token).AsTask();
        try
        {
            var connection = await opening
                .WaitAsync(options.Value.PoolWaitShedThreshold, timeProvider, cancellationToken)
                .ConfigureAwait(false);
            abandon.Dispose();
            metrics.PoolWait(McpTasksPool.Main, timeProvider.GetElapsedTime(startedAt));
            return connection;
        }
        catch (Exception exception)
        {
            // Nobody will take the connection now, also if it opens a moment later.
            _ = CloseWhenOpenedAsync(opening, abandon);

            // A failed open that timed out by itself is a failure, not a wait given up here.
            if (exception is not TimeoutException || opening.IsFaulted)
            {
                throw;
            }

            metrics.PoolWait(McpTasksPool.Main, timeProvider.GetElapsedTime(startedAt));
            throw refusals.Call(CallRejectionReason.Shed);
        }
    }

    private async Task CloseWhenOpenedAsync(Task<DbConnection> opening, CancellationTokenSource abandon)
    {
        try
        {
            await abandon.CancelAsync().ConfigureAwait(false);
            var connection = await opening.ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The expected end of an abandoned wait.
        }
        catch (Exception exception)
        {
            logger.AbandonedConnectionFailed(exception);
        }
        finally
        {
            abandon.Dispose();
        }
    }
}
