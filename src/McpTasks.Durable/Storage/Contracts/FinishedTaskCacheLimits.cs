namespace McpTasks.Durable.Storage.Contracts;

/// <summary>
/// The bound of the finished-task cache. An entry costs its result length plus
/// <see cref="EntryOverheadBytes"/>. To stay within <see cref="MaxBytes"/> the least recently used
/// entries are dropped.
/// </summary>
/// <remarks>STO-020</remarks>
internal static class FinishedTaskCacheLimits
{
    /// <summary>The most all entries of one instance may cost: 64 MiB.</summary>
    /// <remarks>STO-020</remarks>
    public const long MaxBytes = 64L * 1024 * 1024;

    /// <summary>The fixed cost of an entry on top of its result: 1 KiB.</summary>
    /// <remarks>STO-020</remarks>
    public const long EntryOverheadBytes = 1024;
}
