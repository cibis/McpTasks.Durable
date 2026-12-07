using System.Data.Common;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.ControlPlane.Heartbeat;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using InstanceState = McpTasks.Durable.ControlPlane.Heartbeat.InstanceState;

namespace McpTasks.Durable.ControlPlane.InstanceLoop;

/// <summary>
/// The instance loop, on its own thread: poll, reconcile, hand over answers and abandoned tasks,
/// claim, and refresh the admission statistics. It opens an instance-loop connection for each step
/// and gives it back, as that plane may hold only one.
/// </summary>
/// <remarks>CTL-001, CTL-020, CTL-021, CTL-022, CTL-023, CTL-024, CTL-025, CTL-028, CTL-029, CTL-050</remarks>
internal sealed partial class InstanceLoopWorker : IDisposable
{
    // The most one claim takes, whatever ClaimBatchSize says (CTL-024).
    private const int MaxClaimBatchSize = 16;

    private readonly ITaskStorageProvider _storage;
    private readonly ITaskExecutor _executor;
    private readonly ICancellationRegistry _registry;
    private readonly ISlotAccounting _slots;
    private readonly ITaskToolCatalog _tools;
    private readonly InstanceState _state;
    private readonly ClaimWindow _claims;
    private readonly AdmissionStatistics _statistics;
    private readonly IMcpTasksMetrics _metrics;
    private readonly TimeProvider _timeProvider;
    private readonly DurableTasksOptions _options;
    private readonly ILogger<InstanceLoopWorker> _logger;
    private readonly ControlThread _thread;

    // Used only by the loop's thread. Claims are timed from the start of their tick.
    private long _tickStarted;
    private long? _lastClaim;
    private bool _lastClaimFoundWork;
    private long? _lastRefresh;

    public InstanceLoopWorker(
        ITaskStorageProvider storage,
        ITaskExecutor executor,
        ICancellationRegistry registry,
        ISlotAccounting slots,
        ITaskToolCatalog tools,
        InstanceState state,
        ClaimWindow claims,
        AdmissionStatistics statistics,
        IMcpTasksMetrics metrics,
        TimeProvider timeProvider,
        IOptions<DurableTasksOptions> options,
        ILogger<InstanceLoopWorker> logger)
    {
        _storage = storage;
        _executor = executor;
        _registry = registry;
        _slots = slots;
        _tools = tools;
        _state = state;
        _claims = claims;
        _statistics = statistics;
        _metrics = metrics;
        _timeProvider = timeProvider;
        _options = options.Value;
        _logger = logger;
        _thread = new ControlThread("mcptasks-instance-loop", timeProvider);
    }

    public void Start() => _thread.Start(Run);

    public Task StopAsync() => _thread.StopAsync();

    public void Dispose() => _thread.Dispose();

