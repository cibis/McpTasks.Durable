namespace McpTasks.Durable.Hosting.Contracts;

/// <summary>The kind of an <see cref="McpTaskSignal"/>.</summary>
/// <remarks>HST-045, HST-049</remarks>
public enum McpTaskSignalKind
{
    /// <summary>The task was cancelled; the owner stops running it.</summary>
    Cancelled,

    /// <summary>An input request of the task was answered; the owner delivers the answer.</summary>
    Answered,

    /// <summary>The task ended elsewhere (reaper, TTL); the owner stops running it.</summary>
    Ended,

    /// <summary>
    /// Leader channel only: an instance started. <see cref="McpTaskSignal.TaskId"/> carries the
    /// instance id; the leader schedules a check of that instance's lease.
    /// </summary>
    InstanceRegistered,

    /// <summary>
    /// Leader channel only: a task was queued. <see cref="McpTaskSignal.ToolName"/> and
    /// <see cref="McpTaskSignal.ExpiresAt"/> are set; the leader schedules its deadline and its wake-up check.
    /// </summary>
    TaskQueued,
}
