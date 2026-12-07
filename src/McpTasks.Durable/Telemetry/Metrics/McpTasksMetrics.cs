using System.Diagnostics.Metrics;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.Options;
using Instruments =McpTasks.Durable.Telemetry.Contracts.McpTasksTelemetry.Instruments;
using Keys = McpTasks.Durable.Telemetry.Contracts.McpTasksTelemetry.Attributes;

namespace McpTasks.Durable.Telemetry.Metrics;

/// <summary>
/// Creates every instrument from one <see cref="Meter"/>. Register as a singleton; the
/// <see cref="IMeterFactory"/> owns and disposes the meter.
/// </summary>
/// <remarks>TEL-001, TEL-002, TEL-008</remarks>
internal sealed class McpTasksMetrics : IMcpTasksMetrics
{
    private const string Seconds = McpTasksTelemetry.DurationUnit;

    private readonly Histogram<double> _queueWait;
    private readonly Counter<long> _callsRejected;
    private readonly Counter<long> _tasksTerminal;
    private readonly Counter<long> _instanceRestarts;
    private readonly Histogram<double> _heartbeatDuration;
    private readonly Counter<long> _heartbeatFailures;
    private readonly Histogram<double> _heartbeatLateness;
    private readonly Counter<long> _fenceEvents;
    private readonly Counter<long> _instancesReaped;
    private readonly Histogram<double> _poolWait;
    private readonly Histogram<double> _loopDuration;
    private readonly Counter<long> _cacheHits;
    private readonly Counter<long> _cacheMisses;

    private volatile Func<ActiveTaskCounts?>? _activeTasks;
    private volatile Func<QueueStatistics?>? _queue;
    private volatile Func<TimeSpan?>? _estimatedWait;
    private volatile Func<int?>? _answersWaiting;
    private volatile DiagnosticsSource? _diagnostics;
    private volatile Func<long?>? _cleanerBacklog;

    public McpTasksMetrics(IMeterFactory meterFactory, IOptions<DurableTasksOptions> options)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        ArgumentNullException.ThrowIfNull(options);
        var meter = meterFactory.Create(new MeterOptions(McpTasksTelemetry.MeterName)
        {
            Tags = InstanceLabelAttributes.From(options.Value),
        });

        _queueWait = meter.CreateHistogram<double>(Instruments.QueueWait, Seconds);
        _callsRejected = meter.CreateCounter<long>(Instruments.CallsRejected);
        _tasksTerminal = meter.CreateCounter<long>(Instruments.TasksTerminal);
        _instanceRestarts = meter.CreateCounter<long>(Instruments.InstanceRestarts);
        _heartbeatDuration = meter.CreateHistogram<double>(Instruments.HeartbeatDuration, Seconds);
        _heartbeatFailures = meter.CreateCounter<long>(Instruments.HeartbeatFailures);
        _heartbeatLateness = meter.CreateHistogram<double>(Instruments.HeartbeatLateness, Seconds);
        _fenceEvents = meter.CreateCounter<long>(Instruments.FenceEvents);
        _instancesReaped = meter.CreateCounter<long>(Instruments.ReaperInstancesReaped);
        _poolWait = meter.CreateHistogram<double>(Instruments.PoolWait, Seconds);
        _loopDuration = meter.CreateHistogram<double>(Instruments.LoopDuration, Seconds);
        _cacheHits = meter.CreateCounter<long>(Instruments.CacheHits);
        _cacheMisses = meter.CreateCounter<long>(Instruments.CacheMisses);

