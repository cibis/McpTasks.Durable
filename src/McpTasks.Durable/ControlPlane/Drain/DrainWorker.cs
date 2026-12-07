using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.ControlPlane.Heartbeat;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using InstanceState = McpTasks.Durable.ControlPlane.Heartbeat.InstanceState;

namespace McpTasks.Durable.ControlPlane.Drain;

/// <summary>
/// The drain sequence, on its own thread: from the drain start it waits for the deadline while the
/// heartbeat and the instance loop keep running, has Execution end the remaining tasks, and then has
/// the heartbeat mark the row dead.
/// </summary>
/// <remarks>CTL-040, CTL-041, CTL-042, CTL-043, CTL-046</remarks>
internal sealed partial class DrainWorker : IDrainControl, IDisposable
{
    // The part of the safety margin the moves get; the rest is left to mark the row and exit.
    private const int MoveShare = 3;
    private const long NotStarted = long.MinValue;

    private readonly ITaskExecutor _executor;
    private readonly InstanceState _state;
    private readonly HeartbeatWorker _heartbeat;
    private readonly IMcpTasksMetrics _metrics;
    private readonly TimeProvider _timeProvider;
    private readonly DurableTasksOptions _options;
    private readonly ILogger<DrainWorker> _logger;
    private readonly ControlThread _thread;
    private readonly Lock _gate = new();
    private long _deadline = NotStarted;

    public DrainWorker(
        ITaskExecutor executor,
        InstanceState state,
        HeartbeatWorker heartbeat,
        IMcpTasksMetrics metrics,
        TimeProvider timeProvider,
        IOptions<DurableTasksOptions> options,
        ILogger<DrainWorker> logger)
    {
        _executor = executor;
        _state = state;
        _heartbeat = heartbeat;
        _metrics = metrics;
        _timeProvider = timeProvider;
        _options = options.Value;
        _logger = logger;
        _thread = new ControlThread("mcptasks-drain", timeProvider);
    }

    public long? DrainDeadline
    {
        get
        {
            var deadline = Interlocked.Read(ref _deadline);
            return deadline == NotStarted ? null : deadline;
        }
    }

    public Task Completion => _heartbeat.Retired;

    public void BeginDrain()
    {
        TimeSpan window;
        lock (_gate)
        {
            if (DrainDeadline is not null)
            {
                return;
            }

            window = TimeSpan.FromSeconds(_options.TerminationGracePeriodSeconds) - _options.DrainSafetyMargin;
            window = window > TimeSpan.Zero ? window : TimeSpan.Zero;

            // The deadline first, so whoever sees the instance draining finds it.
            Interlocked.Exchange(
                ref _deadline, ControlThread.After(_timeProvider, _timeProvider.GetTimestamp(), window));
            _state.MarkDraining();
        }

        _thread.Wake();
        _metrics.InstanceRestarted(McpTasksTelemetry.RestartCauses.Drain);
        LogDraining(window);
    }

    public void Start() => _thread.Start(Run);

    public Task StopAsync() => _thread.StopAsync();

    public void Dispose() => _thread.Dispose();

    private void Run(CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested && DrainDeadline is null)
            {
                _thread.WaitForWake();
            }

            while (!stop.IsCancellationRequested && _timeProvider.GetTimestamp() < DrainDeadline)
            {
                _thread.WaitUntil(DrainDeadline!.Value);
            }

            if (stop.IsCancellationRequested)
            {
                return;
            }

            FailRemaining(stop);
        }
#pragma warning disable CA1031 // Nothing may escape the thread, and the row is still to be marked.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogMovesFailed(exception);
        }

        if (!stop.IsCancellationRequested)
        {
            _heartbeat.Retire();
        }
    }

    // A move not done within its time is left to the reaper, which finds the row drained. The thread
    // does not wait for a cancelled move: against a silent server it returns too late.
    private void FailRemaining(CancellationToken stop)
    {
        var cancellation = new CancellationTokenSource();
        var end = ControlThread.After(
            _timeProvider, _timeProvider.GetTimestamp(), _options.DrainSafetyMargin / MoveShare);
        var moves = _executor.CancelAndFailAllAsync(TaskTerminalReason.Drained, cancellation.Token);
        _ = moves.ContinueWith(
            static (_, state) => ((ControlThread)state!).Wake(),
            _thread,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        while (!moves.IsCompleted && !stop.IsCancellationRequested && _timeProvider.GetTimestamp() < end)
        {
            _thread.WaitUntil(end);
        }

        if (moves.IsCompleted)
        {
            cancellation.Dispose();
            moves.GetAwaiter().GetResult();
            return;
        }

        LogMovesNotFinished();

        // Neither the cancellation nor the moves are waited for; a later failure is still observed.
        _ = cancellation.CancelAsync();
        _ = moves.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The instance is draining; remaining tasks are ended in {Window}.")]
    private partial void LogDraining(TimeSpan window);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Not every remaining task was moved in time; the reaper moves the rest.")]
    private partial void LogMovesNotFinished();

    [LoggerMessage(Level = LogLevel.Error, Message = "Ending the remaining tasks failed; the reaper moves them.")]
    private partial void LogMovesFailed(Exception exception);
}
