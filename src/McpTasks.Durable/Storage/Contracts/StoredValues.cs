using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.Storage.Contracts;

/// <summary>
/// The text stored in the status and reason columns. Every provider uses these values, so stored
/// tasks mean the same in every store.
/// </summary>
/// <remarks>STO-001, STO-004</remarks>
internal static class StoredValues
{
    /// <summary>The <c>active_tasks.status</c> value.</summary>
    /// <remarks>STO-004</remarks>
    public static string From(ActiveTaskStatus status) => status switch
    {
        ActiveTaskStatus.Queued => "queued",
        ActiveTaskStatus.Working => "working",
        ActiveTaskStatus.InputRequired => "input_required",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    /// <summary>The <c>finished_tasks.status</c> value.</summary>
    /// <remarks>STO-004</remarks>
    public static string From(TaskTerminalStatus status) => status switch
    {
        TaskTerminalStatus.Completed => "completed",
        TaskTerminalStatus.Failed => "failed",
        TaskTerminalStatus.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    /// <summary>
    /// The <c>finished_tasks.terminal_reason</c> value; <see langword="null"/> (SQL NULL) for
    /// <see cref="TaskTerminalReason.None"/>.
    /// </summary>
    /// <remarks>STO-004</remarks>
    public static string? From(TaskTerminalReason reason) => reason switch
    {
        TaskTerminalReason.None => null,
        TaskTerminalReason.ToolError => "tool_error",
        TaskTerminalReason.InstanceDead => "instance_dead",
        TaskTerminalReason.Drained => "drained",
        TaskTerminalReason.Fenced => "fenced",
        TaskTerminalReason.Ttl => "ttl",
        TaskTerminalReason.InputTimeout => "input_timeout",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
    };

    /// <summary>The <c>instances.state</c> value.</summary>
    /// <remarks>STO-001</remarks>
    public static string From(InstanceState state) => state switch
    {
        InstanceState.Active => "active",
        InstanceState.Dead => "dead",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    /// <summary>The <c>instances.dead_reason</c> value.</summary>
    /// <remarks>STO-001</remarks>
    public static string From(InstanceDeadReason reason) => reason switch
    {
        InstanceDeadReason.Expired => "expired",
        InstanceDeadReason.Fenced => "fenced",
        InstanceDeadReason.Drained => "drained",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
    };

    /// <summary>Reads an <c>active_tasks.status</c> value.</summary>
    /// <remarks>STO-004</remarks>
    public static ActiveTaskStatus ToActiveTaskStatus(string value) => value switch
    {
        "queued" => ActiveTaskStatus.Queued,
        "working" => ActiveTaskStatus.Working,
        "input_required" => ActiveTaskStatus.InputRequired,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null),
    };

    /// <summary>Reads a <c>finished_tasks.status</c> value.</summary>
    /// <remarks>STO-004</remarks>
    public static TaskTerminalStatus ToTerminalStatus(string value) => value switch
    {
        "completed" => TaskTerminalStatus.Completed,
        "failed" => TaskTerminalStatus.Failed,
        "cancelled" => TaskTerminalStatus.Cancelled,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null),
    };

    /// <summary>Reads a <c>finished_tasks.terminal_reason</c> value.</summary>
    /// <remarks>STO-004</remarks>
    public static TaskTerminalReason ToTerminalReason(string? value) => value switch
    {
        null => TaskTerminalReason.None,
        "tool_error" => TaskTerminalReason.ToolError,
        "instance_dead" => TaskTerminalReason.InstanceDead,
        "drained" => TaskTerminalReason.Drained,
        "fenced" => TaskTerminalReason.Fenced,
        "ttl" => TaskTerminalReason.Ttl,
        "input_timeout" => TaskTerminalReason.InputTimeout,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null),
    };

    /// <summary>Reads an <c>instances.state</c> value.</summary>
    /// <remarks>STO-001</remarks>
    public static InstanceState ToInstanceState(string value) => value switch
    {
        "active" => InstanceState.Active,
        "dead" => InstanceState.Dead,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null),
    };

    /// <summary>Reads an <c>instances.dead_reason</c> value.</summary>
    /// <remarks>STO-001</remarks>
    public static InstanceDeadReason? ToInstanceDeadReason(string? value) => value switch
    {
        null => null,
        "expired" => InstanceDeadReason.Expired,
        "fenced" => InstanceDeadReason.Fenced,
        "drained" => InstanceDeadReason.Drained,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null),
    };
}
