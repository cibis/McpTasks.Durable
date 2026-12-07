namespace McpTasks.Durable.Storage.Contracts;

/// <summary>Outcome of the claim statement.</summary>
/// <param name="InstanceActive">
/// False when the claiming instance has no active row: nothing was claimed and it must fence.
/// </param>
/// <param name="Tasks">The claimed tasks; empty when there was nothing to claim.</param>
/// <remarks>STO-030</remarks>
internal sealed record ClaimResult(bool InstanceActive, IReadOnlyList<ClaimedTask> Tasks)
{
    /// <summary>The instance has no active row.</summary>
    /// <remarks>STO-030</remarks>
    public static ClaimResult InstanceNotActive { get; } = new(false, []);
}
