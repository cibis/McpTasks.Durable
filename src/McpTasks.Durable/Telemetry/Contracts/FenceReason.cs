namespace McpTasks.Durable.Telemetry.Contracts;

/// <summary>Why an instance fenced.</summary>
/// <remarks>TEL-005</remarks>
internal enum FenceReason
{
    /// <summary><c>watchdog</c>: no heartbeat succeeded for <c>SelfFenceAfter</c>.</summary>
    Watchdog,

    /// <summary><c>reaped</c>: the heartbeat updated zero rows.</summary>
    Reaped,
}