    private void Run(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            _tickStarted = _timeProvider.GetTimestamp();

            // Blocks this thread, which is the loop's own, until the tick is done.
            RunStep(WorkAsync, stop);
            if (_lastRefresh is not { } last
                || _timeProvider.GetElapsedTime(last, _tickStarted) >= _options.AdmissionStatisticsInterval)
            {
                RunStep(RefreshStatisticsAsync, stop);
            }

            _metrics.LoopCompleted(_timeProvider.GetElapsedTime(_tickStarted));
            _thread.WaitUntil(NextTick());
        }
    }

    private void RunStep(Func<CancellationToken, Task> step, CancellationToken stop)
    {
        try
        {
            step(stop).GetAwaiter().GetResult();
        }
#pragma warning disable CA1031 // The loop must survive any failure; the next tick tries again.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            if (!stop.IsCancellationRequested)
            {
                LogTickFailed(exception);
            }
        }
    }

    // A tick follows the last one after the interval, 20 % either way. When the idle claim falls due
    // within that range the tick comes then, so that jitter does not stretch the claim interval
    // (CTL-024).
    private long NextTick()
    {
        var interval = _options.InstanceLoopInterval;
        if (_lastClaim is { } last && !_lastClaimFoundWork)
        {
            var claimDue = ControlThread.After(_timeProvider, last, _options.IdleClaimInterval);
            if (claimDue >= ControlThread.After(_timeProvider, _tickStarted, interval * 0.8)
                && claimDue <= ControlThread.After(_timeProvider, _tickStarted, interval * 1.2))
            {
                return claimDue;
            }
        }

        return ControlThread.After(_timeProvider, _tickStarted, ControlThread.Jittered(interval));
    }

    private async Task WorkAsync(CancellationToken cancellationToken)
    {
        var instanceId = _state.InstanceId;
        if (!_state.IsActive)
        {
            return;
        }

        var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await PollAsync(connection, instanceId, cancellationToken).ConfigureAwait(false);
            await ClaimAsync(connection, instanceId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task PollAsync(DbConnection connection, Guid instanceId, CancellationToken cancellationToken)
    {
        // Taken before the poll: a task that ends during the poll is not taken for abandoned (CTL-050).
        var runningBefore = _registry.Snapshot().Select(entry => entry.TaskId).ToHashSet();
        var pollStarted = _timeProvider.GetTimestamp();
        var rows = await _storage.Dialect
            .PollInstanceAsync(connection, instanceId, cancellationToken)
            .ConfigureAwait(false);
        _state.MarkDatabaseReachable();

        // A task claimed after the poll started may be missing from its result (CTL-021).
        var owned = rows.Select(row => row.TaskId).ToHashSet();
        foreach (var entry in _registry.Snapshot())
        {
            if (entry.CreatedAt < pollStarted && !owned.Contains(entry.TaskId))
            {
                _registry.Cancel(entry.TaskId);
            }
        }

        // Before the claim, so answered tasks take free slots first (CTL-022).
        foreach (var row in rows)
        {
            if (row.PendingRequestId is { } requestId && _state.IsCurrent(instanceId))
            {
                _executor.TryDeliverAnswer(row.TaskId, requestId);
            }
        }

        // Every claim received before the poll was started on this thread, so a task with no entry
        // then is not being run here (CTL-050).
        foreach (var taskId in owned)
        {
            if (!runningBefore.Contains(taskId) && _state.IsCurrent(instanceId))
            {
                _executor.TryFailAbandoned(taskId, instanceId);
            }
        }
    }

    private async Task ClaimAsync(DbConnection connection, Guid instanceId, CancellationToken cancellationToken)
    {
        var freeSlots = _slots.FreeRunningSlots;
        if (!_state.IsCurrent(instanceId)
            || _state.IsDraining
            || freeSlots <= 0
            || _slots.FreeWaitingSlots <= 0
            || _slots.AnswersWaitingForSlot > 0)
        {
            return;
        }

        if (!_lastClaimFoundWork
            && _lastClaim is { } last
            && _timeProvider.GetElapsedTime(last, _tickStarted) < _options.IdleClaimInterval)
        {
            return;
        }

        var tools = _tools.ToolNames;
        if (tools.Count == 0)
        {
            return;
        }

        _lastClaim = _tickStarted;
        _lastClaimFoundWork = false;
        var result = await _storage.Dialect
            .ClaimAsync(
                connection,
                instanceId,
                tools,
                Math.Min(freeSlots, Math.Min(_options.ClaimBatchSize, MaxClaimBatchSize)),
                cancellationToken)
            .ConfigureAwait(false);
        _state.MarkDatabaseReachable();

        if (!result.InstanceActive)
        {
            _state.TryFence(instanceId, FenceReason.Reaped);
            return;
        }

        _lastClaimFoundWork = result.Tasks.Count > 0;
        _claims.Record(result.Tasks.Count);
        foreach (var task in result.Tasks)
        {
            // Null: the provider does not report it, which is not zero (CTL-029).
            if (task.QueuedFor is { } queued)
            {
                _metrics.QueueWait(queued);
            }

            Start(instanceId, task);
        }
    }

    // A task claimed under a registration that has ended is not run: the reaper moves it (CTL-025).
    private void Start(Guid instanceId, ClaimedTask task)
    {
        try
        {
            _state.RunIfCurrent(instanceId, () => _executor.Start(task));
        }
#pragma warning disable CA1031 // One task that cannot start must not stop the others.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogStartFailed(exception, task.TaskId);
        }
    }

    private async Task RefreshStatisticsAsync(CancellationToken cancellationToken)
    {
        var startedAt = _timeProvider.GetTimestamp();
        _lastRefresh = _tickStarted;
        var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var statistics = await _storage.Dialect
                .ReadAdmissionStatisticsAsync(connection, cancellationToken)
                .ConfigureAwait(false);
            _state.MarkDatabaseReachable();
            _statistics.Publish(statistics, startedAt);
        }
    }

    private async ValueTask<DbConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        var startedAt = _timeProvider.GetTimestamp();
        var connection = await _storage
            .OpenConnectionAsync(ConnectionPlane.InstanceLoop, cancellationToken)
            .ConfigureAwait(false);
        _metrics.PoolWait(McpTasksPool.Control, _timeProvider.GetElapsedTime(startedAt));
        return connection;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "An instance loop tick failed.")]
    private partial void LogTickFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Claimed task {TaskId} could not be started.")]
    private partial void LogStartFailed(Exception exception, Guid taskId);
}
