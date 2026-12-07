namespace McpTasks.Durable.Hosting.Contracts;

/// <summary>
/// User code that runs after a task has ended, for audit, billing or export. Best effort: it runs
/// at most once, on the instance that ended the task, and cannot change the outcome. Exceptions are
/// logged and swallowed.
/// </summary>
/// <remarks>HST-031</remarks>
public interface IMcpTaskTerminalCallback
{
    /// <summary>Called after the move of a task to its terminal state has committed.</summary>
    /// <param name="context">The ended task.</param>
    /// <param name="cancellationToken">Cancels the callback.</param>
    /// <returns>A task that completes when the callback is done.</returns>
    /// <remarks>HST-031</remarks>
    public Task OnTaskEndedAsync(TerminalTaskContext context, CancellationToken cancellationToken);
}
