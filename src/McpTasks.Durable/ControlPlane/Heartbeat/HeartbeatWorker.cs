using System.Data;
using System.Data.Common;
using System.Text.Json;
using McpTasks.Durable.ControlPlane.InstanceLoop;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.ControlPlane.Heartbeat;

/// <summary>
/// The heartbeat and the self-fence watchdog, on two dedicated threads. The watchdog thread schedules
/// the attempts, watches the clock and ticks; the statement thread owns the heartbeat connection and
/// runs one attempt at a time with synchronous calls, so a statement that hangs delays neither the
/// fence nor the tick. The drain's last statement, which marks the row dead, runs here too.
/// </summary>
/// <remarks>CTL-001, CTL-003, CTL-010, CTL-011, CTL-012, CTL-013, CTL-015, CTL-016, CTL-042</remarks>
internal sealed partial class HeartbeatWorker : IDisposable
{
    private readonly ITaskStorageProvider _storage;
    private readonly IControlStatements _statements;
    private readonly InstanceState _state;
    private readonly ClaimWindow _claims;
    private readonly IMcpTasksMetrics _metrics;
    private readonly TimeProvider _timeProvider;
    private readonly DurableTasksOptions _options;
    private readonly ILogger<HeartbeatWorker> _logger;
    private readonly ControlThread _watchdog;
    private readonly ControlThread _statementThread;
    private readonly TaskCompletionSource _retired = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Handed from the watchdog thread to the statement thread.
    private Attempt? _pending;
    private volatile bool _retireRequested;

    // Used only by the statement thread.
    private DbConnection? _connection;

    public HeartbeatWorker(
        ITaskStorageProvider storage,
        IControlStatements statements,
        InstanceState state,
        ClaimWindow claims,
        IMcpTasksMetrics metrics,
        TimeProvider timeProvider,
        IOptions<DurableTasksOptions> options,
        ILogger<HeartbeatWorker> logger)
    {
        _storage = storage;
        _statements = statements;
        _state = state;
        _claims = claims;
        _metrics = metrics;
        _timeProvider = timeProvider;
        _options = options.Value;
        _logger = logger;
        _watchdog = new ControlThread("mcptasks-heartbeat", timeProvider);
        _statementThread = new ControlThread("mcptasks-heartbeat-statements", timeProvider);
    }

    private enum AttemptKind
    {
        Register,
        Heartbeat,
        Retire,
    }

    /// <summary>
    /// Completes when, after <see cref="Retire"/>, the row has been marked dead, or there is no row
    /// to mark.
    /// </summary>
    /// <remarks>CTL-042</remarks>
    public Task Retired => _retired.Task;

    public void Start()
    {
        _statementThread.Start(RunStatements);
        _watchdog.Start(Run);
    }

    /// <summary>
    /// Ends the registration: no further heartbeat or registration is started, and once none is under
    /// way the row is marked dead (drained; fenced if the instance is fenced), retried every
    /// heartbeat interval until it succeeds. Does not wait.
    /// </summary>
    /// <remarks>CTL-042</remarks>
    public void Retire()
    {
        _retireRequested = true;
        _watchdog.Wake();
    }

    /// <summary>
    /// Stops both threads. A statement under way cannot be interrupted: the task waits for it at most
    /// the control statement timeout, after which its thread ends on its own.
    /// </summary>
    public Task StopAsync() => _watchdog.StopAsync();

    public void Dispose()
    {
        _watchdog.Dispose();
        _statementThread.Dispose();
    }

