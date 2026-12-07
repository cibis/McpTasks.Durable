namespace McpTasks.Durable.Telemetry.Contracts;

/// <summary>The numbers behind <c>mcptasks.tasks.active</c>.</summary>
/// <param name="InstanceId">The current instance ID; it changes when a fenced instance registers anew.</param>
/// <param name="Running">Tasks holding a running slot.</param>
/// <param name="Waiting">Tasks held while they wait for input.</param>
/// <remarks>TEL-002</remarks>
internal sealed record ActiveTaskCounts(Guid InstanceId, int Running, int Waiting);
