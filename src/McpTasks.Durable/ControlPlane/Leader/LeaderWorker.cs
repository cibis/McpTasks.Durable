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

namespace McpTasks.Durable.ControlPlane.Leader;

/// <summary>
/// The leader duties, on their own thread: each tick the leader check and, on the leader, the reaper;
/// the cleaner one batch at a time, so a long cleaner run does not hold the reaper back, and after
/// each run the count of the cleaner backlog. It opens a leader connection for each step and gives it
/// back, as that plane may hold only one. In broker mode the scheduled leader
/// (<c>LeaderWorker.Scheduled.cs</c>) replaces the cycle.
/// </summary>
/// <remarks>CTL-001, CTL-030, CTL-031, CTL-032, CTL-033, CTL-034, CTL-035, CTL-036, CTL-037, CTL-038, CTL-039, CTL-047, CTL-048, CTL-049, CTL-057, CTL-059…066</remarks>
internal sealed partial class LeaderWorker : IDisposable
{
    private const int ReaperBatchSize = 500;
    private const int MaxCleanerBatchSize = 1_000;

    private readonly ITaskStorageProvider _storage;
    private readonly IControlStatements _statements;
    private readonly InstanceState _state;
    private readonly ITerminalNotifier _notifier;
    private readonly ISignalPublisher _signals;
    private readonly IMcpTasksMetrics _metrics;
    private readonly TimeProvider _timeProvider;
    private readonly DurableTasksOptions _options;
    private readonly ILogger<LeaderWorker> _logger;
    private readonly ControlThread _thread;

    // Used only by the leader's thread: since when its connection has worked without a failure.
    private long? _connectedSince;

    // Written by the leader's thread, read during metric collection.
    private volatile Backlog? _backlog;

    public LeaderWorker(
        ITaskStorageProvider storage,
        IControlStatements statements,
        InstanceState state,
        ITerminalNotifier notifier,
        ISignalPublisher signals,
        IMcpTasksMetrics metrics,
        TimeProvider timeProvider,
        IOptions<DurableTasksOptions> options,
        ILogger<LeaderWorker> logger,
        IMcpTaskSignalBroker? broker = null)
    {
        _broker = broker;
        _storage = storage;
        _statements = statements;
        _state = state;
        _notifier = notifier;
        _signals = signals;
        _metrics = metrics;
        _timeProvider = timeProvider;
        _options = options.Value;
        _logger = logger;
        _thread = new ControlThread("mcptasks-leader", timeProvider);
        metrics.ObserveCleanerBacklog(ReadBacklog);
    }

    // In broker mode the scheduled leader runs; otherwise the cycle (CTL-030, CTL-059).
    public void Start() => _thread.Start(_broker is not null ? RunScheduled : Run);

    /// <summary>
    /// Stops the thread. A round trip under way may not be interrupted (STO-049): the task waits for
    /// it at most the control statement timeout of real time, after which the thread ends on its own.
    /// </summary>
    /// <remarks>CTL-048</remarks>
    public async Task StopAsync() =>
        await _thread.StopAsync()
            .WaitAsync(_options.ControlStatementTimeout)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    public void Dispose() => _thread.Dispose();

    private void Run(CancellationToken stop)
    {
        var nextTick = _timeProvider.GetTimestamp();
        var nextCleanerRun = nextTick;
        long? cleanerStarted = null;
        var countDue = false;

        while (!stop.IsCancellationRequested)
        {
            var now = _timeProvider.GetTimestamp();
            if (now >= nextTick)
            {
                nextTick = ControlThread.After(
                    _timeProvider, now, ControlThread.Jittered(_options.ReaperInterval));

                // Blocks this thread, which is the leader's own, until the step is done. A failed
                // tick also ends the cleaner run under way, even if the next tick, already due
                // after a slow one, leads again before the run's next batch (CTL-036).
                if (!RunStep(TickAsync(stop), stop) && cleanerStarted is not null)
                {
                    cleanerStarted = null;
                    countDue = true;
                }
            }

            // A step of its own, so a tick that has fallen due comes first. After a failed run it
            // waits until this instance leads again.
            if (countDue && _state.IsLeader)
            {
                countDue = false;
                RunStep(CountBacklogAsync(stop), stop);
                continue;
            }

            now = _timeProvider.GetTimestamp();
            if (cleanerStarted is null && _state.IsLeader && now >= nextCleanerRun)
            {
                cleanerStarted = now;
                nextCleanerRun = ControlThread.After(_timeProvider, now, _options.CleanerInterval);
            }

            if (cleanerStarted is { } started)
            {
                // The next batch follows at once, after a tick that has fallen due.
                if (!RunStep(CleanBatchAsync(started, stop), stop))
                {
                    cleanerStarted = null;
                    countDue = true;
                }

                continue;
            }

            _thread.WaitUntil(_state.IsLeader ? Math.Min(nextTick, nextCleanerRun) : nextTick);
        }
    }