    private void Run(CancellationToken stop)
    {
        var interval = TimeSpan.FromSeconds(_options.HeartbeatIntervalSeconds);
        var nextAttempt = _timeProvider.GetTimestamp();
        var handledFence = Guid.Empty;
        var retiring = false;
        Attempt? attempt = null;

        while (!stop.IsCancellationRequested)
        {
            try
            {
                _state.Tick();

                // The watchdog comes first: a success that is only seen after the deadline is late.
                if (_state.IsActive && _timeProvider.GetTimestamp() >= _state.SelfFenceDeadline)
                {
                    _state.TryFence(_state.InstanceId, FenceReason.Watchdog);
                }

                if (attempt is { IsDone: true })
                {
                    var completed = attempt;
                    attempt = null;
                    Complete(completed);
                }

                if (!retiring && _retireRequested)
                {
                    retiring = true;
                    _state.BeginRetiring();
                    nextAttempt = _timeProvider.GetTimestamp();
                }

                // Also covers a fence by the instance loop: recover at once.
                if (_state.IsFenced && _state.InstanceId != handledFence)
                {
                    handledFence = _state.InstanceId;
                    if (attempt is not null)
                    {
                        attempt.IsAbandoned = true;
                    }

                    nextAttempt = _timeProvider.GetTimestamp();
                }

                // An instance that never registered has no row to mark.
                if (retiring && attempt is null && _state.InstanceId == Guid.Empty)
                {
                    _retired.TrySetResult();
                }

                var retired = _retired.Task.IsCompleted;
                var now = _timeProvider.GetTimestamp();
                if (attempt is null && !retired && now >= nextAttempt)
                {
                    var scheduled = nextAttempt;
                    nextAttempt = ControlThread.After(_timeProvider, now, ControlThread.Jittered(interval));
                    attempt = Begin(retiring, now, _timeProvider.GetElapsedTime(scheduled, now));
                }

                var wakeAt = attempt is null && !retired
                    ? nextAttempt
                    : ControlThread.After(_timeProvider, now, interval);
                if (_state.IsActive && _state.SelfFenceDeadline is { } deadline)
                {
                    wakeAt = Math.Min(wakeAt, deadline);
                }

                _watchdog.WaitUntil(wakeAt);
            }
#pragma warning disable CA1031 // The watchdog must survive any failure.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogThreadFailed(exception);
                _watchdog.WaitUntil(ControlThread.After(_timeProvider, _timeProvider.GetTimestamp(), interval));
            }
        }

