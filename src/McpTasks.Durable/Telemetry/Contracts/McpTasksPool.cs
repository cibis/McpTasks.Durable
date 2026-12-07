namespace McpTasks.Durable.Telemetry.Contracts;

/// <summary>The pool a connection wait is measured on.</summary>
/// <remarks>TEL-006</remarks>
internal enum McpTasksPool
{
    /// <summary><c>main</c>: the data-plane pool.</summary>
    Main,

    /// <summary><c>control</c>: the control-plane connections.</summary>
    Control,
}
