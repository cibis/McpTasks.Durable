namespace McpTasks.Durable.Storage.Contracts;

/// <summary>An <c>active</c> instance row whose lease had not ended at the read.</summary>
/// <param name="InstanceId">The instance.</param>
/// <param name="LeaseExpiresAt">The end of its lease, on the database clock.</param>
/// <remarks>STO-056</remarks>
internal sealed record InstanceLease(Guid InstanceId, DateTimeOffset LeaseExpiresAt);
