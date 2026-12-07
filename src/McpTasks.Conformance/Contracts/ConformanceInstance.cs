namespace McpTasks.Conformance;

/// <summary>One server instance the suite starts.</summary>
/// <param name="Name">Name of the instance, unique within a test.</param>
/// <param name="TaskTtl">TTL of the tasks created through this instance.</param>
/// <param name="MaxConcurrentTasks">How many tools the instance may run at the same time.</param>
public sealed record ConformanceInstance(string Name, TimeSpan TaskTtl, int MaxConcurrentTasks);
