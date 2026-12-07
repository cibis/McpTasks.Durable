using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.Storage.Contracts;

/// <summary>
/// The status message a failed task is read with when it stored none, one fixed text per terminal
/// reason. The texts are not stored, and carry no personal or payload data.
/// </summary>
/// <remarks>STO-051</remarks>
internal static class FailedStatusMessages
{
    /// <summary><see cref="TaskTerminalReason.ToolError"/>.</summary>
    /// <remarks>STO-051</remarks>
    public const string ToolError = "The tool failed.";

    /// <summary><see cref="TaskTerminalReason.InstanceDead"/>.</summary>
    /// <remarks>STO-051</remarks>
    public const string InstanceDead = "The instance running the task stopped responding.";

    /// <summary><see cref="TaskTerminalReason.Drained"/>.</summary>
    /// <remarks>STO-051</remarks>
    public const string Drained = "The instance shut down before the task finished.";

    /// <summary><see cref="TaskTerminalReason.Fenced"/>.</summary>
    /// <remarks>STO-051</remarks>
    public const string Fenced = "The instance running the task lost contact with the database.";

    /// <summary><see cref="TaskTerminalReason.Ttl"/>.</summary>
    /// <remarks>STO-051</remarks>
    public const string Ttl = "The task passed its time to live.";

    /// <summary><see cref="TaskTerminalReason.InputTimeout"/>.</summary>
    /// <remarks>STO-051</remarks>
    public const string InputTimeout = "No answer to an input request arrived in time.";

    /// <summary>The text of a terminal reason of a failed task.</summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="TaskTerminalReason.None"/>, which no failed task has, or an unknown value.
    /// </exception>
    /// <remarks>STO-004, STO-051</remarks>
    public static string For(TaskTerminalReason reason) => reason switch
    {
        TaskTerminalReason.ToolError => ToolError,
        TaskTerminalReason.InstanceDead => InstanceDead,
        TaskTerminalReason.Drained => Drained,
        TaskTerminalReason.Fenced => Fenced,
        TaskTerminalReason.Ttl => Ttl,
        TaskTerminalReason.InputTimeout => InputTimeout,
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
    };
}
