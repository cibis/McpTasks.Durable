namespace McpTasks.Durable.Hosting.Contracts;

/// <summary>Why a task failed. Completed and cancelled tasks have <see cref="None"/>.</summary>
/// <remarks>STO-004</remarks>
public enum TaskTerminalReason
{
    /// <summary>No reason: the task completed or was cancelled.</summary>
    None,

    /// <summary>
    /// The tool call failed: it ended with a JSON-RPC error, it could not be run, or its outcome could not be
    /// stored.
    /// </summary>
    /// <remarks>EXE-031, EXE-032, EXE-037</remarks>
    ToolError,

    /// <summary>The instance running the task stopped renewing its lease, or its row is missing.</summary>
    InstanceDead,

    /// <summary>The instance was shut down before the task finished.</summary>
    Drained,

    /// <summary>The instance fenced itself after losing contact with the database.</summary>
    Fenced,

    /// <summary>The task passed its time to live.</summary>
    Ttl,

    /// <summary>No answer to an input request arrived in time.</summary>
    InputTimeout,
}
