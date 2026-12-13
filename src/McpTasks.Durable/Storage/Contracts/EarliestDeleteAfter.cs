namespace McpTasks.Durable.Storage.Contracts;

/// <summary>The result of <see cref="IControlStatements.ReadEarliestDeleteAfterAsync"/>.</summary>
/// <param name="DeleteAfter">
/// The earliest <c>delete_after</c> of the finished tasks, past or future; null when there is none,
/// or when the provider's store deletes finished tasks by itself and does not report it.
/// </param>
/// <param name="DatabaseNow">The database's now at the read.</param>
/// <remarks>STO-059</remarks>
internal sealed record EarliestDeleteAfter(DateTimeOffset? DeleteAfter, DateTimeOffset DatabaseNow);
