namespace McpTasks.Durable.Storage.Contracts;

/// <summary>A task found in <c>active_tasks</c>.</summary>
/// <param name="Row">The active row.</param>
/// <remarks>STO-024, STO-025, STO-026, STO-030</remarks>
internal sealed record ActiveTaskSnapshot(ActiveTaskRow Row) : TaskSnapshot
{
    /// <summary>
    /// The database's now minus <c>claimed_at</c>, as computed by the dialect read, whatever the
    /// status of the claimed task. Null while the task is queued (no claim time). Never derive it
    /// from <see cref="ActiveTaskRow.ClaimedAt"/> and a local clock.
    /// </summary>
    /// <remarks>STO-016, STO-026</remarks>
    public TimeSpan? RunningTime { get; init; }

    /// <summary>
    /// The unanswered input requests of an input required task, in no particular order. Filled by
    /// <see cref="ITaskReader"/>, not by the dialect read. Empty for any other status, and also when
    /// every request was answered, or the task ended, before they were read.
    /// </summary>
    /// <remarks>STO-024</remarks>
    public IReadOnlyList<OutstandingInputRequest> InputRequests { get; init; } = [];

    /// <inheritdoc />
    public override DateTimeOffset CreatedAt => Row.CreatedAt;

    /// <inheritdoc />
    public override DateTimeOffset LastUpdatedAt => Row.ClaimedAt ?? Row.CreatedAt;

    /// <inheritdoc />
    public override TimeSpan Ttl => Row.ExpiresAt - Row.CreatedAt;
}