        // The connection is in use until the attempt under way ends, so the wait is bounded.
        _ = _statementThread.StopAsync();
        _statementThread.Join(_options.ControlStatementTimeout);
    }

    private Attempt Begin(bool retiring, long startedAt, TimeSpan lateness)
    {
        Attempt attempt;
        if (retiring)
        {
            var reason = _state.IsFenced ? InstanceDeadReason.Fenced : InstanceDeadReason.Drained;
            attempt = new Attempt(AttemptKind.Retire, _state.InstanceId, null, reason, startedAt, lateness);
        }
        else if (_state.IsActive)
        {
            attempt = new Attempt(
                AttemptKind.Heartbeat, _state.InstanceId, null, default, startedAt, lateness);
        }
        else
        {
            Guid? fencedId = _state.IsFenced ? _state.InstanceId : null;
            attempt = new Attempt(
                AttemptKind.Register, StorageIds.NewInstanceId(), fencedId, default, startedAt, lateness);
        }

        Volatile.Write(ref _pending, attempt);
        _statementThread.Wake();
        return attempt;
    }

    private void Complete(Attempt attempt)
    {
        if (attempt.Error is { } error)
        {
            // A heartbeat overtaken by a fence no longer matters.
            if (attempt.IsAbandoned)
            {
                return;
            }

            switch (attempt.Kind)
            {
                case AttemptKind.Heartbeat:
                    _metrics.HeartbeatFailed();
                    LogHeartbeatFailed(error, attempt.InstanceId);
                    break;
                case AttemptKind.Retire:
                    LogRetireFailed(error, attempt.InstanceId);
                    break;
                default:
                    LogRegistrationFailed(error);
                    break;
            }

            return;
        }

        _state.MarkDatabaseReachable();

        switch (attempt.Kind)
        {
            case AttemptKind.Register:
                _state.Register(attempt.InstanceId, attempt.StartedAt);
                break;
            case AttemptKind.Retire:
                _state.MarkDrained(attempt.InstanceId);
                LogRetired(attempt.InstanceId, attempt.Reason);
                _retired.TrySetResult();
                break;
            default:
                if (attempt.Rows == 0)
                {
                    _state.TryFence(attempt.InstanceId, FenceReason.Reaped);
                }
                else
                {
                    _state.RecordHeartbeat(attempt.InstanceId, attempt.StartedAt);
                    _metrics.HeartbeatCompleted(
                        _timeProvider.GetElapsedTime(attempt.StartedAt, attempt.CompletedAt), attempt.Lateness);
                }

                break;
        }
    }

    // The statement thread: it alone uses the connection.
    private void RunStatements(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            _statementThread.WaitForWake();
            if (!stop.IsCancellationRequested && Interlocked.Exchange(ref _pending, null) is { } attempt)
            {
                Execute(attempt);
                _watchdog.Wake();
            }
        }

        Disconnect();
    }

    private void Execute(Attempt attempt)
    {
        try
        {
            var connection = Connect();
            var lease = TimeSpan.FromSeconds(_options.LeaseSeconds);
            switch (attempt.Kind)
            {
                case AttemptKind.Register:
                    // After a fence the old row is marked first. Its tasks are left to the reaper
                    // (CTL-015).
                    if (attempt.FencedId is { } old)
                    {
                        _statements.MarkDead(connection, old, InstanceDeadReason.Fenced);
                    }

                    _statements.Register(connection, attempt.InstanceId, lease, SerializeLabels());
                    break;
                case AttemptKind.Retire:
                    _statements.MarkDead(connection, attempt.InstanceId, attempt.Reason);
                    break;
                default:
                    attempt.Rows = _storage.Heartbeat(
                        connection, null, attempt.InstanceId, lease, _claims.Count());
                    break;
            }

            attempt.CompletedAt = _timeProvider.GetTimestamp();
        }
#pragma warning disable CA1031 // The failure is handed to the watchdog thread.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            attempt.Error = exception;
            Disconnect();
        }
        finally
        {
            // Published last: the watchdog thread reads the outcome only after this.
            attempt.IsDone = true;
        }
    }

    private string? SerializeLabels() =>
        _options.InstanceLabels.Count == 0 ? null : JsonSerializer.Serialize(_options.InstanceLabels);

    private DbConnection Connect()
    {
        if (_connection is { State: ConnectionState.Closed or ConnectionState.Broken })
        {
            Disconnect();
        }

        return _connection ??= _storage.OpenHeartbeatConnection();
    }

    private void Disconnect()
    {
        if (_connection is not { } connection)
        {
            return;
        }

        _connection = null;
        try
        {
            connection.Dispose();
        }
#pragma warning disable CA1031 // A broken connection that fails to close must not hide the first failure.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogCloseFailed(exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The heartbeat of instance {InstanceId} failed.")]
    private partial void LogHeartbeatFailed(Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The instance could not register.")]
    private partial void LogRegistrationFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The row of instance {InstanceId} could not be marked dead.")]
    private partial void LogRetireFailed(Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "The row of instance {InstanceId} is marked dead ({Reason}).")]
    private partial void LogRetired(Guid instanceId, InstanceDeadReason reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The heartbeat connection did not close cleanly.")]
    private partial void LogCloseFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "An iteration of the heartbeat thread failed.")]
    private partial void LogThreadFailed(Exception exception);

    private sealed class Attempt(
        AttemptKind kind,
        Guid instanceId,
        Guid? fencedId,
        InstanceDeadReason reason,
        long startedAt,
        TimeSpan lateness)
    {
        private volatile bool _isDone;

        public AttemptKind Kind { get; } = kind;

        public Guid InstanceId { get; } = instanceId;

        // The fenced registration to mark dead before registering.
        public Guid? FencedId { get; } = fencedId;

        // The dead reason a retire attempt writes.
        public InstanceDeadReason Reason { get; } = reason;

        public long StartedAt { get; } = startedAt;

        public TimeSpan Lateness { get; } = lateness;

        // Used only by the watchdog thread.
        public bool IsAbandoned { get; set; }

        // The outcome, written by the statement thread before IsDone.
        public int Rows { get; set; }

        public long CompletedAt { get; set; }

        public Exception? Error { get; set; }

        public bool IsDone
        {
            get => _isDone;
            set => _isDone = value;
        }
    }
}
