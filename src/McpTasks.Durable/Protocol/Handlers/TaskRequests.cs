using System.Data.Common;
using System.Text.Json;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Protocol.Admission;
using McpTasks.Durable.Protocol.Pipeline;
using McpTasks.Durable.Protocol.Polling;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Protocol.Handlers;

/// <summary>A client's <c>tasks/get</c>, <c>tasks/update</c> and <c>tasks/cancel</c>.</summary>
/// <remarks>PRO-011, PRO-020…026, PRO-030…033, PRO-040…043</remarks>
internal sealed class TaskRequests(
    IServiceProvider services,
    ITaskReader reader,
    ITaskStorageProvider storage,
    ITaskStatements statements,
    ITaskExecutor executor,
    ICancellationRegistry cancellations,
    GetRateLimiter rateLimiter,
    Refusals refusals,
    PollIntervals pollIntervals,
    CancelNotifier cancelNotifier,
    IOptions<DurableTasksOptions> options,
    IMcpTasksMetrics metrics)
{
    /// <summary>The task as the caller may see it, or null, which the SDK reports as not found.</summary>
    /// <remarks>PRO-011, PRO-020, PRO-021, PRO-022</remarks>
    public async Task<McpTaskInfo?> GetAsync(MessageContext context, string taskId, CancellationToken cancellationToken)
    {
        var owner = await RequestOwners.ResolveAsync(context, services, cancellationToken).ConfigureAwait(false);
        if (!rateLimiter.TryAcquire(owner, out var retryAfterSeconds))
        {
            throw refusals.RateLimited(retryAfterSeconds);
        }

        if (!TaskIds.TryParse(taskId, out var id))
        {
            return null;
        }

        var task = await reader.GetAsync(id, owner.Issuer, owner.Subject, cancellationToken).ConfigureAwait(false);
        return task is null ? null : TaskInfos.From(id, task, pollIntervals);
    }

    /// <summary>Stores the answers that are still wanted and hands the answered ones to Execution.</summary>
    /// <exception cref="McpProtocolException">
    /// An answer to an outstanding request does not fit it. Nothing of the call is stored.
    /// </exception>
    /// <remarks>PRO-021, PRO-030, PRO-031, PRO-032, PRO-033, PRO-034</remarks>
    public async Task UpdateAsync(
        MessageContext context,
        string taskId,
        IDictionary<string, InputResponse> responses,
        CancellationToken cancellationToken)
    {
        var owner = await RequestOwners.ResolveAsync(context, services, cancellationToken).ConfigureAwait(false);
        var (id, task) = await FindAsync(taskId, owner, cancellationToken).ConfigureAwait(false);
        if (task is not ActiveTaskSnapshot)
        {
            return;
        }

        var answers = new List<(string Key, Guid RequestId, InputResponse? Response)>(responses.Count);
        foreach (var (key, response) in responses)
        {
            if (TaskIds.TryParse(key, out var requestId))
            {
                answers.Add((key, requestId, response));
            }
        }

        if (answers.Count == 0)
        {
            return;
        }

        var connection = await storage
            .OpenConnectionAsync(ConnectionPlane.Data, cancellationToken)
            .ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await RequireFittingAsync(connection, id, owner, answers, cancellationToken).ConfigureAwait(false);

            foreach (var (_, requestId, response) in answers)
            {
                if (response is null)
                {
                    continue;
                }

                var outcome = await storage.Dialect
                    .WriteAnswerAsync(
                        connection,
                        id,
                        requestId,
                        owner.Issuer,
                        owner.Subject,
                        JsonSerializer.SerializeToUtf8Bytes(response.RawValue),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (outcome is AnswerWriteOutcome.Written or AnswerWriteOutcome.AlreadyAnswered)
                {
                    executor.TryDeliverAnswer(id, requestId);
                }
            }
        }
    }

    /// <summary>
    /// Checks every answer to an outstanding request before any is written, so a refused call leaves
    /// each question open. Other answers are not looked at: they are ignored.
    /// </summary>
    /// <remarks>PRO-032, PRO-034</remarks>
    private async Task RequireFittingAsync(
        DbConnection connection,
        Guid taskId,
        McpTaskOwner owner,
        List<(string Key, Guid RequestId, InputResponse? Response)> answers,
        CancellationToken cancellationToken)
    {
        // Read for every active status: a request can be outstanding while the task is reported working.
        var outstanding = await statements
            .ReadOutstandingInputRequestsAsync(connection, taskId, owner.Issuer, owner.Subject, cancellationToken)
            .ConfigureAwait(false);
        var requests = outstanding.ToDictionary(static request => request.RequestId, static request => request.Request);
        foreach (var (key, requestId, response) in answers)
        {
            if (requests.TryGetValue(requestId, out var request)
                && AnswerCheck.Problem(request, response?.RawValue ?? default) is { } problem)
            {
                throw new McpProtocolException(
                    $"Invalid answer to input request '{key}': {problem}",
                    McpErrorCode.InvalidParams);
            }
        }
    }

    /// <summary>Ends an active task as cancelled, whoever runs it.</summary>
    /// <returns>True if this call ended the task.</returns>
    /// <remarks>PRO-021, PRO-040, PRO-041, PRO-042, PRO-043, PRO-044</remarks>
    public async Task<bool> CancelAsync(MessageContext context, string taskId, CancellationToken cancellationToken)
    {
        var owner = await RequestOwners.ResolveAsync(context, services, cancellationToken).ConfigureAwait(false);
        var (id, task) = await FindAsync(taskId, owner, cancellationToken).ConfigureAwait(false);
        if (task is not ActiveTaskSnapshot)
        {
            return false;
        }

        var settings = options.Value;
        var move = new MoveRequest(
            id,
            TaskTerminalStatus.Cancelled,
            TaskTerminalReason.None,
            statusMessage: null,
            result: null,
            ownerInstanceId: null,
            settings.TaskTtl,
            settings.FinishedRetention!.Value);

        var connection = await storage
            .OpenConnectionAsync(ConnectionPlane.Data, cancellationToken)
            .ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var outcome = await storage.Dialect
                .MoveAsync(connection, move, cancellationToken)
                .ConfigureAwait(false);
            if (outcome != MoveOutcome.Moved)
            {
                return false;
            }
        }

        // A run on this instance (otherwise ignored): the SDK cancels the tool's token as soon as
        // this method returns, so the invoker's token has to be cancelled before that (PRO-044).
        cancellations.Cancel(id);
        metrics.TaskTerminal(TaskTerminalStatus.Cancelled, TaskTerminalReason.None);
        cancelNotifier.Notify(id);
        return true;
    }

    /// <summary>The one "not found" of PRO-021, worded as the SDK words it for <c>tasks/get</c>.</summary>
    private static McpProtocolException NotFound(string taskId) =>
        new($"Unknown task: '{taskId}'", McpErrorCode.InvalidParams);

    private async Task<(Guid Id, TaskSnapshot Task)> FindAsync(
        string taskId,
        McpTaskOwner owner,
        CancellationToken cancellationToken)
    {
        if (!TaskIds.TryParse(taskId, out var id))
        {
            throw NotFound(taskId);
        }

        var task = await reader.GetAsync(id, owner.Issuer, owner.Subject, cancellationToken).ConfigureAwait(false);
        return (id, task ?? throw NotFound(taskId));
    }
}
