namespace McpTasks.Durable.Storage.Contracts;

/// <summary>What the terminal callback needs to know about an ended task. No payloads.</summary>
/// <param name="OwnerIssuer">Owner scope: issuer.</param>
/// <param name="OwnerSubject">Owner scope: subject.</param>
/// <param name="ToolName">The tool of the task.</param>
/// <param name="QueuedDuration">From <c>queued_ms</c>.</param>
/// <param name="RunDuration">From <c>run_ms</c>; null if the task was never claimed.</param>
/// <param name="EndedAt">When the task ended, on the database clock.</param>
/// <remarks>STO-019, STO-050</remarks>
internal sealed record EndedTaskSummary(
    string OwnerIssuer,
    string OwnerSubject,
    string ToolName,
    TimeSpan QueuedDuration,
    TimeSpan? RunDuration,
    DateTimeOffset EndedAt);
