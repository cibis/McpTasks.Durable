namespace McpTasks.Durable.Telemetry.Contracts;

/// <summary>
/// The names that users and their queries and alerts depend on. Renaming one is a breaking change.
/// </summary>
/// <remarks>TEL-001, TEL-002</remarks>
internal static class McpTasksTelemetry
{
    /// <summary>The name of the one <c>Meter</c>.</summary>
    /// <remarks>TEL-001</remarks>
    public const string MeterName = "McpTasks";

    /// <summary>The name of the one <c>ActivitySource</c>.</summary>
    /// <remarks>TEL-001</remarks>
    public const string ActivitySourceName = "McpTasks";

    /// <summary>The unit of every duration instrument: seconds.</summary>
    /// <remarks>TEL-002</remarks>
    public const string DurationUnit = "s";

    /// <summary>The instrument names of architecture §12.</summary>
    /// <remarks>TEL-002</remarks>
    public static class Instruments
    {
        /// <summary>Gauge: running and held-waiting tasks per instance.</summary>
        /// <remarks>TEL-002</remarks>
        public const string TasksActive = "mcptasks.tasks.active";

        /// <summary>Gauge: queued tasks.</summary>
        /// <remarks>TEL-002</remarks>
        public const string QueueDepth = "mcptasks.queue.depth";

        /// <summary>Gauge: age of the oldest queued task.</summary>
        /// <remarks>TEL-002</remarks>
        public const string QueueOldestAge = "mcptasks.queue.oldest_age";

        /// <summary>Histogram: time from <c>tools/call</c> to claim.</summary>
        /// <remarks>TEL-002</remarks>
        public const string QueueWait = "mcptasks.queue.wait";

        /// <summary>Gauge: the estimated wait admission decides from.</summary>
        /// <remarks>TEL-002</remarks>
        public const string AdmissionEstimatedWait = "mcptasks.admission.estimated_wait";

        /// <summary>Counter: refused calls.</summary>
        /// <remarks>TEL-002, TEL-003</remarks>
        public const string CallsRejected = "mcptasks.calls.rejected";

        /// <summary>Counter: ended tasks.</summary>
        /// <remarks>TEL-002, TEL-004</remarks>
        public const string TasksTerminal = "mcptasks.tasks.terminal";

        /// <summary>Counter: instance restarts.</summary>
        /// <remarks>TEL-002, TEL-012</remarks>
        public const string InstanceRestarts = "mcptasks.instance.restarts";

        /// <summary>Histogram: duration of a heartbeat.</summary>
        /// <remarks>TEL-002</remarks>
        public const string HeartbeatDuration = "mcptasks.heartbeat.duration";

        /// <summary>Counter: failed heartbeats.</summary>
        /// <remarks>TEL-002</remarks>
        public const string HeartbeatFailures = "mcptasks.heartbeat.failures";

        /// <summary>Histogram: how late the heartbeat thread woke.</summary>
        /// <remarks>TEL-002</remarks>
        public const string HeartbeatLateness = "mcptasks.heartbeat.lateness";

        /// <summary>Counter: fence events.</summary>
        /// <remarks>TEL-002, TEL-005</remarks>
        public const string FenceEvents = "mcptasks.fence.events";

        /// <summary>Counter: instances marked dead by the reaper.</summary>
        /// <remarks>TEL-002</remarks>
        public const string ReaperInstancesReaped = "mcptasks.reaper.instances_reaped";

        /// <summary>Histogram: wait for a pooled connection.</summary>
        /// <remarks>TEL-002, TEL-006</remarks>
        public const string PoolWait = "mcptasks.pool.wait";

        /// <summary>Histogram: duration of an instance-loop tick.</summary>
        /// <remarks>TEL-002</remarks>
        public const string LoopDuration = "mcptasks.loop.duration";

        /// <summary>Gauge: answers held back by full instances.</summary>
        /// <remarks>TEL-002</remarks>
        public const string AnswersWaitingForSlot = "mcptasks.answers.waiting_for_slot";

