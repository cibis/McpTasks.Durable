namespace McpTasks.Durable.Hosting.Contracts;

/// <summary>
/// A signal of <see cref="IMcpTaskSignalBroker"/>, for the instance that runs a task or for the leader.
/// Ids, a tool name and a time only, never payloads; the receiver reads the database before acting.
/// </summary>
/// <param name="Kind">What happened.</param>
/// <param name="TaskId">The task; for <see cref="McpTaskSignalKind.InstanceRegistered"/>, the instance that started.</param>
/// <param name="RequestId">The input request that was answered (for <see cref="McpTaskSignalKind.Answered"/>), otherwise null.</param>
/// <param name="ToolName">The task's tool (for <see cref="McpTaskSignalKind.TaskQueued"/>), otherwise null.</param>
/// <param name="ExpiresAt">The task's expiry, database time (for <see cref="McpTaskSignalKind.TaskQueued"/>), otherwise null.</param>
/// <remarks>HST-045, HST-049</remarks>
public sealed record McpTaskSignal(
    McpTaskSignalKind Kind,
    Guid TaskId,
    Guid? RequestId = null,
    string? ToolName = null,
    DateTimeOffset? ExpiresAt = null);
