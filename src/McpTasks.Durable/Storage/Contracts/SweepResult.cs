using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.Storage.Contracts;

/// <summary>
/// Outcome of one reaper sweep (operation 11): the tasks the call moved to failed, and their number
/// by the terminal reason each was stored with.
/// </summary>
/// <param name="Tasks">Every task this call moved, in no particular order.</param>
/// <remarks>STO-030, STO-038, STO-050</remarks>
internal sealed record SweepResult(IReadOnlyList<ReapedTask> Tasks)
{
    /// <summary>
    /// Tasks moved with <c>instance_dead</c>: the owner expired or has no row.
    /// </summary>
    /// <remarks>STO-030</remarks>
    public int InstanceDead => Count(TaskTerminalReason.InstanceDead);

    /// <summary>Tasks moved with <c>fenced</c>.</summary>
    /// <remarks>STO-030</remarks>
    public int Fenced => Count(TaskTerminalReason.Fenced);

    /// <summary>Tasks moved with <c>drained</c>.</summary>
    /// <remarks>STO-030</remarks>
    public int Drained => Count(TaskTerminalReason.Drained);

    /// <summary>All tasks the call moved; the number to compare with the batch size.</summary>
    /// <remarks>STO-030, STO-034</remarks>
    public int Total => Tasks.Count;

    private int Count(TaskTerminalReason reason) => Tasks.Count(task => task.Reason == reason);
}
