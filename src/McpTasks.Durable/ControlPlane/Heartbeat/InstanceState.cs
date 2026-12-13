using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.ControlPlane.Heartbeat;

/// <summary>
/// The instance's registration and fence. Changes are serialised; reads take no lock.
/// </summary>
/// <remarks>CTL-010, CTL-012, CTL-013, CTL-014, CTL-015, CTL-016, CTL-017, CTL-030, CTL-042, CTL-055, CTL-070</remarks>
internal sealed partial class InstanceState : IInstanceState, IDisposable
{
    private const long Never = long.MinValue;

    private readonly ICancellationRegistry _registry;
    private readonly IMcpTasksMetrics _metrics;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _selfFenceAfter;
    private readonly ILogger<InstanceState> _logger;
    private readonly Lock _gate = new();

    private volatile Registration _current = new(Guid.Empty, new CancellationTokenSource());
    private volatile bool _draining;

    // Set once, under the gate, when the drain starts marking the row.
    private bool _retiring;
    private long _heartbeatThreadLastTick = Never;
    private long _databaseLastReachable = Never;
    private long _brokerUnreachableSince = Never;

    // Broker mode: the registration the coordinator last subscribed for, boxed so reads are atomic (CTL-070).
    private volatile bool _subscriptionRequired;
    private volatile object? _subscribedFor;

    public InstanceState(
        ICancellationRegistry registry,
        IMcpTasksMetrics metrics,
        TimeProvider timeProvider,
        IOptions<DurableTasksOptions> options,
        ILogger<InstanceState> logger)
    {
        _registry = registry;
        _metrics = metrics;
        _timeProvider = timeProvider;
        _selfFenceAfter = TimeSpan.FromSeconds(options.Value.SelfFenceAfterSeconds);
        _logger = logger;
    }

    public Guid InstanceId => _current.InstanceId;

    public bool IsActive => _current is { IsRegistered: true, IsFenced: false, IsDrained: false };

    public bool IsFenced => _current.IsFenced;

    public bool IsDraining => _draining;

    public bool IsLeader => _current is { IsRegistered: true, IsFenced: false, IsDrained: false, IsLeader: true };

    public long? LastHeartbeatStart => _current.LastHeartbeatStart;

    public long? HeartbeatThreadLastTick => Read(ref _heartbeatThreadLastTick);

    // While the broker is unreachable it reports no later time than the start of the outage, which
    // makes the instance not ready (CTL-055). In broker mode it reports nothing until the coordinator
    // has subscribed for the current registration (CTL-070).
    public long? DatabaseLastReachable
    {
        get
        {
            if (_subscriptionRequired && !(_subscribedFor is Guid subscribed && subscribed == InstanceId))
            {
                return null;
            }

            return Read(ref _brokerUnreachableSince) is { } since && Read(ref _databaseLastReachable) is { } reachable
                ? Math.Min(since, reachable)
                : Read(ref _databaseLastReachable);
        }
    }

    /// <summary>
    /// Broker mode: the instance is not ready until <see cref="MarkSubscribed"/> names its current
    /// registration. Called once, before the threads start.
    /// </summary>
    /// <remarks>CTL-070</remarks>
    public void RequireSubscription() => _subscriptionRequired = true;

    /// <summary>The broker coordinator has subscribed for <paramref name="instanceId"/>.</summary>
    /// <remarks>CTL-070</remarks>
    public void MarkSubscribed(Guid instanceId) => _subscribedFor = instanceId;

    /// <summary>Whether the broker is reported unreachable (CTL-055).</summary>
    public bool IsBrokerUnreachable => Read(ref _brokerUnreachableSince) is not null;

    /// <summary>
    /// Reports the broker unreachable since <paramref name="since"/>, or reachable again when null.
    /// </summary>
    /// <remarks>CTL-055</remarks>
    public void SetBrokerUnreachable(long? since) => Interlocked.Exchange(ref _brokerUnreachableSince, since ?? Never);

    public long? SelfFenceDeadline => _current.SelfFenceDeadline;

    public CancellationToken FenceToken => _current.FenceToken;

    /// <summary>Stops claiming from now on.</summary>
    /// <remarks>CTL-023, CTL-040</remarks>
    public void MarkDraining() => _draining = true;

    /// <summary>
    /// The drain is about to mark the row: from now on a row found to be no longer active is
    /// expected and does not fence the instance.
    /// </summary>
    /// <remarks>CTL-042</remarks>
    public void BeginRetiring()
    {
        lock (_gate)
        {
            _retiring = true;
        }
    }

    /// <summary>
    /// The row of this registration has been marked dead by the drain: the instance is not active any
    /// more.
    /// </summary>
    /// <remarks>CTL-025, CTL-042</remarks>
    public void MarkDrained(Guid instanceId)
    {
        lock (_gate)
        {
            if (_current.InstanceId == instanceId)
            {
                _current = _current with { IsDrained = true };
            }
        }
    }

    /// <summary>Records the outcome of a leader check made for this registration.</summary>
    /// <remarks>CTL-030</remarks>
    public void SetLeader(Guid instanceId, bool isLeader)
    {
        lock (_gate)
        {
            if (_current.InstanceId == instanceId)
            {
                _current = _current with { IsLeader = isLeader };
            }
        }
    }

    /// <summary>Records an iteration of the heartbeat thread.</summary>
    /// <remarks>CTL-016</remarks>
    public void Tick() => Interlocked.Exchange(ref _heartbeatThreadLastTick, _timeProvider.GetTimestamp());