        /// <summary>Gauge: dead row versions or version store size.</summary>
        /// <remarks>TEL-002</remarks>
        public const string DbCleanupDebt = "mcptasks.db.cleanup_debt";

        /// <summary>Gauge: age of the oldest open transaction.</summary>
        /// <remarks>TEL-002</remarks>
        public const string DbOldestTransactionAge = "mcptasks.db.oldest_xact_age";

        /// <summary>Gauge: finished rows past <c>delete_after</c>.</summary>
        /// <remarks>TEL-002</remarks>
        public const string CleanerBacklog = "mcptasks.cleaner.backlog";

        /// <summary>Counter: finished-task cache hits.</summary>
        /// <remarks>TEL-002</remarks>
        public const string CacheHits = "mcptasks.cache.hits";

        /// <summary>Counter: finished-task cache misses.</summary>
        /// <remarks>TEL-002</remarks>
        public const string CacheMisses = "mcptasks.cache.misses";
    }

    /// <summary>The attribute keys.</summary>
    /// <remarks>TEL-002</remarks>
    public static class Attributes
    {
        /// <summary>The instance ID.</summary>
        /// <remarks>TEL-002</remarks>
        public const string Instance = "instance";

        /// <summary>The slot state of an active task; see <see cref="States"/>.</summary>
        /// <remarks>TEL-002</remarks>
        public const string State = "state";

        /// <summary>How a task ended.</summary>
        /// <remarks>TEL-004</remarks>
        public const string Status = "status";

        /// <summary>Why a call was refused, a task ended or an instance fenced.</summary>
        /// <remarks>TEL-003, TEL-004, TEL-005</remarks>
        public const string Reason = "reason";

        /// <summary>Why an instance restarted; see <see cref="RestartCauses"/>.</summary>
        /// <remarks>TEL-002, TEL-012</remarks>
        public const string Cause = "cause";

        /// <summary>The connection pool; see <see cref="Pools"/>.</summary>
        /// <remarks>TEL-006</remarks>
        public const string Pool = "pool";

        /// <summary>The database provider name.</summary>
        /// <remarks>TEL-002, TEL-007</remarks>
        public const string Provider = "provider";
    }

    /// <summary>The span names.</summary>
    /// <remarks>TEL-013</remarks>
    public static class Spans
    {
        /// <summary>The accepted <c>tools/call</c>.</summary>
        public const string Call = "mcptasks.call";

        /// <summary><c>tasks/get</c>.</summary>
        public const string Get = "mcptasks.get";

        /// <summary><c>tasks/update</c>.</summary>
        public const string Update = "mcptasks.update";

        /// <summary><c>tasks/cancel</c>.</summary>
        public const string Cancel = "mcptasks.cancel";

        /// <summary>A claim.</summary>
        public const string Claim = "mcptasks.claim";

        /// <summary>The execution of a task.</summary>
        public const string Execute = "mcptasks.execute";

        /// <summary>The final move.</summary>
        public const string Move = "mcptasks.move";

        /// <summary>Sending a signal.</summary>
        public const string SignalSend = "mcptasks.signal.send";

        /// <summary>Receiving a signal.</summary>
        public const string SignalReceive = "mcptasks.signal.receive";
    }

    /// <summary>The span attribute keys. Distinct from the metric attributes (TEL-002).</summary>
    /// <remarks>TEL-013</remarks>
    public static class SpanAttributes
    {
        /// <summary>The task ID; ties the spans of different instances together.</summary>
        public const string TaskId = "mcptasks.task.id";

        /// <summary>The tool name.</summary>
        public const string ToolName = "mcptasks.tool.name";

        /// <summary>The terminal status of the task.</summary>
        public const string Status = "mcptasks.task.status";

        /// <summary>The terminal reason, or the rejection reason.</summary>
        public const string Reason = "mcptasks.task.reason";

        /// <summary>The instance ID.</summary>
        public const string InstanceId = "mcptasks.instance.id";

