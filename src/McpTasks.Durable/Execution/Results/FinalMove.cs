using System.Data.Common;
using System.Diagnostics;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Execution.Results;

/// <summary>
/// Makes the owner move of a task, retrying for a limited time while the database is unavailable.
/// </summary>
/// <remarks>EXE-005, EXE-007, EXE-033</remarks>
internal sealed partial class FinalMove(
    ITaskStorageProvider storage,
    IInstanceState instance,
    IMcpTasksMetrics metrics,
    IMcpTasksTracing tracing,
    IOptions<DurableTasksOptions> options,
    TimeProvider timeProvider,
    ILogger<FinalMove> logger)
{
    /// <summary>Moves the task, keeping the request (and so the result) in memory between attempts.</summary>
    /// <param name="request">The owner variant of the move.</param>
    /// <param name="tryClaim">
    /// Asked before each attempt, once a connection is open. <see langword="false"/> leaves the move to
    /// another writer.
    /// </param>
    /// <param name="cancellationToken">Stops the attempts.</param>
    /// <remarks>EXE-005, EXE-033, TEL-014</remarks>
    public async Task<FinalMoveResult> RunAsync(
        MoveRequest request,
        Func<bool> tryClaim,
        CancellationToken cancellationToken)
    {
        using var span = tracing.StartFinalMove(
            request.TaskId.ToString(),
            request.OwnerInstanceId!.Value.ToString());
        var result = await RunAttemptsAsync(request, tryClaim, cancellationToken).ConfigureAwait(false);
        Mark(span, result);
        return result;
    }

    private async Task<FinalMoveResult> RunAttemptsAsync(
        MoveRequest request,
        Func<bool> tryClaim,
        CancellationToken cancellationToken)
    {
        var delay = options.Value.FinalMoveRetryInitialDelay;
        var maxDelay = options.Value.FinalMoveRetryMaxDelay;

        // Heartbeats that keep succeeding move the self-fence deadline on for ever, so the retries
        // also have a limit of their own (EXE-033).
        var limit = TimeSpan.FromSeconds(options.Value.SelfFenceAfterSeconds);
        long? firstFailure = null;

        while (true)
        {
            try
            {
                return await AttemptAsync(request, tryClaim, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
                when (IsUnavailable(exception) && !cancellationToken.IsCancellationRequested)
            {
                LogUnavailable(exception, request.TaskId);
            }
#pragma warning disable CA1031 // Whatever else failed, the caller decides how the task ends.
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
            {
                return Fail(exception, request.TaskId);
            }

            firstFailure ??= timeProvider.GetTimestamp();
            if (TimeToDeadline() is not { } untilDeadline)
            {
                return GiveUp(request.TaskId);
            }

            var untilLimit = limit - timeProvider.GetElapsedTime(firstFailure.Value);
            if (untilLimit > TimeSpan.Zero)
            {
                var wait = delay < untilDeadline ? delay : untilDeadline;
                await Task.Delay(wait < untilLimit ? wait : untilLimit, timeProvider, cancellationToken)
                    .ConfigureAwait(false);
            }

            // Heartbeats that succeeded during the delay have moved the deadline later.
            if (TimeToDeadline() is null)
            {
                return GiveUp(request.TaskId);
            }

            if (timeProvider.GetElapsedTime(firstFailure.Value) >= limit)
            {
                return Fail(exception: null, request.TaskId);
            }

            delay = delay * 2 < maxDelay ? delay * 2 : maxDelay;
        }
    }

    /// <summary>Makes one attempt at the move, whatever it fails with.</summary>
    /// <param name="request">The owner variant of the move.</param>
    /// <param name="tryClaim">As for <see cref="RunAsync"/>.</param>
    /// <param name="cancellationToken">Stops the attempt.</param>
    /// <remarks>EXE-005, EXE-007, EXE-037, TEL-014</remarks>
    public async Task<FinalMoveResult> TryOnceAsync(
        MoveRequest request,
        Func<bool> tryClaim,
        CancellationToken cancellationToken)
    {
        using var span = tracing.StartFinalMove(
            request.TaskId.ToString(),
            request.OwnerInstanceId!.Value.ToString());
        FinalMoveResult result;
        try
        {
            result = await AttemptAsync(request, tryClaim, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The caller leaves the task to be ended as abandoned.
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            result = Fail(exception, request.TaskId);
        }

        Mark(span, result);
        return result;
    }

    // A lost move is no_effect, a move that could not be made is an infrastructure failure (TEL-014,
    // TEL-016); a move left to another writer says nothing.
    private void Mark(Activity? span, FinalMoveResult result)
    {
        switch (result)
        {
            case FinalMoveResult.Moved:
                tracing.SetOutcome(span, McpTasksTelemetry.Outcomes.Ok);
                break;
            case FinalMoveResult.EndedElsewhere:
                tracing.SetOutcome(span, McpTasksTelemetry.Outcomes.NoEffect);
                break;
            case FinalMoveResult.GivenUp:
            case FinalMoveResult.Failed:
                tracing.SetInfrastructureFailure(span);
                break;
            case FinalMoveResult.NotClaimed:
                break;
        }
    }

    private async Task<FinalMoveResult> AttemptAsync(
        MoveRequest request,
        Func<bool> tryClaim,
        CancellationToken cancellationToken)
    {
        // A fenced instance does not move its old tasks (CTL-015).
        if (IsStale(request))
        {
            return GiveUp(request.TaskId);
        }

        var connection = await storage
            .OpenConnectionAsync(ConnectionPlane.Data, cancellationToken)
            .ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            // The instance may have fenced while the connection was awaited (EXE-007).
            if (IsStale(request))
            {
                return GiveUp(request.TaskId);
            }

            if (!tryClaim())
            {
                return FinalMoveResult.NotClaimed;
            }

            var outcome = await storage.Dialect
                .MoveAsync(connection, request, cancellationToken)
                .ConfigureAwait(false);
            if (outcome != MoveOutcome.Moved)
            {
                return FinalMoveResult.EndedElsewhere;
            }
        }

        metrics.TaskTerminal(request.Status, request.Reason);
        return FinalMoveResult.Moved;
    }

    private bool IsStale(MoveRequest request) =>
        instance.IsFenced || instance.InstanceId != request.OwnerInstanceId;

    // What a provider throws when it cannot connect, loses the connection or times out. A pool that
    // is exhausted surfaces as InvalidOperationException in SqlClient.
    private static bool IsUnavailable(Exception exception) =>
        exception is DbException or TimeoutException or IOException or InvalidOperationException;

    // Null once the self-fence deadline has been reached, or when there is none.
    private TimeSpan? TimeToDeadline()
    {
        if (instance.SelfFenceDeadline is not { } deadline)
        {
            return null;
        }

        var remaining = timeProvider.GetElapsedTime(timeProvider.GetTimestamp(), deadline);
        return remaining > TimeSpan.Zero ? remaining : null;
    }

    private FinalMoveResult GiveUp(Guid taskId)
    {
        LogGivenUp(taskId);
        return FinalMoveResult.GivenUp;
    }

    private FinalMoveResult Fail(Exception? exception, Guid taskId)
    {
        LogFailed(exception, taskId);
        return FinalMoveResult.Failed;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The final move of task {TaskId} failed and is not tried again.")]
    private partial void LogFailed(Exception? exception, Guid taskId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The final move of task {TaskId} failed; the database is unavailable.")]
    private partial void LogUnavailable(Exception exception, Guid taskId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Gave up the final move of task {TaskId}. Its outcome is lost and the reaper ends it.")]
    private partial void LogGivenUp(Guid taskId);
}
