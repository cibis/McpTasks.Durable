using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;

namespace McpTasks.Durable.Tests.Fakes;

/// <summary>
/// Records fence events, queue waits, ended tasks, restarts, refused calls, pool waits and cache hits
/// and misses, and keeps the gauge sources tests ask for; ignores every other measurement.
/// </summary>
internal sealed class FakeMetrics(CallLog log) : IMcpTasksMetrics
{
    private readonly Lock _gate = new();
    private readonly List<Func<long?>> _backlogSources = [];

    public IReadOnlyList<FenceReason> FenceEvents =>
        [.. log.Of(Calls.FenceEvent).Select(c => c.Argument<FenceReason>(0))];

    public void FenceEvent(FenceReason reason) => log.Record(Calls.FenceEvent, reason);

    public IReadOnlyList<TimeSpan> QueueWaits =>
        [.. log.Of(Calls.QueueWait).Select(c => c.Argument<TimeSpan>(0))];

    public void QueueWait(TimeSpan duration) => log.Record(Calls.QueueWait, duration);

    public IReadOnlyList<(TaskTerminalStatus Status, TaskTerminalReason Reason)> Terminals =>
        [
            .. log.Of(Calls.TaskTerminal)
                .Select(c => (c.Argument<TaskTerminalStatus>(0), c.Argument<TaskTerminalReason>(1))),
        ];

    /// <summary>The causes of the counted instance restarts, in order.</summary>
    public IReadOnlyList<string> Restarts =>
        [.. log.Of(Calls.InstanceRestarted).Select(c => c.Argument<string>(0))];

    /// <summary>Every source ever set for the cleaner backlog gauge.</summary>
    public IReadOnlyList<Func<long?>> CleanerBacklogSources
    {
        get
        {
            lock (_gate)
            {
                return [.. _backlogSources];
            }
        }
    }

    public IReadOnlyList<CallRejectionReason> Rejections =>
        [.. log.Of(Calls.CallRejected).Select(c => c.Argument<CallRejectionReason>(0))];

    /// <summary>The source of the estimated wait gauge, once one is set.</summary>
    public Func<TimeSpan?>? EstimatedWaitSource { get; private set; }

    public void CallRejected(CallRejectionReason reason) => log.Record(Calls.CallRejected, reason);

    public void TaskTerminal(TaskTerminalStatus status, TaskTerminalReason reason) =>
        log.Record(Calls.TaskTerminal, status, reason);

    public void InstanceRestarted(string cause) => log.Record(Calls.InstanceRestarted, cause);

    public void HeartbeatCompleted(TimeSpan duration, TimeSpan lateness)
    {
    }

    public void HeartbeatFailed()
    {
    }

    public void InstancesReaped(long count)
    {
    }

    public void PoolWait(McpTasksPool pool, TimeSpan duration) => log.Record(Calls.PoolWait, pool, duration);

    public void LoopCompleted(TimeSpan duration)
    {
    }

    public void CacheHit() => log.Record(Calls.CacheHit);

    public void CacheMiss() => log.Record(Calls.CacheMiss);

    public void ObserveActiveTasks(Func<ActiveTaskCounts?> source)
    {
    }

    public void ObserveQueue(Func<QueueStatistics?> source)
    {
    }

    public void ObserveEstimatedWait(Func<TimeSpan?> source) => EstimatedWaitSource = source;

    public void ObserveAnswersWaitingForSlot(Func<int?> source)
    {
    }

    public void ObserveStorageDiagnostics(string provider, Func<StorageDiagnostics?> source)
    {
    }

    public void ObserveCleanerBacklog(Func<long?> source)
    {
        lock (_gate)
        {
            _backlogSources.Add(source);
        }
    }
}
