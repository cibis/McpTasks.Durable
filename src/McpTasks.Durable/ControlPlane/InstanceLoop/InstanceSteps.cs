using System.Data.Common;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using InstanceState = McpTasks.Durable.ControlPlane.Heartbeat.InstanceState;

namespace McpTasks.Durable.ControlPlane.InstanceLoop;

/// <summary>
/// The statements of the instance loop and what follows each: poll (with reconcile and hand-over),
/// claim (with start) and the statistics refresh. Used by the polling loop and the broker coordinator,
/// on their own thread; the caller decides when each runs.
/// </summary>
/// <remarks>CTL-020, CTL-021, CTL-022, CTL-023, CTL-024, CTL-025, CTL-028, CTL-029, CTL-050</remarks>
internal sealed partial class InstanceSteps(
    ITaskStorageProvider storage,
    ITaskExecutor executor,
    ICancellationRegistry registry,
    ISlotAccounting slots,
    InstanceState state,
    ClaimWindow claims,
    AdmissionStatistics statistics,
    IMcpTasksMetrics metrics,
    IMcpTasksTracing tracing,
    TimeProvider timeProvider,
    IOptions<DurableTasksOptions> options,
    ILogger<InstanceLoopWorker> logger)
{
    // The most one claim takes, whatever ClaimBatchSize says (CTL-024).
    private const int MaxClaimBatchSize = 16;

    private readonly ILogger<InstanceLoopWorker> _logger = logger;

    /// <summary>
    /// Whether a claim may run now: the registration is current, the instance is not draining, a
    /// running and a waiting slot are free and no answered task waits for a slot.
    /// </summary>
    /// <remarks>CTL-023</remarks>
    public bool MayClaim(Guid instanceId, out int freeSlots)
    {
        freeSlots = slots.FreeRunningSlots;
        return state.IsCurrent(instanceId)
            && !state.IsDraining
            && freeSlots > 0
            && slots.FreeWaitingSlots > 0
            && slots.AnswersWaitingForSlot <= 0;
    }

    /// <summary>
    /// Runs the poll statement, cancels the registry entries it no longer shows, hands pending answers
    /// to Execution and abandoned tasks too.
    /// </summary>
    /// <returns>The pending answers Execution did not take now, and how many tasks the poll showed.</returns>
    /// <remarks>CTL-020, CTL-021, CTL-022, CTL-050</remarks>
    public async Task<PollOutcome> PollAsync(
        DbConnection connection, Guid instanceId, CancellationToken cancellationToken)
    {
        // Taken before the poll: a task that ends during the poll is not taken for abandoned (CTL-050).
        var runningBefore = registry.Snapshot().Select(entry => entry.TaskId).ToHashSet();
        var pollStarted = timeProvider.GetTimestamp();
        var rows = await storage.Dialect
            .PollInstanceAsync(connection, instanceId, cancellationToken)
            .ConfigureAwait(false);
        state.MarkDatabaseReachable();

        // A task claimed after the poll started may be missing from its result (CTL-021).
        var owned = rows.Select(row => row.TaskId).ToHashSet();
        foreach (var entry in registry.Snapshot())
        {
            if (entry.CreatedAt < pollStarted && !owned.Contains(entry.TaskId))
            {
                registry.Cancel(entry.TaskId);
            }
        }

        // Before the claim, so answered tasks take free slots first (CTL-022).
        var notTaken = new List<(Guid, Guid)>();
        foreach (var row in rows)
        {
            if (row.PendingRequestId is { } requestId
                && state.IsCurrent(instanceId)
                && !executor.TryDeliverAnswer(row.TaskId, requestId))
            {
                notTaken.Add((row.TaskId, requestId));
            }
        }

        // Every claim received before the poll was started on this thread, so a task with no entry
        // then is not being run here (CTL-050).
        foreach (var taskId in owned)
        {
            if (!runningBefore.Contains(taskId) && state.IsCurrent(instanceId))
            {
                executor.TryFailAbandoned(taskId, instanceId);
            }
        }

        return new PollOutcome(notTaken, owned.Count);
    }

    /// <summary>The number of tasks a claim asks for: min(free slots, <c>ClaimBatchSize</c>, 16).</summary>
    /// <remarks>CTL-024, CTL-054</remarks>
    public int ClaimLimit(int freeSlots) =>
        Math.Min(freeSlots, Math.Min(options.Value.ClaimBatchSize, MaxClaimBatchSize));

    /// <summary>
    /// Runs the claim for <paramref name="tools"/> and starts the claimed tasks; fences the instance
    /// when its row is no longer active.
    /// </summary>
    /// <returns>The number of tasks the claim returned.</returns>
    /// <remarks>CTL-024, CTL-025, CTL-029</remarks>
    public async Task<int> ClaimAsync(
        DbConnection connection,
        Guid instanceId,
        IReadOnlyCollection<string> tools,
        int freeSlots,
        CancellationToken cancellationToken)
    {
        // One span for the one claim statement, whoever calls: polling loop, broker coordinator (TEL-013).
        using var span = tracing.StartClaim(instanceId.ToString());
        ClaimResult result;
        try
        {
            result = await storage.Dialect
                .ClaimAsync(
                    connection,
                    instanceId,
                    tools,
                    ClaimLimit(freeSlots),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            tracing.SetInfrastructureFailure(span);
            throw;
        }

        state.MarkDatabaseReachable();

        if (!result.InstanceActive)
        {
            tracing.SetOutcome(span, McpTasksTelemetry.Outcomes.NoEffect);
            state.TryFence(instanceId, FenceReason.Reaped);
            return 0;
        }

        tracing.SetOutcome(span, result.Tasks.Count > 0
            ? McpTasksTelemetry.Outcomes.Ok
            : McpTasksTelemetry.Outcomes.NoEffect);

        claims.Record(result.Tasks.Count);
        foreach (var task in result.Tasks)
        {
            // Null: the provider does not report it, which is not zero (CTL-029).
            if (task.QueuedFor is { } queued)
            {
                metrics.QueueWait(queued);
            }

            Start(instanceId, task);
        }

        return result.Tasks.Count;
    }

    /// <summary>Reads the admission statistics and publishes them.</summary>
    /// <remarks>CTL-028</remarks>
    public async Task RefreshStatisticsAsync(CancellationToken cancellationToken)
    {
        var startedAt = timeProvider.GetTimestamp();
        var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var latest = await storage.Dialect
                .ReadAdmissionStatisticsAsync(connection, cancellationToken)
                .ConfigureAwait(false);
            state.MarkDatabaseReachable();
            statistics.Publish(latest, startedAt);
        }
    }

    /// <summary>Opens an instance-loop connection; the caller disposes it.</summary>
    public async ValueTask<DbConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        var startedAt = timeProvider.GetTimestamp();
        var connection = await storage
            .OpenConnectionAsync(ConnectionPlane.InstanceLoop, cancellationToken)
            .ConfigureAwait(false);
        metrics.PoolWait(McpTasksPool.Control, timeProvider.GetElapsedTime(startedAt));
        return connection;
    }

    // A task claimed under a registration that has ended is not run: the reaper moves it (CTL-025).
    private void Start(Guid instanceId, ClaimedTask task)
    {
        try
        {
            state.RunIfCurrent(instanceId, () => executor.Start(task));
        }
#pragma warning disable CA1031 // One task that cannot start must not stop the others.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogStartFailed(exception, task.TaskId);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Claimed task {TaskId} could not be started.")]
    private partial void LogStartFailed(Exception exception, Guid taskId);
}