    /// <summary>Records that the database answered a control statement.</summary>
    public void MarkDatabaseReachable()
    {
        var now = _timeProvider.GetTimestamp();
        var seen = Interlocked.Read(ref _databaseLastReachable);
        while (now > seen)
        {
            var previous = Interlocked.CompareExchange(ref _databaseLastReachable, now, seen);
            if (previous == seen)
            {
                return;
            }

            seen = previous;
        }
    }

    /// <summary>
    /// Takes over a new registration, which counts as a successful heartbeat. One that replaces a
    /// fenced registration counts as an instance restart.
    /// </summary>
    /// <param name="instanceId">The registered id.</param>
    /// <param name="startedAt">When the registration attempt started.</param>
    /// <remarks>CTL-010, CTL-013, CTL-015, CTL-017</remarks>
    public void Register(Guid instanceId, long startedAt)
    {
        bool afterFence;
        lock (_gate)
        {
            afterFence = _current.IsFenced;

            // The first registration keeps the token that was handed out before it.
            var fence = _current.IsRegistered ? new CancellationTokenSource() : _current.Fence;
            _current = new Registration(instanceId, fence)
            {
                IsRegistered = true,
                LastHeartbeatStart = startedAt,
                SelfFenceDeadline = ControlThread.After(_timeProvider, startedAt, _selfFenceAfter),
            };
        }

        if (afterFence)
        {
            _metrics.InstanceRestarted(McpTasksTelemetry.RestartCauses.Fence);
        }

        LogRegistered(instanceId);
    }

    /// <summary>Records a heartbeat that renewed the lease. Ignored once that registration ended.</summary>
    /// <remarks>CTL-013</remarks>
    public void RecordHeartbeat(Guid instanceId, long startedAt)
    {
        lock (_gate)
        {
            if (_current.InstanceId != instanceId || _current.IsFenced || _current.IsDrained)
            {
                return;
            }

            _current = _current with
            {
                LastHeartbeatStart = startedAt,
                SelfFenceDeadline = ControlThread.After(_timeProvider, startedAt, _selfFenceAfter),
            };
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/> if this registration is active and within its self-fence
    /// deadline. A fence or a new registration cannot take place while it runs, so it must be quick.
    /// </summary>
    /// <remarks>CTL-014, CTL-025</remarks>
    public bool RunIfCurrent(Guid instanceId, Action action)
    {
        lock (_gate)
        {
            if (!IsCurrent(instanceId))
            {
                return false;
            }

            action();
            return true;
        }
    }

    /// <summary>
    /// Whether this registration is the latest one, not fenced, not drained and not past its
    /// self-fence deadline.
    /// </summary>
    /// <remarks>CTL-014, CTL-023, CTL-025</remarks>
    public bool IsCurrent(Guid instanceId)
    {
        var current = _current;
        return current is { IsRegistered: true, IsFenced: false, IsDrained: false }
            && current.InstanceId == instanceId
            && _timeProvider.GetTimestamp() < current.SelfFenceDeadline;
    }

    /// <summary>
    /// Fences this registration: marks it fenced, cancels every registry entry and then the fence
    /// token. Returns false if it is not the latest registration or is already fenced or drained,
    /// and, once the drain is marking the row, for <see cref="FenceReason.Reaped"/>.
    /// </summary>
    /// <remarks>CTL-012, CTL-013, CTL-014, CTL-025, CTL-042</remarks>
    public bool TryFence(Guid instanceId, FenceReason reason)
    {
        Registration fenced;
        lock (_gate)
        {
            if (!_current.IsRegistered
                || _current.IsFenced
                || _current.IsDrained
                || _current.InstanceId != instanceId
                || (_retiring && reason == FenceReason.Reaped))
            {
                return false;
            }

            var now = _timeProvider.GetTimestamp();
            fenced = _current with
            {
                IsFenced = true,
                SelfFenceDeadline = Math.Min(_current.SelfFenceDeadline ?? now, now),
            };

            // Published before the cancel-all, so a task started meanwhile sees it.
            _current = fenced;
        }

        _registry.CancelAll();
        try
        {
            fenced.Fence.Cancel();
        }
        catch (AggregateException exception)
        {
            LogCallbackFailed(exception, instanceId);
        }

        _metrics.FenceEvent(reason);
        LogFenced(instanceId, reason);
        return true;
    }

    public void Dispose() => _current.Fence.Dispose();

    private static long? Read(ref long field)
    {
        var value = Interlocked.Read(ref field);
        return value == Never ? null : value;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Registered as instance {InstanceId}.")]
    private partial void LogRegistered(Guid instanceId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Instance {InstanceId} fenced itself ({Reason}); its running tasks are cancelled.")]
    private partial void LogFenced(Guid instanceId, FenceReason reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A fence callback of instance {InstanceId} threw.")]
    private partial void LogCallbackFailed(Exception exception, Guid instanceId);

    private sealed record Registration(Guid InstanceId, CancellationTokenSource Fence)
    {
        // Taken at creation: it stays readable after the source is disposed.
        public CancellationToken FenceToken { get; } = Fence.Token;

        public bool IsRegistered { get; init; }

        public bool IsFenced { get; init; }

        public bool IsDrained { get; init; }

        public bool IsLeader { get; init; }

        public long? LastHeartbeatStart { get; init; }

        public long? SelfFenceDeadline { get; init; }
    }
}
