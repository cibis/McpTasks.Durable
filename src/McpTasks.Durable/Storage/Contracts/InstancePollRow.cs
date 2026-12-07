namespace McpTasks.Durable.Storage.Contracts;

/// <summary>
/// One row of the instance-loop poll. A task appears once per pending answer, or once with no
/// request id when none is pending.
/// </summary>
/// <param name="TaskId">An active task owned by the polling instance.</param>
/// <param name="PendingRequestId">An answered, undelivered input request of that task.</param>
/// <remarks>STO-030</remarks>
internal sealed record InstancePollRow(Guid TaskId, Guid? PendingRequestId);
