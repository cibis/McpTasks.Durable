namespace McpTasks.Durable.Hosting.Contracts;

/// <summary>An ended task, as given to <see cref="IMcpTaskTerminalCallback"/>. No result payload.</summary>
/// <remarks>HST-031</remarks>
public sealed record TerminalTaskContext
{
    /// <summary>The task id.</summary>
    public required Guid TaskId { get; init; }

    /// <summary>The owner of the task.</summary>
    public required McpTaskOwner Owner { get; init; }

    /// <summary>The tool of the task.</summary>
    public required string ToolName { get; init; }

    /// <summary>How the task ended.</summary>
    public required TaskTerminalStatus Status { get; init; }

    /// <summary>Why a failed task failed; otherwise <see cref="TaskTerminalReason.None"/>.</summary>
    public required TaskTerminalReason Reason { get; init; }

    /// <summary>The time the task spent queued.</summary>
    public required TimeSpan QueuedDuration { get; init; }

    /// <summary>The time since the task was claimed; null if it was never claimed.</summary>
    public required TimeSpan? RunDuration { get; init; }

    /// <summary>When the task ended, on the database clock.</summary>
    public required DateTimeOffset EndedAt { get; init; }

    /// <summary>The instance that ended the task and runs the callback.</summary>
    public required Guid InstanceId { get; init; }
}
