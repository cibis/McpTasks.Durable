using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.Storage.Contracts;

/// <summary>
/// A task that a reaper statement (operation 11 or 12) moved to failed, as stored in its finished
/// row. It is what the terminal callback needs, so that no further read is made.
/// </summary>
/// <param name="TaskId">The moved task.</param>
/// <param name="Reason">The <c>terminal_reason</c> it was stored with.</param>
/// <param name="Ended">Owner, tool name, durations and end time. No payloads.</param>
/// <remarks>STO-050</remarks>
internal sealed record ReapedTask(Guid TaskId, TaskTerminalReason Reason, EndedTaskSummary Ended);
