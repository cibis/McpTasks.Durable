namespace McpTasks.Durable.Storage.Contracts;

/// <summary>The <c>instances.dead_reason</c> column.</summary>
/// <remarks>STO-001</remarks>
internal enum InstanceDeadReason
{
    /// <summary>The reaper found the lease expired.</summary>
    Expired,

    /// <summary>The instance fenced itself.</summary>
    Fenced,

    /// <summary>The instance drained and shut down.</summary>
    Drained,
}
