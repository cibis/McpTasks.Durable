namespace McpTasks.Durable.Storage.Contracts;

/// <summary>
/// Input of the enqueue statement. The database sets the status (queued), the owning instance
/// (none) and all times; the expiry is the database's now plus <paramref name="Ttl"/>.
/// </summary>
/// <param name="TaskId">From <see cref="StorageIds.NewTaskId"/>.</param>
/// <param name="OwnerIssuer">Owner scope: issuer.</param>
/// <param name="OwnerSubject">Owner scope: subject.</param>
/// <param name="ToolName">The tool to run.</param>
/// <param name="ToolVersion">The tool version that wrote the request.</param>
/// <param name="Request">The call to run, already encrypted.</param>
/// <param name="Ttl">The task time to live.</param>
/// <remarks>STO-030</remarks>
internal sealed record NewTask(
    Guid TaskId,
    string OwnerIssuer,
    string OwnerSubject,
    string ToolName,
    string ToolVersion,
    ReadOnlyMemory<byte> Request,
    TimeSpan Ttl);
