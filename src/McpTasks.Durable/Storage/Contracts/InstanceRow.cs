namespace McpTasks.Durable.Storage.Contracts;

/// <summary>One row of <c>instances</c>.</summary>
/// <param name="InstanceId">Primary key, random per process start.</param>
/// <param name="State">Active or dead.</param>
/// <param name="DeadReason">Why the instance is dead; null while active.</param>
/// <param name="LeaseExpiresAt">End of the lease, on the database clock.</param>
/// <param name="Claims15m">Claims in the last 15 minutes, as reported by the heartbeat.</param>
/// <param name="Labels">Pod and host, for diagnostics only.</param>
/// <remarks>STO-001</remarks>
internal sealed record InstanceRow(
    Guid InstanceId,
    InstanceState State,
    InstanceDeadReason? DeadReason,
    DateTimeOffset LeaseExpiresAt,
    int Claims15m,
    string? Labels);
