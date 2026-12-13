namespace McpTasks.Durable.Storage.Contracts;

/// <summary>
/// The result of <see cref="IControlStatements.ReadLiveInstancesAsync"/>: the live instances and the
/// leader among them.
/// </summary>
/// <param name="Instances">
/// Every <c>active</c> instance row whose lease ends after <paramref name="DatabaseNow"/>, in the
/// database's order of <c>instance_id</c>; empty when there is none.
/// </param>
/// <param name="LeaderId">
/// The lowest <c>instance_id</c> among <paramref name="Instances"/> in the database's order for the
/// column, the rule of <see cref="IControlStatements.IsLeaderAsync"/>; null when there is none.
/// </param>
/// <param name="DatabaseNow">The database's now at the read.</param>
/// <remarks>STO-056</remarks>
internal sealed record LiveInstances(
    IReadOnlyList<InstanceLease> Instances,
    Guid? LeaderId,
    DateTimeOffset DatabaseNow);
