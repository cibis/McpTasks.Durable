namespace McpTasks.Durable.Execution.Contracts;

/// <summary>One entry of the cancellation registry, as seen by a snapshot.</summary>
/// <param name="TaskId">The task.</param>
/// <param name="CreatedAt">
/// When the entry was created: a monotonic <see cref="TimeProvider.GetTimestamp"/> value, comparable
/// only with other values from the same <see cref="TimeProvider"/>. The instance loop reconciles only
/// entries created before its poll started.
/// </param>
/// <remarks>EXE-003</remarks>
internal readonly record struct CancellationRegistryEntry(Guid TaskId, long CreatedAt);
