using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Protocol.Admission;
using McpTasks.Durable.Protocol.Pipeline;
using McpTasks.Durable.Protocol.Polling;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Protocol.Handlers;

/// <summary>A client's <c>tasks/get</c>, <c>tasks/update</c> and <c>tasks/cancel</c>.</summary>
/// <remarks>PRO-011, PRO-020…026, PRO-030…033, PRO-040…043, PRO-073…075, PRO-078, PRO-079, PRO-081, PRO-083</remarks>
internal sealed class TaskRequests(
    IServiceProvider services,
    ITaskReader reader,
    ITaskStorageProvider storage,
    ITaskStatements statements,
    ITaskExecutor executor,
    ICancellationRegistry cancellations,
    GetRateLimiter rateLimiter,
    WriteRateLimiter writeRateLimiter,
    Refusals refusals,
    PollIntervals pollIntervals,
    CancelNotifier cancelNotifier,
    IOptions<DurableTasksOptions> options,
    IMcpTasksMetrics metrics,
    IMcpTasksTracing tracing,
    IInstanceState instance,
    TimeProvider timeProvider,
    ILogger<TaskRequests> logger,
    ISignalPublisher? signals = null)
{
    private bool BrokerMode => signals is { IsEnabled: true };

    /// <summary>The task as the caller may see it, or null, which the SDK reports as not found.</summary>
    /// <remarks>PRO-011, PRO-020, PRO-021, PRO-022</remarks>
    public async Task<McpTaskInfo?> GetAsync(MessageContext context, string taskId, CancellationToken cancellationToken)
    {
        using var span = tracing.StartGet(taskId);
        try
        {
            var owner = await RequestOwners.ResolveAsync(context, services, logger, cancellationToken)
                .ConfigureAwait(false);
            if (!rateLimiter.TryAcquire(owner, out var retryAfterSeconds))
            {
                tracing.SetOutcome(
                    span,
                    McpTasksTelemetry.Outcomes.Rejected,
                    McpTasksTelemetry.RejectionReasons.RateLimited);
                throw refusals.RateLimited(retryAfterSeconds);
            }

            if (!TaskIds.TryParse(taskId, out var id))
            {
                tracing.SetOutcome(span, McpTasksTelemetry.Outcomes.NotFound);
                return null;
            }

            var task = await reader.GetAsync(id, owner.Issuer, owner.Subject, cancellationToken).ConfigureAwait(false);
            tracing.SetOutcome(span, task is null ? McpTasksTelemetry.Outcomes.NotFound : McpTasksTelemetry.Outcomes.Ok);
            return task is null ? null : TaskInfos.From(id, task, pollIntervals);
        }
        catch (Exception exception) when (exception is not (McpProtocolException or OperationCanceledException))
        {
            tracing.SetInfrastructureFailure(span);
            throw;
        }
    }

    /// <summary>Stores the answers that are still wanted and hands the answered ones to Execution.</summary>
    /// <exception cref="McpProtocolException">
    /// An answer to an outstanding request does not fit it. Nothing of the call is stored.
    /// </exception>
    /// <exception cref="McpProtocolException">
    /// In broker mode, an answer is stored but its signal to the task's instance was not sent: a
    /// retryable error (PRO-075).
    /// </exception>
    /// <remarks>PRO-021, PRO-030, PRO-031, PRO-032, PRO-033, PRO-034, PRO-074</remarks>
    public async Task UpdateAsync(
        MessageContext context,
        string taskId,
        IDictionary<string, InputResponse> responses,
        CancellationToken cancellationToken)
    {
        using var span = tracing.StartUpdate(taskId);
        try
        {
            await UpdateCoreAsync(context, taskId, responses, span, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (McpProtocolException or OperationCanceledException))
        {
            tracing.SetInfrastructureFailure(span);
            throw;
        }
    }

    private async Task UpdateCoreAsync(
        MessageContext context,
        string taskId,
        IDictionary<string, InputResponse> responses,
        Activity? span,
        CancellationToken cancellationToken)
    {
        var owner = await RequestOwners.ResolveAsync(context, services, logger, cancellationToken)
            .ConfigureAwait(false);
        RequireWriteToken(owner, "tasks/update", span);

        // Before any database work (PRO-079); the message names the limit, not the keys.
        if (responses.Count > ProtocolLimits.MaxAnswerKeys)
        {
            logger.TooManyAnswerKeys();
            throw new McpProtocolException(
                $"A tasks/update may carry at most {ProtocolLimits.MaxAnswerKeys} answers.",
                McpErrorCode.InvalidParams);
        }

        var (id, task) = await FindAsync(taskId, owner, span, cancellationToken).ConfigureAwait(false);
        if (task is not ActiveTaskSnapshot active)
        {
            tracing.SetOutcome(span, McpTasksTelemetry.Outcomes.NoEffect);
            return;
        }

        // Keys that are not request IDs cost nothing (PRO-079). Sizes are checked before anything is written (PRO-081).
        var maxAnswerBytes = options.Value.MaxAnswerBytes;
        var answers = new List<(string Key, Guid RequestId, InputResponse? Response, byte[] Bytes)>(responses.Count);
        foreach (var (key, response) in responses)
        {
            if (!TaskIds.TryParse(key, out var requestId))
            {
                continue;
            }

            var bytes = response is null ? [] : JsonSerializer.SerializeToUtf8Bytes(response.RawValue);
            if (bytes.Length > maxAnswerBytes)
            {
                logger.AnswerTooLarge();
                throw new McpProtocolException(
                    "An answer is larger than the allowed MaxAnswerBytes.",
                    McpErrorCode.InvalidParams);
            }

            answers.Add((key, requestId, response, bytes));
        }

        if (answers.Count == 0)
        {
            tracing.SetOutcome(span, McpTasksTelemetry.Outcomes.NoEffect);
            return;
        }

        var answered = new List<Guid>(answers.Count);
        var connection = await storage
            .OpenConnectionAsync(ConnectionPlane.Data, cancellationToken)
            .ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await RequireFittingAsync(connection, id, owner, answers, cancellationToken).ConfigureAwait(false);

            foreach (var (_, requestId, response, bytes) in answers)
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
                        bytes,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (outcome is AnswerWriteOutcome.Written or AnswerWriteOutcome.AlreadyAnswered)
                {
                    executor.TryDeliverAnswer(id, requestId);
                    answered.Add(requestId);
                }
            }
        }

        // After the connection is released: the sends do not hold it (PRO-074).
        foreach (var requestId in answered)
        {
            await NotifyOwnerAsync(
                    active.Row.InstanceId,
                    new McpTaskSignal(McpTaskSignalKind.Answered, id, requestId),
                    span,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        tracing.SetOutcome(span, McpTasksTelemetry.Outcomes.Ok);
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
        List<(string Key, Guid RequestId, InputResponse? Response, byte[] Bytes)> answers,
        CancellationToken cancellationToken)
    {
        // Read for every active status: a request can be outstanding while the task is reported working.
        var outstanding = await statements
            .ReadOutstandingInputRequestsAsync(connection, taskId, owner.Issuer, owner.Subject, cancellationToken)
            .ConfigureAwait(false);
        var requests = outstanding.ToDictionary(static request => request.RequestId, static request => request.Request);
        foreach (var (key, requestId, response, _) in answers)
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
    /// <exception cref="McpProtocolException">
    /// In broker mode, the task is cancelled (or was) but the signal to the instance running it was
    /// not sent: a retryable error (PRO-075).
    /// </exception>
    /// <remarks>PRO-021, PRO-040, PRO-041, PRO-042, PRO-043, PRO-044, PRO-073</remarks>
    public async Task<bool> CancelAsync(MessageContext context, string taskId, CancellationToken cancellationToken)
    {
        using var span = tracing.StartCancel(taskId);
        try
        {
            return await CancelCoreAsync(context, taskId, span, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (McpProtocolException or OperationCanceledException))
        {
            tracing.SetInfrastructureFailure(span);
            throw;
        }
    }

    private async Task<bool> CancelCoreAsync(
        MessageContext context,
        string taskId,
        Activity? span,
        CancellationToken cancellationToken)
    {
        var owner = await RequestOwners.ResolveAsync(context, services, logger, cancellationToken)
            .ConfigureAwait(false);
        RequireWriteToken(owner, "tasks/cancel", span);
        var (id, task) = await FindAsync(taskId, owner, span, cancellationToken).ConfigureAwait(false);
        if (task is FinishedTaskSnapshot { Row.Status: TaskTerminalStatus.Cancelled } finished && BrokerMode)
        {
            // A repeated cancel, possibly after a failed send: send the signal again (PRO-073).
            await NotifyOwnerAsync(
                    finished.Row.InstanceId,
                    new McpTaskSignal(McpTaskSignalKind.Cancelled, id),
                    span,
                    cancellationToken)
                .ConfigureAwait(false);
            tracing.SetOutcome(span, McpTasksTelemetry.Outcomes.NoEffect);
            return false;
        }

        if (task is not ActiveTaskSnapshot active)
        {
            tracing.SetOutcome(span, McpTasksTelemetry.Outcomes.NoEffect);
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

        // The instance running the task: a claimed task keeps its instance until it ends (PRO-073).
        var runningOn = active.Row.InstanceId;
        var runningOnKnown = true;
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
                tracing.SetOutcome(span, McpTasksTelemetry.Outcomes.NoEffect);
                return false;
            }

            if (runningOn is null && BrokerMode)
            {
                // Queued when read: an instance may have claimed it before the move (PRO-073).
                (runningOn, runningOnKnown) = await ReadRunningInstanceAsync(connection, id, owner, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        // A run on this instance (otherwise ignored): the SDK cancels the tool's token as soon as
        // this method returns, so the invoker's token has to be cancelled before that (PRO-044).
        cancellations.Cancel(id);
        metrics.TaskTerminal(TaskTerminalStatus.Cancelled, TaskTerminalReason.None);
        cancelNotifier.Notify(id);

        if (!runningOnKnown)
        {
            tracing.SetInfrastructureFailure(span);
            throw BrokerSignals.NotSent();
        }

        await NotifyOwnerAsync(runningOn, new McpTaskSignal(McpTaskSignalKind.Cancelled, id), span, cancellationToken)
            .ConfigureAwait(false);
        tracing.SetOutcome(span, McpTasksTelemetry.Outcomes.Ok);
        return true;
    }

    /// <summary>
    /// The instance recorded on the finished row of a task this call just moved. Known is false when
    /// the read failed; then the caller cannot tell whether an instance must be told.
    /// </summary>
    /// <remarks>PRO-073</remarks>
    private async Task<(Guid? InstanceId, bool Known)> ReadRunningInstanceAsync(
        DbConnection connection,
        Guid taskId,
        McpTaskOwner owner,
        CancellationToken cancellationToken)
    {
        try
        {
            var ended = await storage.Dialect
                .ReadAsync(connection, taskId, owner.Issuer, owner.Subject, cancellationToken)
                .ConfigureAwait(false);
            return (ended is FinishedTaskSnapshot finished ? finished.Row.InstanceId : null, true);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.SignalNotSent(nameof(McpTaskSignalKind.Cancelled), taskId, Guid.Empty, exception);
            return (null, false);
        }
    }

    /// <summary>
    /// In broker mode, sends <paramref name="signal"/> to the instance running the task when that is
    /// another instance, with a deadline of <see cref="BrokerSignals.Timeout"/>. Does nothing without a
    /// broker, for a task no instance runs, and for a task this instance runs.
    /// </summary>
    /// <exception cref="McpProtocolException">The signal was not sent: a retryable error.</exception>
    /// <remarks>PRO-073, PRO-074, PRO-075</remarks>
    private async Task NotifyOwnerAsync(
        Guid? runningOn,
        McpTaskSignal signal,
        Activity? handlerSpan,
        CancellationToken cancellationToken)
    {
        if (signals is not { IsEnabled: true } publisher
            || runningOn is not { } instanceId
            || instanceId == instance.InstanceId)
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(BrokerSignals.Timeout, timeProvider);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            await publisher.NotifyAsync(instanceId, signal, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            tracing.SetInfrastructureFailure(handlerSpan);
            logger.SignalNotSent(signal.Kind.ToString(), signal.TaskId, instanceId, exception);
            throw BrokerSignals.NotSent();
        }
    }

    /// <summary>Takes a token of the owner's shared write bucket, or refuses the call before it reads anything.</summary>
    /// <exception cref="McpProtocolException">The owner is above the rate: reason <c>rate_limited</c>.</exception>
    /// <remarks>PRO-078</remarks>
    private void RequireWriteToken(McpTaskOwner owner, string method, Activity? span)
    {
        if (writeRateLimiter.TryAcquire(owner, out var retryAfterSeconds))
        {
            return;
        }

        logger.WriteRateLimited(method);
        tracing.SetOutcome(span, McpTasksTelemetry.Outcomes.Rejected, McpTasksTelemetry.RejectionReasons.RateLimited);
        throw refusals.WriteRateLimited(retryAfterSeconds);
    }

    /// <summary>The one "not found" of PRO-021, worded as the SDK words it for <c>tasks/get</c>.</summary>
    private static McpProtocolException NotFound(string taskId) =>
        new($"Unknown task: '{taskId}'", McpErrorCode.InvalidParams);

    private async Task<(Guid Id, TaskSnapshot Task)> FindAsync(
        string taskId,
        McpTaskOwner owner,
        Activity? span,
        CancellationToken cancellationToken)
    {
        if (!TaskIds.TryParse(taskId, out var id))
        {
            tracing.SetOutcome(span, McpTasksTelemetry.Outcomes.NotFound);
            throw NotFound(taskId);
        }

        var task = await reader.GetAsync(id, owner.Issuer, owner.Subject, cancellationToken).ConfigureAwait(false);
        if (task is null)
        {
            tracing.SetOutcome(span, McpTasksTelemetry.Outcomes.NotFound);
            throw NotFound(taskId);
        }

        return (id, task);
    }
}
