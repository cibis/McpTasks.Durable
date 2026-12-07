namespace McpTasks.Durable.Storage.Contracts;

/// <summary>
/// A task as found by the read: either an <see cref="ActiveTaskSnapshot"/> or a
/// <see cref="FinishedTaskSnapshot"/>.
/// </summary>
/// <remarks>STO-025, STO-030</remarks>
internal abstract record TaskSnapshot
{
    /// <summary>When the task was created, on the database clock.</summary>
    /// <remarks>STO-025</remarks>
    public abstract DateTimeOffset CreatedAt { get; }

    /// <summary>
    /// Derived from the row, not stored: the end time of a finished task, otherwise the claim time,
    /// otherwise the creation time. It does not advance on a status message, an input request or an
    /// answer.
    /// </summary>
    /// <remarks>STO-025</remarks>
    public abstract DateTimeOffset LastUpdatedAt { get; }

    /// <summary>The task TTL, counted from <see cref="CreatedAt"/>.</summary>
    /// <remarks>STO-025</remarks>
    public abstract TimeSpan Ttl { get; }
}
