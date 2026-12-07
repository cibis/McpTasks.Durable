using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;

namespace McpTasks.Durable.Storage.Read;

/// <summary>Reads a task through the finished-task cache.</summary>
/// <remarks>STO-015, STO-020, STO-021, STO-022, STO-023, STO-024, STO-051</remarks>
internal sealed class TaskReader(
    ITaskStorageProvider storage,
    ITaskStatements statements,
    IMcpTasksMetrics metrics,
    TimeProvider timeProvider) : ITaskReader
{
    private readonly FinishedTaskCache _cache = new(timeProvider);

    /// <inheritdoc />
    public async Task<TaskSnapshot?> GetAsync(
        Guid taskId,
        string ownerIssuer,
        string ownerSubject,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ownerIssuer);
        ArgumentNullException.ThrowIfNull(ownerSubject);

        if (_cache.TryGet(taskId, out var cached))
        {
            metrics.CacheHit();

            // STO-022: the cache is keyed by task only, so every hit checks the owner.
            return string.Equals(cached.Row.OwnerIssuer, ownerIssuer, StringComparison.Ordinal)
                && string.Equals(cached.Row.OwnerSubject, ownerSubject, StringComparison.Ordinal)
                    ? cached
                    : null;
        }

        // Taken before the query, so an entry can only expire early, never late.
        var readStarted = timeProvider.GetTimestamp();
        TaskSnapshot? snapshot;

        var connection = await storage
            .OpenConnectionAsync(ConnectionPlane.Data, cancellationToken)
            .ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            snapshot = await storage.Dialect
                .ReadAsync(connection, taskId, ownerIssuer, ownerSubject, cancellationToken)
                .ConfigureAwait(false);

            // STO-024: read after the task, on the same connection.
            if (snapshot is ActiveTaskSnapshot { Row.Status: ActiveTaskStatus.InputRequired } waiting)
            {
                var requests = await statements
                    .ReadOutstandingInputRequestsAsync(
                        connection, taskId, ownerIssuer, ownerSubject, cancellationToken)
                    .ConfigureAwait(false);
                snapshot = waiting with { InputRequests = requests };
            }
        }

        // STO-051: filled here, so that every provider and every failed path reads the same.
        if (snapshot is FinishedTaskSnapshot { Row.Status: TaskTerminalStatus.Failed } failed
            && string.IsNullOrWhiteSpace(failed.Row.StatusMessage))
        {
            var message = FailedStatusMessages.For(failed.Row.TerminalReason);
            snapshot = failed with { Row = failed.Row with { StatusMessage = message } };
        }

        // STO-023: only finished tasks are cached.
        if (snapshot is FinishedTaskSnapshot finished)
        {
            metrics.CacheMiss();
            if (finished.ResultLifetimeRemaining is { } lifetime)
            {
                _cache.Add(finished, readStarted, lifetime);
            }
        }

        return snapshot;
    }
}
