namespace McpTasks.Durable.Storage.Contracts;

/// <summary>The result of <see cref="IControlStatements.ReadUnfinishedTasksAsync"/>.</summary>
/// <param name="Tasks">
/// At most the batch size asked, in the database's order of <c>task_id</c>; fewer than asked means
/// this is the last page.
/// </param>
/// <param name="DatabaseNow">The database's now at the read.</param>
/// <remarks>STO-057</remarks>
internal sealed record UnfinishedTasksPage(IReadOnlyList<UnfinishedTask> Tasks, DateTimeOffset DatabaseNow);
