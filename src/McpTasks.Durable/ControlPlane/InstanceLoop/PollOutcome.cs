namespace McpTasks.Durable.ControlPlane.InstanceLoop;

/// <summary>What a poll found.</summary>
/// <param name="NotTaken">The pending answers Execution did not take now.</param>
/// <param name="OwnedTasks">How many active tasks the poll showed as owned by the instance.</param>
/// <remarks>CTL-020, CTL-022, CTL-069</remarks>
internal sealed record PollOutcome(IReadOnlyList<(Guid TaskId, Guid RequestId)> NotTaken, int OwnedTasks);
