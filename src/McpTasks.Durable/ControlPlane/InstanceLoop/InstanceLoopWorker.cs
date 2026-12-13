using System.Data.Common;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.ControlPlane.Heartbeat;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using InstanceState = McpTasks.Durable.ControlPlane.Heartbeat.InstanceState;

namespace McpTasks.Durable.ControlPlane.InstanceLoop;

/// <summary>
/// The instance loop of polling mode, on its own thread: poll, reconcile, hand over answers and
/// abandoned tasks, claim, and refresh the admission statistics. It opens an instance-loop connection
/// for each step and gives it back, as that plane may hold only one. While the instance is idle the
/// interval between ticks doubles, up to 5 s.
/// </summary>
/// <remarks>CTL-001, CTL-020, CTL-021, CTL-022, CTL-023, CTL-024, CTL-025, CTL-028, CTL-029, CTL-050, CTL-052, CTL-069</remarks>
internal sealed partial class InstanceLoopWorker : IWorkCoordinator
{
    // The longest interval of the idle back-off (CTL-069).
    private static readonly TimeSpan IdleIntervalLimit = TimeSpan.FromSeconds(5);

    private readonly InstanceSteps _steps;
    private readonly ITaskToolCatalog _tools;
    private readonly ISlotAccounting _slots;
    private readonly WorkNudge _nudge;
    private readonly InstanceState _state;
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
    private bool _idle;
    private TimeSpan _interval;

    // Written by the loop's thread, read by a nudging thread.
    private volatile bool _backedOff;

    public InstanceLoopWorker(
        InstanceSteps steps,
        ITaskToolCatalog tools,
        ISlotAccounting slots,
        WorkNudge nudge,
        InstanceState state,
        IMcpTasksMetrics metrics,
        TimeProvider timeProvider,
        IOptions<DurableTasksOptions> options,
        ILogger<InstanceLoopWorker> logger)
    {
        _steps = steps;
        _tools = tools;
        _slots = slots;
        _nudge = nudge;
        _state = state;
        _metrics = metrics;
        _timeProvider = timeProvider;
        _options = options.Value;
        _logger = logger;
        _interval = _options.InstanceLoopInterval;
        _thread = new ControlThread("mcptasks-instance-loop", timeProvider);
    }

    public void Start()
    {
        // Only a backed-off loop is woken, so enqueues do not add ticks to a busy one (CTL-069).
        _nudge.Attach(() =>
        {
            if (_backedOff)
            {
                _thread.Wake();
            }
        });
        _thread.Start(Run);
    }

    public Task StopAsync() => _thread.StopAsync();

    public void Dispose() => _thread.Dispose();

    private void Run(CancellationToken stop)
    {
        var nextTick = _timeProvider.GetTimestamp();
        while (!stop.IsCancellationRequested)
        {
            // A nudge ends a backed-off wait with a tick at once (CTL-069).
            var now = _timeProvider.GetTimestamp();
            if (now >= nextTick || (_backedOff && _nudge.IsPending))
            {
                _tickStarted = now;

                // Blocks this thread, which is the loop's own, until the tick is done.
                _idle = false;
                RunStep(WorkAsync, stop);
                _metrics.LoopCompleted(_timeProvider.GetElapsedTime(_tickStarted));
                BackOff();
                nextTick = NextTick();
            }

            // On its own fixed interval, not on the ticks the back-off stretches (CTL-028, CTL-069).
            now = _timeProvider.GetTimestamp();
            if (_lastRefresh is not { } last
                || _timeProvider.GetElapsedTime(last, now) >= _options.AdmissionStatisticsInterval)
            {
                _lastRefresh = now;
                RunStep(_steps.RefreshStatisticsAsync, stop);
            }

            var refreshDue = ControlThread.After(
                _timeProvider, _lastRefresh ?? now, _options.AdmissionStatisticsInterval);
            _thread.WaitUntil(Math.Min(nextTick, refreshDue));
        }
    }

    // Doubles the interval after an idle tick, up to the limit; any work, any owned task or a task
    // enqueued here sets it back (CTL-069).
    private void BackOff()
    {
        var baseInterval = _options.InstanceLoopInterval;
        if (_nudge.Take() || !_idle)
        {
            _interval = baseInterval;
            _backedOff = false;
            return;
        }

        var limit = baseInterval > IdleIntervalLimit ? baseInterval : IdleIntervalLimit;
        _interval = _interval * 2 > limit ? limit : _interval * 2;
        _backedOff = _interval > baseInterval;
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
        var interval = _interval;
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

        var connection = await _steps.ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var polled = await _steps.PollAsync(connection, instanceId, cancellationToken).ConfigureAwait(false);
            var claimed = await ClaimAsync(connection, instanceId, cancellationToken).ConfigureAwait(false);

            // Idle: nothing owned, nothing running or waiting here, and the claim found nothing.
            _idle = polled.OwnedTasks == 0
                && claimed == 0
                && _slots.RunningCount == 0
                && _slots.WaitingCount == 0;
        }
    }

    // The number of tasks claimed; 0 also when no claim ran.
    private async Task<int> ClaimAsync(DbConnection connection, Guid instanceId, CancellationToken cancellationToken)
    {
        if (!_steps.MayClaim(instanceId, out var freeSlots))
        {
            return 0;
        }

        if (!_lastClaimFoundWork
            && _lastClaim is { } last
            && _timeProvider.GetElapsedTime(last, _tickStarted) < _options.IdleClaimInterval)
        {
            return 0;
        }

        var tools = _tools.ToolNames;
        if (tools.Count == 0)
        {
            return 0;
        }

        _lastClaim = _tickStarted;
        _lastClaimFoundWork = false;
        var claimed = await _steps
            .ClaimAsync(connection, instanceId, tools, freeSlots, cancellationToken)
            .ConfigureAwait(false);
        _lastClaimFoundWork = claimed > 0;
        return claimed;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "An instance loop tick failed.")]
    private partial void LogTickFailed(Exception exception);
}
