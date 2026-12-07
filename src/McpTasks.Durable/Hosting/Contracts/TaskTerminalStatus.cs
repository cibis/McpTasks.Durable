namespace McpTasks.Durable.Hosting.Contracts;

/// <summary>How an ended task ended.</summary>
/// <remarks>STO-004</remarks>
public enum TaskTerminalStatus
{
    /// <summary>The tool returned a result.</summary>
    Completed,

    /// <summary>The task failed; <see cref="TaskTerminalReason"/> says why.</summary>
    Failed,

    /// <summary>The task was cancelled by <c>tasks/cancel</c>.</summary>
    Cancelled,
}
