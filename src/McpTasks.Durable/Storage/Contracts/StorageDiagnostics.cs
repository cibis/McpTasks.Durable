namespace McpTasks.Durable.Storage.Contracts;

/// <summary>The database health numbers behind two gauges.</summary>
/// <param name="CleanupDebt">
/// <c>db.cleanup_debt</c>, in the provider's unit: dead row versions in <c>active_tasks</c>
/// (PostgreSQL) or version store bytes (SQL Server).
/// </param>
/// <param name="OldestTransactionAge">
/// <c>db.oldest_xact_age</c>: age of the oldest open transaction; null when there is none.
/// </param>
/// <remarks>STO-033</remarks>
internal sealed record StorageDiagnostics(long CleanupDebt, TimeSpan? OldestTransactionAge);
