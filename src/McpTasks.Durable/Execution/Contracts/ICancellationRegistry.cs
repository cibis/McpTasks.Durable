namespace McpTasks.Durable.Execution.Contracts;

/// <summary>
/// The only place that stops local work. It holds one entry per task from start until the task
/// reaches a terminal state. Only Execution adds and removes entries. Safe to call from any thread.
/// </summary>
/// <remarks>EXE-001, EXE-002</remarks>
internal interface ICancellationRegistry
{
    /// <summary>The entries present now, as a copy that later changes do not affect.</summary>
    /// <remarks>EXE-003</remarks>
    public IReadOnlyList<CancellationRegistryEntry> Snapshot();

    /// <summary>
    /// Requests cancellation of one task's token. Does not wait for the tool to stop. An unknown or
    /// already cancelled task is ignored. Once it returns, the token of the task's entry, the one the
    /// tool invoker was given, reads as cancelled; callbacks on that token, and so tokens linked to
    /// it, may not have run yet.
    /// </summary>
    /// <param name="taskId">The task to cancel.</param>
    /// <remarks>EXE-002, EXE-006</remarks>
    public void Cancel(Guid taskId);

    /// <summary>
    /// Requests cancellation of every entry's token. Does not wait for the tools to stop.
    /// </summary>
    /// <remarks>EXE-004, EXE-006</remarks>
    public void CancelAll();
}
