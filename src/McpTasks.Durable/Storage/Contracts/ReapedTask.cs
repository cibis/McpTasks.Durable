using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.Storage.Contracts;

/// <summary>
/// A task that a reaper statement (operation 11 or 12) moved to failed, as stored in its finished
/// row. It is what the terminal callback needs, so that no further read is made.
/// </summary>
/// <param name="TaskId">The moved task.</param>
/// <param name="Reason">The <c>terminal_reason</c> it was stored with.</param>
/// <param name="Ended">Owner, tool name, durations and end time. No payloads.</param>
/// <remarks>STO-050, STO-055</remarks>
internal sealed record ReapedTask(Guid TaskId, TaskTerminalReason Reason, EndedTaskSummary Ended)
{
    /// <summary>
    /// The instance that owned the task when it was moved, so that it can be told; null when the
    /// task had no owner or the provider does not report it.
    /// </summary>
    /// <remarks>STO-055</remarks>
    public Guid? InstanceId { get; init; }
}
