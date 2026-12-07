namespace McpTasks.Durable.Storage.Contracts;

/// <summary>A task found in <c>finished_tasks</c> whose result has not expired.</summary>
/// <param name="Row">The finished row.</param>
/// <remarks>STO-025, STO-030</remarks>
internal sealed record FinishedTaskSnapshot(FinishedTaskRow Row) : TaskSnapshot
{
    /// <inheritdoc />
    public override DateTimeOffset CreatedAt => Row.CreatedAt;

    /// <inheritdoc />
    public override DateTimeOffset LastUpdatedAt => Row.EndedAt;

    /// <inheritdoc />
    public override TimeSpan Ttl => Row.ResultExpiresAt - Row.CreatedAt;

    /// <summary>
    /// <c>result_expires_at</c> minus the database's now, as computed by the read. The reader caches
    /// the task for this long; when null it does not cache it. A cached snapshot keeps the value of
    /// the original read.
    /// </summary>
    /// <remarks>STO-016, STO-021</remarks>
    public TimeSpan? ResultLifetimeRemaining { get; init; }
}
