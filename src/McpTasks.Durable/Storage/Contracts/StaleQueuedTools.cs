namespace McpTasks.Durable.Storage.Contracts;

/// <summary>The result of <see cref="IControlStatements.ReadStaleQueuedToolsAsync"/>.</summary>
/// <param name="ToolNames">
/// The distinct tool names of the active tasks that are queued and have been queued for at least the
/// given age, in a stable order; empty when there is none.
/// </param>
/// <param name="DatabaseNow">The database's now at the read.</param>
/// <remarks>STO-061</remarks>
internal sealed record StaleQueuedTools(IReadOnlyList<string> ToolNames, DateTimeOffset DatabaseNow);
