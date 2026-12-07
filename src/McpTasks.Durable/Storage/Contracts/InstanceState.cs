namespace McpTasks.Durable.Storage.Contracts;

/// <summary>The <c>instances.state</c> column.</summary>
/// <remarks>STO-001</remarks>
internal enum InstanceState
{
    /// <summary>The instance may heartbeat and claim.</summary>
    Active,

    /// <summary>The instance is gone or fenced; its claimed tasks are swept.</summary>
    Dead,
}
