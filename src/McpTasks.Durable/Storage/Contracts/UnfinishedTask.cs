namespace McpTasks.Durable.Storage.Contracts;

/// <summary>The active row of a task (queued, working or input required), any owner.</summary>
/// <param name="TaskId">The task.</param>
/// <param name="ToolName">Its <c>tool_name</c>.</param>
/// <param name="IsQueued">Whether its status is <c>queued</c> (not claimed).</param>
/// <param name="ExpiresAt">Its <c>expires_at</c>, on the database clock.</param>
/// <remarks>STO-057, STO-058</remarks>
internal sealed record UnfinishedTask(Guid TaskId, string ToolName, bool IsQueued, DateTimeOffset ExpiresAt);