    // False when the step is over or failed. A failure counts as a lost connection.
    private bool RunStep(Task<bool> step, CancellationToken stop)
    {
        try
        {
            return step.GetAwaiter().GetResult();
        }
#pragma warning disable CA1031 // The thread must survive any failure; a later tick tries again.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _connectedSince = null;
            StopLeading(_state.InstanceId);
            if (!stop.IsCancellationRequested)
            {
                LogStepFailed(exception);
            }

            return false;
        }
    }

    private async Task<bool> TickAsync(CancellationToken cancellationToken)
    {
        var instanceId = _state.InstanceId;
        if (!_state.IsCurrent(instanceId))
        {
            StopLeading(instanceId);
            return false;
        }

        var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var isLeader = await _statements
                .IsLeaderAsync(connection, instanceId, cancellationToken)
                .ConfigureAwait(false);
            _state.MarkDatabaseReachable();
            _connectedSince ??= _timeProvider.GetTimestamp();
            if (isLeader)
            {
                _state.SetLeader(instanceId, true);
                await ReapAsync(connection, instanceId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                StopLeading(instanceId);
            }
        }

        return true;
    }

    // A count made while leading is not reported again once the leadership was lost (CTL-039).
    private void StopLeading(Guid instanceId)
    {
        _backlog = null;
        _state.SetLeader(instanceId, false);
    }

    // The four steps in order. The conditions are checked again before every statement (CTL-031).
    // False when they stopped the pass before its end.
    private async Task<bool> ReapAsync(DbConnection connection, Guid instanceId, CancellationToken cancellationToken)
    {
        if (!MayReap(instanceId))
        {
            return false;
        }

        var dead = await _storage.Dialect
            .MarkDeadInstancesAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        if (dead > 0)
        {
            _metrics.InstancesReaped(dead);
            LogReaped(dead);
        }

        // A full batch means more may be due.
        var request = ReaperRequest();
        SweepResult swept;
        do
        {
            if (!MayReap(instanceId))
            {
                return false;
            }

            swept = await _storage.Dialect
                .SweepOrphanedTasksAsync(connection, request, cancellationToken)
                .ConfigureAwait(false);
            CountFailedTasks(TaskTerminalReason.InstanceDead, swept.InstanceDead);
            CountFailedTasks(TaskTerminalReason.Fenced, swept.Fenced);
            CountFailedTasks(TaskTerminalReason.Drained, swept.Drained);
            HandOver(swept.Tasks, instanceId);
            await NotifyEndedAsync(swept.Tasks, cancellationToken).ConfigureAwait(false);
        }
        while (swept.Total >= ReaperBatchSize);

        if (!await ExpireAsync(connection, instanceId, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        if (!MayReap(instanceId))
        {
            return false;
        }

        await _storage.Dialect.DeleteDeadInstancesAsync(connection, cancellationToken).ConfigureAwait(false);
        _state.MarkDatabaseReachable();
        return true;
    }

    // Reaper step 3 in batches (CTL-034, CTL-038). False when CTL-031 stopped it before its end.
    private async Task<bool> ExpireAsync(DbConnection connection, Guid instanceId, CancellationToken cancellationToken)
    {
        var request = ReaperRequest();
        IReadOnlyList<ReapedTask> expired;
        do
        {
            if (!MayReap(instanceId))
            {
                return false;
            }

            expired = await _storage.Dialect
                .ExpireTasksAsync(connection, request, cancellationToken)
                .ConfigureAwait(false);
            CountFailedTasks(TaskTerminalReason.Ttl, expired.Count);
            HandOver(expired, instanceId);
            await NotifyEndedAsync(expired, cancellationToken).ConfigureAwait(false);
        }
        while (expired.Count >= ReaperBatchSize);

        return true;
    }

    private ReaperMoveRequest ReaperRequest() =>
        new(ReaperBatchSize, _options.TaskTtl, _options.FinishedRetention ?? _options.TaskTtl);

    // With a broker, tells the owners of the moved tasks; a failed send is logged only (CTL-057).
    private async Task NotifyEndedAsync(IReadOnlyList<ReapedTask> tasks, CancellationToken cancellationToken)
    {
        if (!_signals.IsEnabled)
        {
            return;
        }

        var sends = new List<Task<bool>>();
        foreach (var task in tasks)
        {
            if (task.InstanceId is { } owner)
            {
                sends.Add(Send(owner, task.TaskId));
            }
        }

        var failed = (await Task.WhenAll(sends).ConfigureAwait(false)).Count(sent => !sent);
        if (failed > 0)
        {
            LogNotifyFailed(failed);
        }

        async Task<bool> Send(Guid owner, Guid taskId)
        {
            try
            {
                await _signals
                    .NotifyAsync(owner, new McpTaskSignal(McpTaskSignalKind.Ended, taskId), cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }
#pragma warning disable CA1031 // The move has committed; the owner's next poll after a broker outage finds it.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    LogSendFailed(exception, taskId);
                }

                return false;
            }
        }
    }


    // Counts each task a committed reaper batch moved (CTL-038, CTL-047).
    private void CountFailedTasks(TaskTerminalReason reason, int tasks)
    {
        for (var task = 0; task < tasks; task++)
        {
            _metrics.TaskTerminal(TaskTerminalStatus.Failed, reason);
        }
    }

    // For the terminal callback, which this thread does not wait for. The moves have committed, so
    // nothing is checked here: this instance may no longer reap, or be stopping (CTL-049).
    private void HandOver(IReadOnlyList<ReapedTask> tasks, Guid instanceId)
    {
        foreach (var task in tasks)
        {
            _notifier.Notify(task, instanceId);
        }
    }

    // The reaper trusts the leases only while this instance's own are being renewed, and not at once
    // after its connection came back: others may not have renewed theirs yet (CTL-031).
    private bool MayReap(Guid instanceId) =>
        _state.IsCurrent(instanceId)
        && _state.LastHeartbeatStart is { } heartbeat
        && _timeProvider.GetElapsedTime(heartbeat) <= _options.ReaperHeartbeatWindow
        && _connectedSince is { } since
        && _timeProvider.GetElapsedTime(since) >= _options.ReaperReconnectGrace;

    // True while the run goes on: a full batch was deleted and the run has time left (CTL-036).
    private async Task<bool> CleanBatchAsync(long runStarted, CancellationToken cancellationToken)
    {
        if (!_state.IsLeader || _timeProvider.GetElapsedTime(runStarted) >= _options.CleanerTimeBudget)
        {
            return false;
        }

        var batchSize = Math.Min(_options.CleanerBatchSize, MaxCleanerBatchSize);
        var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var deleted = await _statements
                .DeleteDueFinishedTasksAsync(connection, batchSize, cancellationToken)
                .ConfigureAwait(false);
            _state.MarkDatabaseReachable();
            return deleted >= batchSize
                && _timeProvider.GetElapsedTime(runStarted) < _options.CleanerTimeBudget;
        }
    }

    // A failed count only leaves the gauge without a value: it does not hold the reaper back. A
    // connection that cannot be opened fails the step (CTL-039).
    private async Task<bool> CountBacklogAsync(CancellationToken cancellationToken)
    {
        var instanceId = _state.InstanceId;
        var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            try
            {
                var count = await _statements
                    .CountDueFinishedTasksAsync(connection, cancellationToken)
                    .ConfigureAwait(false);
                _state.MarkDatabaseReachable();
                _backlog = new Backlog(instanceId, count);
            }
#pragma warning disable CA1031 // The count is only reported; the next cleaner run counts again.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                _backlog = null;
                if (!cancellationToken.IsCancellationRequested)
                {
                    LogCountFailed(exception);
                }
            }
        }

        return true;
    }

    // The source of mcptasks.cleaner.backlog: from memory, and only on the leader (CTL-039).
    private long? ReadBacklog() =>
        _backlog is { } backlog && _state.IsLeader && _state.InstanceId == backlog.InstanceId
            ? backlog.Count
            : null;

    private async ValueTask<DbConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        var startedAt = _timeProvider.GetTimestamp();
        var connection = await _storage
            .OpenConnectionAsync(ConnectionPlane.Leader, cancellationToken)
            .ConfigureAwait(false);
        _metrics.PoolWait(McpTasksPool.Control, _timeProvider.GetElapsedTime(startedAt));
        return connection;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A leader step failed.")]
    private partial void LogStepFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The reaper marked {Count} instances with an expired lease as dead.")]
    private partial void LogReaped(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The cleaner backlog could not be counted.")]
    private partial void LogCountFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The owner of task {TaskId} could not be told that the task ended.")]
    private partial void LogSendFailed(Exception exception, Guid taskId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The owners of {Count} tasks moved by the reaper could not be told.")]
    private partial void LogNotifyFailed(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Queued work for tool {ToolName} could not be announced again.")]
    private partial void LogAnnounceFailed(Exception exception, string toolName);

    // The count and the registration that made it.
    private sealed record Backlog(Guid InstanceId, long Count);
}