        meter.CreateObservableGauge(Instruments.TasksActive, MeasureActiveTasks);
        meter.CreateObservableGauge(
            Instruments.QueueDepth,
            () => Measure(_queue?.Invoke()?.Depth));
        meter.CreateObservableGauge(
            Instruments.QueueOldestAge,
            () => Measure<double>(_queue?.Invoke() is { } queue ? InSeconds(queue.OldestQueuedAge) : null),
            Seconds);
        meter.CreateObservableGauge(
            Instruments.AdmissionEstimatedWait,
            () => Measure(_estimatedWait?.Invoke()?.TotalSeconds),
            Seconds);
        meter.CreateObservableGauge(
            Instruments.AnswersWaitingForSlot,
            () => Measure<long>(_answersWaiting?.Invoke()));
        meter.CreateObservableGauge(Instruments.DbCleanupDebt, MeasureCleanupDebt);
        meter.CreateObservableGauge(Instruments.DbOldestTransactionAge, MeasureOldestTransactionAge, Seconds);
        meter.CreateObservableGauge(
            Instruments.CleanerBacklog,
            () => Measure(_cleanerBacklog?.Invoke()));
    }

    public void QueueWait(TimeSpan duration) => _queueWait.Record(duration.TotalSeconds);

    public void CallRejected(CallRejectionReason reason) =>
        _callsRejected.Add(1, Tag(Keys.Reason, Value(reason)));

    public void TaskTerminal(TaskTerminalStatus status, TaskTerminalReason reason)
    {
        var statusValue = StoredValues.From(status);
        var reasonValue = status == TaskTerminalStatus.Failed
            ? StoredValues.From(reason)
                ?? throw new ArgumentOutOfRangeException(nameof(reason), reason, "A failed task needs a reason.")
            : statusValue;

        _tasksTerminal.Add(1, Tag(Keys.Status, statusValue), Tag(Keys.Reason, reasonValue));
    }

    public void InstanceRestarted(string cause)
    {
        ArgumentException.ThrowIfNullOrEmpty(cause);
        _instanceRestarts.Add(1, Tag(Keys.Cause, cause));
    }

    public void HeartbeatCompleted(TimeSpan duration, TimeSpan lateness)
    {
        _heartbeatDuration.Record(duration.TotalSeconds);
        _heartbeatLateness.Record(lateness.TotalSeconds);
    }

    public void HeartbeatFailed() => _heartbeatFailures.Add(1);

    public void FenceEvent(FenceReason reason) => _fenceEvents.Add(1, Tag(Keys.Reason, Value(reason)));

    public void InstancesReaped(long count) => _instancesReaped.Add(count);

    public void PoolWait(McpTasksPool pool, TimeSpan duration) =>
        _poolWait.Record(duration.TotalSeconds, Tag(Keys.Pool, Value(pool)));

    public void LoopCompleted(TimeSpan duration) => _loopDuration.Record(duration.TotalSeconds);

    public void CacheHit() => _cacheHits.Add(1);

    public void CacheMiss() => _cacheMisses.Add(1);

    public void ObserveActiveTasks(Func<ActiveTaskCounts?> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _activeTasks = source;
    }

    public void ObserveQueue(Func<QueueStatistics?> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _queue = source;
    }

    public void ObserveEstimatedWait(Func<TimeSpan?> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _estimatedWait = source;
    }

    public void ObserveAnswersWaitingForSlot(Func<int?> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _answersWaiting = source;
    }

    public void ObserveStorageDiagnostics(string provider, Func<StorageDiagnostics?> source)
    {
        ArgumentException.ThrowIfNullOrEmpty(provider);
        ArgumentNullException.ThrowIfNull(source);
        _diagnostics = new DiagnosticsSource(provider, source);
    }

    public void ObserveCleanerBacklog(Func<long?> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _cleanerBacklog = source;
    }

    private IEnumerable<Measurement<long>> MeasureActiveTasks()
    {
        if (_activeTasks?.Invoke() is not { } counts)
        {
            return [];
        }

        var instance = Tag(Keys.Instance, counts.InstanceId.ToString());
        return
        [
            new(counts.Running, instance, Tag(Keys.State, McpTasksTelemetry.States.Running)),
            new(counts.Waiting, instance, Tag(Keys.State, McpTasksTelemetry.States.Waiting)),
        ];
    }

    private IEnumerable<Measurement<long>> MeasureCleanupDebt() =>
        _diagnostics is { } diagnostics && diagnostics.Read() is { } latest
            ? [new(latest.CleanupDebt, Tag(Keys.Provider, diagnostics.Provider))]
            : [];

    private IEnumerable<Measurement<double>> MeasureOldestTransactionAge() =>
        _diagnostics is { } diagnostics && diagnostics.Read() is { } latest
            ? [new(InSeconds(latest.OldestTransactionAge), Tag(Keys.Provider, diagnostics.Provider))]
            : [];

    private static IEnumerable<Measurement<T>> Measure<T>(T? value)
        where T : struct =>
        value is { } present ? [new(present)] : [];

    private static double InSeconds(TimeSpan? age) => (age ?? TimeSpan.Zero).TotalSeconds;

    private static KeyValuePair<string, object?> Tag(string key, string value) => new(key, value);

    private static string Value(CallRejectionReason reason) => reason switch
    {
        CallRejectionReason.OwnerQueueFull => McpTasksTelemetry.RejectionReasons.OwnerQueueFull,
        CallRejectionReason.QueueWait => McpTasksTelemetry.RejectionReasons.QueueWait,
        CallRejectionReason.QueueFull => McpTasksTelemetry.RejectionReasons.QueueFull,
        CallRejectionReason.RateLimited => McpTasksTelemetry.RejectionReasons.RateLimited,
        CallRejectionReason.Shed => McpTasksTelemetry.RejectionReasons.Shed,
        CallRejectionReason.Fenced => McpTasksTelemetry.RejectionReasons.Fenced,
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
    };

    private static string Value(FenceReason reason) => reason switch
    {
        FenceReason.Watchdog => McpTasksTelemetry.FenceReasons.Watchdog,
        FenceReason.Reaped => McpTasksTelemetry.FenceReasons.Reaped,
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
    };

    private static string Value(McpTasksPool pool) => pool switch
    {
        McpTasksPool.Main => McpTasksTelemetry.Pools.Main,
        McpTasksPool.Control => McpTasksTelemetry.Pools.Control,
        _ => throw new ArgumentOutOfRangeException(nameof(pool), pool, null),
    };

    private sealed record DiagnosticsSource(string Provider, Func<StorageDiagnostics?> Read);
}
