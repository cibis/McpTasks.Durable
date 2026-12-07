namespace McpTasks.Durable.Execution.Executor;

/// <summary>Who makes the final move of an execution.</summary>
internal enum MoveOwner
{
    /// <summary>Nobody yet.</summary>
    None,

    /// <summary>The tool's own outcome.</summary>
    Tool,

    /// <summary>The drain deadline.</summary>
    Drain,

    /// <summary>A held wait older than <c>MaxInputWait</c>.</summary>
    InputTimeout,
}
