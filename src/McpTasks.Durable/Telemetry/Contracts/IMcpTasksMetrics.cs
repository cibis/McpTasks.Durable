using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Telemetry.Contracts;

/// <summary>
/// The only way other modules record metrics. <c>Observe…</c> methods supply the source of a gauge:
/// the callback runs during metric collection, so it must return a value already in memory and never
/// block or do I/O. A gauge reports nothing until a source is set, or while its source returns null.
/// A later call replaces the source.
/// </summary>
/// <remarks>TEL-001, TEL-002</remarks>
internal interface IMcpTasksMetrics
{
    /// <summary>Records <c>mcptasks.queue.wait</c>.</summary>
    /// <remarks>TEL-002</remarks>
    public void QueueWait(TimeSpan duration);

    /// <summary>Counts one <c>mcptasks.calls.rejected</c>.</summary>
    /// <remarks>TEL-003</remarks>
    public void CallRejected(CallRejectionReason reason);

    /// <summary>
    /// Counts one <c>mcptasks.tasks.terminal</c>. A failed task needs a reason; for completed and
    /// cancelled tasks <paramref name="reason"/> is ignored and the attribute repeats the status.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A failed task with <see cref="TaskTerminalReason.None"/>, or an undefined value.
    /// </exception>
    /// <remarks>TEL-004</remarks>
    public void TaskTerminal(TaskTerminalStatus status, TaskTerminalReason reason);

    /// <summary>Counts one <c>mcptasks.instance.restarts</c>.</summary>
    /// <param name="cause">A constant of <see cref="McpTasksTelemetry.RestartCauses"/>.</param>
    /// <remarks>TEL-002, TEL-012</remarks>
    public void InstanceRestarted(string cause);

    /// <summary>Records <c>mcptasks.heartbeat.duration</c> and <c>mcptasks.heartbeat.lateness</c>.</summary>
    /// <remarks>TEL-002</remarks>
    public void HeartbeatCompleted(TimeSpan duration, TimeSpan lateness);

    /// <summary>Counts one <c>mcptasks.heartbeat.failures</c>.</summary>
    /// <remarks>TEL-002</remarks>
    public void HeartbeatFailed();

    /// <summary>Counts one <c>mcptasks.fence.events</c>.</summary>
    /// <remarks>TEL-005</remarks>
    public void FenceEvent(FenceReason reason);

    /// <summary>Adds to <c>mcptasks.reaper.instances_reaped</c>.</summary>
    /// <remarks>TEL-002</remarks>
    public void InstancesReaped(long count);

    /// <summary>Records <c>mcptasks.pool.wait</c>.</summary>
    /// <remarks>TEL-006</remarks>
    public void PoolWait(McpTasksPool pool, TimeSpan duration);

    /// <summary>Records <c>mcptasks.loop.duration</c>.</summary>
    /// <remarks>TEL-002</remarks>
    public void LoopCompleted(TimeSpan duration);

    /// <summary>Counts one <c>mcptasks.cache.hits</c>.</summary>
    /// <remarks>TEL-002</remarks>
    public void CacheHit();

    /// <summary>Counts one <c>mcptasks.cache.misses</c>.</summary>
    /// <remarks>TEL-002</remarks>
    public void CacheMiss();

    /// <summary>Sets the source of <c>mcptasks.tasks.active</c>.</summary>
    /// <remarks>TEL-002</remarks>
    public void ObserveActiveTasks(Func<ActiveTaskCounts?> source);

    /// <summary>
    /// Sets the source of <c>mcptasks.queue.depth</c> and <c>mcptasks.queue.oldest_age</c>. An empty
    /// queue has age zero.
    /// </summary>
    /// <remarks>TEL-002</remarks>
    public void ObserveQueue(Func<QueueStatistics?> source);

    /// <summary>Sets the source of <c>mcptasks.admission.estimated_wait</c>.</summary>
    /// <remarks>TEL-002</remarks>
    public void ObserveEstimatedWait(Func<TimeSpan?> source);

    /// <summary>Sets the source of <c>mcptasks.answers.waiting_for_slot</c>.</summary>
    /// <remarks>TEL-002</remarks>
    public void ObserveAnswersWaitingForSlot(Func<int?> source);

    /// <summary>
    /// Sets the source of <c>mcptasks.db.cleanup_debt</c> and <c>mcptasks.db.oldest_xact_age</c>. No
    /// open transaction means age zero. Telemetry supplies this source itself (TEL-011); no other
    /// module calls it.
    /// </summary>
    /// <param name="provider"><see cref="ITaskStorageProvider.Name"/>.</param>
    /// <param name="source">The diagnostics last read from the provider.</param>
    /// <remarks>TEL-002, TEL-007</remarks>
    public void ObserveStorageDiagnostics(string provider, Func<StorageDiagnostics?> source);

    /// <summary>Sets the source of <c>mcptasks.cleaner.backlog</c>.</summary>
    /// <remarks>TEL-002</remarks>
    public void ObserveCleanerBacklog(Func<long?> source);
}
