using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Execution.Contracts;

/// <summary>
/// Runs the tool of a claimed task. Execution calls it; the module that owns the stored request and
/// the tool pipeline implements it. Safe to call from any thread, for many tasks at once.
/// </summary>
/// <remarks>EXE-001, EXE-031</remarks>
internal interface ITaskToolInvoker
{
    /// <summary>Decrypts the request, runs the tool and returns the outcome to store.</summary>
    /// <param name="task">The claimed task.</param>
    /// <param name="status">
    /// Takes the status messages the tool reports. Reporting never blocks; Execution writes the
    /// latest one, rate limited, and ignores reports made after the tool has exited.
    /// </param>
    /// <param name="input">Takes the input requests of this run.</param>
    /// <param name="cancellationToken">
    /// The token of the task's registry entry; pass it to the tool. Once it is cancelled, Execution
    /// ignores how this call ends, whether it returns or throws.
    /// </param>
    /// <returns>
    /// The outcome. An exception, while the token is not cancelled, means the invoker itself failed:
    /// the task fails as a tool error with no result.
    /// </returns>
    /// <remarks>EXE-001, EXE-006, EXE-020, EXE-030, EXE-031, EXE-032</remarks>
    public Task<ToolOutcome> InvokeAsync(
        ClaimedTask task,
        IProgress<string> status,
        ITaskInput input,
        CancellationToken cancellationToken);
}