        /// <summary>See <see cref="Outcomes"/>.</summary>
        public const string Outcome = "mcptasks.outcome";
    }

    /// <summary>The values of <c>mcptasks.outcome</c>.</summary>
    /// <remarks>TEL-016</remarks>
    public static class Outcomes
    {
        /// <summary>The operation did what was asked.</summary>
        public const string Ok = "ok";

        /// <summary>Refused at the edge (admission, rate limit, shedding, fenced); the reason is a <see cref="RejectionReasons"/> value.</summary>
        public const string Rejected = "rejected";

        /// <summary>The task does not exist (or is not the caller's).</summary>
        public const string NotFound = "not_found";

        /// <summary>The operation had no effect because the task state or ownership had changed (lost move, claim of nothing, task already terminal).</summary>
        public const string NoEffect = "no_effect";

        /// <summary>An infrastructure failure (database, broker).</summary>
        public const string Error = "error";
    }

    /// <summary>The values of <c>state</c> on <c>mcptasks.tasks.active</c>.</summary>
    /// <remarks>TEL-002</remarks>
    public static class States
    {
        /// <summary>The task holds a running slot.</summary>
        /// <remarks>TEL-002</remarks>
        public const string Running = "running";

        /// <summary>The task is held while it waits for input.</summary>
        /// <remarks>TEL-002</remarks>
        public const string Waiting = "waiting";
    }

    /// <summary>The values of <c>reason</c> on <c>mcptasks.calls.rejected</c>.</summary>
    /// <remarks>TEL-003</remarks>
    public static class RejectionReasons
    {
        /// <summary>The owner has too many queued tasks.</summary>
        /// <remarks>TEL-003</remarks>
        public const string OwnerQueueFull = "owner_queue_full";

        /// <summary>The estimated wait is too long.</summary>
        /// <remarks>TEL-003</remarks>
        public const string QueueWait = "queue_wait";

        /// <summary>The fleet queue is full.</summary>
        /// <remarks>TEL-003</remarks>
        public const string QueueFull = "queue_full";

        /// <summary>The caller exceeded the rate limit.</summary>
        /// <remarks>TEL-003</remarks>
        public const string RateLimited = "rate_limited";

        /// <summary>The request was shed under load.</summary>
        /// <remarks>TEL-003</remarks>
        public const string Shed = "shed";

        /// <summary>The instance is fenced.</summary>
        /// <remarks>TEL-003</remarks>
        public const string Fenced = "fenced";
    }

    /// <summary>The values of <c>reason</c> on <c>mcptasks.fence.events</c>.</summary>
    /// <remarks>TEL-005</remarks>
    public static class FenceReasons
    {
        /// <summary>No heartbeat succeeded for <c>SelfFenceAfter</c>.</summary>
        /// <remarks>TEL-005</remarks>
        public const string Watchdog = "watchdog";

        /// <summary>The heartbeat updated zero rows.</summary>
        /// <remarks>TEL-005</remarks>
        public const string Reaped = "reaped";
    }

    /// <summary>The values of <c>cause</c> on <c>mcptasks.instance.restarts</c>.</summary>
    /// <remarks>TEL-012</remarks>
    public static class RestartCauses
    {
        /// <summary>The drain began: the process is stopping.</summary>
        /// <remarks>TEL-012</remarks>
        public const string Drain = "drain";

        /// <summary>The same process registered again after a fence.</summary>
        /// <remarks>TEL-012</remarks>
        public const string Fence = "fence";
    }

    /// <summary>The values of <c>pool</c> on <c>mcptasks.pool.wait</c>.</summary>
    /// <remarks>TEL-006</remarks>
    public static class Pools
    {
        /// <summary>The data-plane pool.</summary>
        /// <remarks>TEL-006</remarks>
        public const string Main = "main";

        /// <summary>The control-plane connections.</summary>
        /// <remarks>TEL-006</remarks>
        public const string Control = "control";
    }
}
