using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.Storage.Contracts;

/// <summary>One row of <c>finished_tasks</c>. All times are on the database clock.</summary>
/// <param name="TaskId">Primary key.</param>
/// <param name="OwnerIssuer">Owner scope: issuer.</param>
/// <param name="OwnerSubject">Owner scope: subject.</param>
/// <param name="InstanceId">The instance that ran the task; null if none did.</param>
/// <param name="ToolName">The tool of the task.</param>
/// <param name="Status">Completed, failed or cancelled.</param>
/// <param name="TerminalReason">Why a task failed; otherwise <see cref="TaskTerminalReason.None"/>.</param>
/// <param name="StatusMessage">
/// Carries the reason to clients. Null if none was stored; <see cref="ITaskReader"/> never gives a
/// failed task without one (STO-051).
/// </param>
/// <param name="CreatedAt">When the task was created.</param>
/// <param name="QueuedMs">Milliseconds spent queued.</param>
/// <param name="RunMs">Milliseconds since the claim; null if never claimed.</param>
/// <param name="EndedAt">When the task ended.</param>
/// <param name="Result">The result payload, if any.</param>
/// <param name="ResultExpiresAt">
/// The task is not readable after it: the end of the task TTL, or for a task ended for
/// <c>ttl</c> one more TTL after the move (STO-013).
/// </param>
/// <param name="DeleteAfter">When the cleaner may delete the row.</param>
/// <remarks>STO-001, STO-004</remarks>
internal sealed record FinishedTaskRow(
    Guid TaskId,
    string OwnerIssuer,
    string OwnerSubject,
    Guid? InstanceId,
    string ToolName,
    TaskTerminalStatus Status,
    TaskTerminalReason TerminalReason,
    string? StatusMessage,
    DateTimeOffset CreatedAt,
    long QueuedMs,
    long? RunMs,
    DateTimeOffset EndedAt,
    ReadOnlyMemory<byte>? Result,
    DateTimeOffset ResultExpiresAt,
    DateTimeOffset DeleteAfter);
