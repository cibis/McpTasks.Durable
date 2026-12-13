namespace McpTasks.Durable.Hosting.Contracts;

/// <summary>
/// A wake-up of <see cref="IMcpTaskSignalBroker"/>: work is queued for a tool. It names no task; the
/// receiving instance runs its normal claim, which takes the oldest queued tasks.
/// </summary>
/// <param name="ToolName">The tool whose work is queued.</param>
/// <remarks>HST-045</remarks>
public sealed record McpTaskWork(string ToolName);
