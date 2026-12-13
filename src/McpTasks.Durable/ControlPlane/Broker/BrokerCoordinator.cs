using System.Collections.Concurrent;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.ControlPlane.Heartbeat;
using McpTasks.Durable.ControlPlane.InstanceLoop;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using InstanceState = McpTasks.Durable.ControlPlane.Heartbeat.InstanceState;

namespace McpTasks.Durable.ControlPlane.Broker;

/// <summary>
/// The instance loop of broker mode, on its own thread. It polls once at start, after a new
/// registration and after a broker outage; otherwise it acts on the signals sent to this instance and
/// pulls wake-ups only while it has a free slot. The admission statistics are refreshed only when a
/// reader finds them stale.
/// </summary>
/// <remarks>CTL-001, CTL-052, CTL-053, CTL-054, CTL-055, CTL-068</remarks>
internal sealed partial class BrokerCoordinator : IWorkCoordinator
{
    private static readonly TimeSpan ReceiveWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan OutageLimit = TimeSpan.FromSeconds(30);

    private readonly IMcpTaskSignalBroker _broker;
    private readonly InstanceSteps _steps;
    private readonly ITaskExecutor _executor;
    private readonly ICancellationRegistry _registry;
    private readonly ISlotAccounting _slots;
    private readonly ITaskToolCatalog _tools;
    private readonly InstanceState _state;
    private readonly AdmissionStatistics _statistics;
    private readonly TimeProvider _timeProvider;
    private readonly DurableTasksOptions _options;
    private readonly ILogger<BrokerCoordinator> _logger;
    private readonly ControlThread _thread;

    // Answers Execution did not take yet, because the task waits for a running slot (CTL-053).
    private readonly ConcurrentDictionary<(Guid TaskId, Guid RequestId), byte> _pendingAnswers = new();

    // The wait for a wake-up under way, ended early when statistics are asked for (CTL-068).
    private readonly object _receiveGate = new();
    private CancellationTokenSource? _receiving;

    // Used only by the coordinator's thread.
    private IAsyncDisposable? _subscription;
    private Guid _subscribedFor;
    private bool _synced;
    private bool _lastClaimFoundWork;
    private long? _brokerFailingSince;

    public BrokerCoordinator(
        IMcpTaskSignalBroker broker,
        InstanceSteps steps,
        ITaskExecutor executor,
        ICancellationRegistry registry,
        ISlotAccounting slots,
        ITaskToolCatalog tools,
        InstanceState state,
        AdmissionStatistics statistics,
        TimeProvider timeProvider,
        IOptions<DurableTasksOptions> options,
        ILogger<BrokerCoordinator> logger)
    {
        _broker = broker;
        _steps = steps;
        _executor = executor;
        _registry = registry;
        _slots = slots;
        _tools = tools;
        _state = state;
        _statistics = statistics;
        _timeProvider = timeProvider;
        _options = options.Value;
        _logger = logger;
        _thread = new ControlThread("mcptasks-broker-coordinator", timeProvider);
        statistics.RefreshOnDemand(RequestStatistics);

        // Not ready after a registration until its subscribe succeeded (CTL-070).
        state.RequireSubscription();
    }

    public void Start() => _thread.Start(Run);

    public Task StopAsync() => _thread.StopAsync();

    public void Dispose() => _thread.Dispose();

    private void Run(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var started = _timeProvider.GetTimestamp();
            var waited = false;
            try
            {
                // Blocks this thread, which is the coordinator's own, until the step is done.
                waited = IterateAsync(stop).GetAwaiter().GetResult();
            }
#pragma warning disable CA1031 // The loop must survive any failure; the next iteration tries again.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                if (!stop.IsCancellationRequested)
                {
                    LogIterationFailed(exception);
                }
            }

