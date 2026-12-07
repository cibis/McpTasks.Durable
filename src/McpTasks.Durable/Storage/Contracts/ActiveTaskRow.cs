namespace McpTasks.Durable.Storage.Contracts;

/// <summary>One row of <c>active_tasks</c>. All times are on the database clock.</summary>
/// <param name="TaskId">Primary key, 128-bit random.</param>
/// <param name="OwnerIssuer">Owner scope: issuer.</param>
/// <param name="OwnerSubject">Owner scope: subject.</param>
/// <param name="Status">Queued, working or input required.</param>
/// <param name="InstanceId">The owning instance; null while queued.</param>
/// <param name="ToolName">The tool to run.</param>
/// <param name="ToolVersion">The tool version that wrote the request.</param>
/// <param name="Request">The call to run, encrypted.</param>
/// <param name="StatusMessage">Latest status message.</param>
/// <param name="QueuedAt">FIFO order and start of the queue wait.</param>
/// <param name="ClaimedAt">When an instance claimed the task; null while queued.</param>
/// <param name="CreatedAt">When the task was created.</param>
/// <param name="ExpiresAt">End of the task TTL.</param>
/// <remarks>STO-001, STO-004, STO-005</remarks>
internal sealed record ActiveTaskRow(
    Guid TaskId,
    string OwnerIssuer,
    string OwnerSubject,
    ActiveTaskStatus Status,
    Guid? InstanceId,
    string ToolName,
    string ToolVersion,
    ReadOnlyMemory<byte> Request,
    string? StatusMessage,
    DateTimeOffset QueuedAt,
    DateTimeOffset? ClaimedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt);
