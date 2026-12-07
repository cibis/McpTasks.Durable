using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Tests.Fakes;

/// <summary>Tasks as a reaper statement returns them.</summary>
internal static class Reaped
{
    public static ReapedTask One(TaskTerminalReason reason, string tool = "work", TimeSpan? run = null) => new(
        Guid.NewGuid(),
        reason,
        new EndedTaskSummary(
            "issuer",
            "subject",
            tool,
            TimeSpan.FromSeconds(2),
            run,
            new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero)));

    public static IReadOnlyList<ReapedTask> Many(TaskTerminalReason reason, int count) =>
        [.. Enumerable.Range(0, count).Select(_ => One(reason))];

    /// <summary>A sweep that moved the given number of tasks for each of its reasons.</summary>
    public static SweepResult Sweep(int instanceDead, int fenced, int drained) => new(
    [
        .. Many(TaskTerminalReason.InstanceDead, instanceDead),
        .. Many(TaskTerminalReason.Fenced, fenced),
        .. Many(TaskTerminalReason.Drained, drained),
    ]);
}
