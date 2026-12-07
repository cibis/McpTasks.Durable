using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Execution.Contracts;

/// <summary>
/// Runs the user's terminal callback for the tasks a reaper statement moved. Safe to call from any
/// thread.
/// </summary>
/// <remarks>EXE-035, EXE-036, HST-031, STO-050</remarks>
internal interface ITerminalNotifier
{
    /// <summary>
    /// Hands over one task that a reaper move ended and returns without waiting. The registered
    /// <c>IMcpTaskTerminalCallback</c>, if any, runs later on the thread pool, never on the calling
    /// thread, in a service scope of its own and with a token that is never cancelled. Its context
    /// is built from <paramref name="task"/>, with status failed. At most 16 callbacks of tasks
    /// handed over here run at once; the others wait their turn in memory and none is dropped.
    /// Makes no database call. A failed callback is logged and dropped. The drain-deadline end waits
    /// for the callbacks handed over before it starts waiting.
    /// </summary>
    /// <param name="task">The moved task, as returned by dialect operation 11 or 12.</param>
    /// <param name="instanceId">The <c>instance_id</c> of the leader that made the move.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="task"/> is null. Nothing else is thrown to the caller.
    /// </exception>
    /// <remarks>EXE-035, EXE-036</remarks>
    public void Notify(ReapedTask task, Guid instanceId);
}
