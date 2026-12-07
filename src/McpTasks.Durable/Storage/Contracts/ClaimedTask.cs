namespace McpTasks.Durable.Storage.Contracts;

/// <summary>A task this instance has just claimed.</summary>
/// <param name="TaskId">The claimed task.</param>
/// <param name="Request">The call to run, still encrypted.</param>
/// <param name="ToolName">The tool to run.</param>
/// <param name="ToolVersion">The tool version that wrote the request.</param>
/// <remarks>STO-030, STO-047</remarks>
internal sealed record ClaimedTask(
    Guid TaskId,
    ReadOnlyMemory<byte> Request,
    string ToolName,
    string ToolVersion)
{
    /// <summary>
    /// How long the task was queued: its claim time minus its queue time, both on the database clock,
    /// never negative. Set by the claim. Null when the provider does not report it, which is not the
    /// same as zero.
    /// </summary>
    /// <remarks>STO-047</remarks>
    public TimeSpan? QueuedFor { get; init; }
}