            if (!waited)
            {
                _thread.WaitUntil(ControlThread.After(
                    _timeProvider, started, ControlThread.Jittered(_options.InstanceLoopInterval)));
            }
        }

        Unsubscribe();
    }

    // True when the iteration has already waited for a wake-up, so the next one follows at once.
    private async Task<bool> IterateAsync(CancellationToken stop)
    {
        await RefreshStatisticsIfAskedAsync(stop).ConfigureAwait(false);

        var instanceId = _state.InstanceId;
        if (!_state.IsActive)
        {
            return false;
        }

        // Subscribed before the poll, so no signal falls between the two (CTL-053).
        if (_subscribedFor != instanceId && !await SubscribeAsync(instanceId, stop).ConfigureAwait(false))
        {
            return false;
        }

        if (!_synced)
        {
            await SyncAsync(instanceId, stop).ConfigureAwait(false);
        }

        // Before any claim, so answered tasks take free slots first (CTL-022).
        HandOverPendingAnswers(instanceId);

        // An answer still waits for a slot that is free, and none held here took it: one given on this
        // instance, of which no signal tells. The poll hands it over again (CTL-053, EXE-021).
        if (_slots.AnswersWaitingForSlot > 0 && _slots.FreeRunningSlots > 0)
        {
            await SyncAsync(instanceId, stop).ConfigureAwait(false);
            HandOverPendingAnswers(instanceId);
        }

        if (_tools.ToolNames.Count == 0 || !_steps.MayClaim(instanceId, out _))
        {
            return false;
        }

        // Claims without a wake-up: again while the last one found work, which also covers a freed
        // slot after a full claim. Not while the broker is reported unreachable (CTL-054, CTL-055).
        if (!_state.IsBrokerUnreachable && _lastClaimFoundWork)
        {
            await ClaimAsync(instanceId, stop).ConfigureAwait(false);
            return false;
        }

        McpTaskWork? work;
        var receiving = CancellationTokenSource.CreateLinkedTokenSource(stop);
        lock (_receiveGate)
        {
            _receiving = receiving;
        }

        try
        {
            // Asked for before the wait began: the refresh comes first (CTL-068).
            if (_statistics.IsRequested)
            {
                return false;
            }

            work = await _broker.ReceiveWorkAsync(ReceiveWait, receiving.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested && receiving.IsCancellationRequested)
        {
            // Ended early for a statistics refresh: neither a broker failure nor a success.
            return false;
        }
        catch (Exception exception) when (!stop.IsCancellationRequested)
        {
            BrokerFailed(exception);
            return false;
        }
        finally
        {
            lock (_receiveGate)
            {
                _receiving = null;
            }

            receiving.Dispose();
        }

        if (BrokerSucceeded())
        {
            await SyncAsync(instanceId, stop).ConfigureAwait(false);
            HandOverPendingAnswers(instanceId);
        }

        if (work is not null)
        {
            await ClaimAsync(instanceId, stop).ConfigureAwait(false);
        }

        return true;
    }

    // From a reader's thread; never blocks: ends the wait for a wake-up and wakes this thread (CTL-068).
    private void RequestStatistics()
    {
        lock (_receiveGate)
        {
            _ = _receiving?.CancelAsync();
        }

        _thread.Wake();
    }

    // Only when a reader found them stale; no periodic refresh in broker mode (CTL-068).
    private async Task RefreshStatisticsIfAskedAsync(CancellationToken stop)
    {
        if (!_statistics.TakeRequest() || !_statistics.IsStale)
        {
            return;
        }

        try
        {
            await _steps.RefreshStatisticsAsync(stop).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A failed refresh keeps the last statistics; the next one tries again.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            if (!stop.IsCancellationRequested)
            {
                LogIterationFailed(exception);
            }
        }
    }

    private async Task<bool> SubscribeAsync(Guid instanceId, CancellationToken stop)
    {
        Unsubscribe();
        _pendingAnswers.Clear();
        try
        {
            _subscription = await _broker
                .SubscribeAsync(instanceId, (signal, _) => OnSignal(instanceId, signal), stop)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (!stop.IsCancellationRequested)
        {
            BrokerFailed(exception);
            return false;
        }

        _subscribedFor = instanceId;
        _synced = false;
        BrokerSucceeded();
        _state.MarkSubscribed(instanceId);
        return true;
    }

    private void Unsubscribe()
    {
        if (_subscription is not { } subscription)
        {
            return;
        }

        _subscription = null;
        _subscribedFor = Guid.Empty;
        try
        {
            subscription.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
#pragma warning disable CA1031 // A subscription that cannot be closed ends with the process or the lease.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogIterationFailed(exception);
        }
    }

    // The poll statement once, acted on as the polling loop does (CTL-053).
    private async Task SyncAsync(Guid instanceId, CancellationToken stop)
    {
        var connection = await _steps.ConnectAsync(stop).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var polled = await _steps.PollAsync(connection, instanceId, stop).ConfigureAwait(false);
            foreach (var answer in polled.NotTaken)
            {
                _pendingAnswers.TryAdd(answer, 0);
            }
        }

        _synced = true;
    }

    // On a broker thread; never blocks and does no I/O (CTL-053).
    private Task OnSignal(Guid instanceId, McpTaskSignal signal)
    {
        switch (signal.Kind)
        {
            case McpTaskSignalKind.Cancelled:
            case McpTaskSignalKind.Ended:
                if (_state.IsCurrent(instanceId))
                {
                    _registry.Cancel(signal.TaskId);
                }

                break;
            case McpTaskSignalKind.Answered when signal.RequestId is { } requestId:
                if (_state.IsCurrent(instanceId) && !_executor.TryDeliverAnswer(signal.TaskId, requestId))
                {
                    _pendingAnswers.TryAdd((signal.TaskId, requestId), 0);
                    _thread.Wake();
                }

                break;
        }

        return Task.CompletedTask;
    }

    // Hands answers to Execution again while a task waits for a slot; forgets those whose task no
    // longer runs here (CTL-053).
    private void HandOverPendingAnswers(Guid instanceId)
    {
        if (_pendingAnswers.IsEmpty)
        {
            return;
        }

        var local = _registry.Snapshot().Select(entry => entry.TaskId).ToHashSet();
        foreach (var answer in _pendingAnswers.Keys)
        {
            if (!local.Contains(answer.TaskId))
            {
                _pendingAnswers.TryRemove(answer, out _);
            }
            else if (_slots.AnswersWaitingForSlot > 0
                && _slots.FreeRunningSlots > 0
                && _state.IsCurrent(instanceId)
                && _executor.TryDeliverAnswer(answer.TaskId, answer.RequestId))
            {
                _pendingAnswers.TryRemove(answer, out _);
            }
        }
    }

    private async Task ClaimAsync(Guid instanceId, CancellationToken stop)
    {
        var tools = _tools.ToolNames;
        if (tools.Count == 0 || !_steps.MayClaim(instanceId, out var freeSlots))
        {
            return;
        }

        _lastClaimFoundWork = false;
        var connection = await _steps.ConnectAsync(stop).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var claimed = await _steps
                .ClaimAsync(connection, instanceId, tools, freeSlots, stop)
                .ConfigureAwait(false);
            _lastClaimFoundWork = claimed > 0;
        }
    }

    // Reported unreachable once the failures have lasted the outage limit (CTL-055).
    private void BrokerFailed(Exception exception)
    {
        var now = _timeProvider.GetTimestamp();
        if (_brokerFailingSince is not { } since)
        {
            _brokerFailingSince = now;
            LogBrokerFailed(exception);
            return;
        }

        if (!_state.IsBrokerUnreachable && _timeProvider.GetElapsedTime(since, now) >= OutageLimit)
        {
            _state.SetBrokerUnreachable(since);
            LogBrokerUnreachable(exception);
        }
    }

    // True when the broker answered after a failure: the caller polls once (CTL-053, CTL-055).
    private bool BrokerSucceeded()
    {
        if (_brokerFailingSince is null)
        {
            return false;
        }

        _brokerFailingSince = null;
        _state.SetBrokerUnreachable(null);
        LogBrokerBack();
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A broker coordinator step failed.")]
    private partial void LogIterationFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The signal broker failed.")]
    private partial void LogBrokerFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The signal broker has been unreachable for 30 s: the instance claims nothing and reports not ready.")]
    private partial void LogBrokerUnreachable(Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "The signal broker is reachable again.")]
    private partial void LogBrokerBack();
}
