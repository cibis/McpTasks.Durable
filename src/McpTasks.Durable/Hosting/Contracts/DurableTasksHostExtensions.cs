using McpTasks.Durable.Hosting.PreStop;
using Microsoft.Extensions.Hosting;

namespace McpTasks.Durable.Hosting.Contracts;

/// <summary>The commands of a server with durable tasks.</summary>
/// <remarks>HST-035</remarks>
public static class DurableTasksHostExtensions
{
    /// <summary>
    /// Runs a server command, if the first argument names one. <c>migrate</c> applies the database
    /// schema. <c>prestop</c> asks the server already running on this machine to drain, then waits
    /// <see cref="DurableTasksOptions.PreStopDelaySeconds"/>. Neither starts the host. Failures are
    /// logged and give a non-zero exit code. Call it between building and running the host, and
    /// dispose the host before the process exits, so that the log is written out:
    /// <code>
    /// await using var app = builder.Build();
    /// if (await app.RunDurableTasksCommandAsync(args) is { } exitCode)
    /// {
    ///     return exitCode;
    /// }
    /// </code>
    /// </summary>
    /// <param name="host">The built host.</param>
    /// <param name="args">The arguments of the executable.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns>
    /// The exit code of the command, 0 on success; null when the first argument is neither
    /// <c>migrate</c> nor <c>prestop</c>, so that the caller starts the server.
    /// </returns>
    /// <remarks>HST-035, HST-036, HST-033</remarks>
    public static Task<int?> RunDurableTasksCommandAsync(
        this IHost host,
        string[] args,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(args);

        return ServerCommands.RunAsync(host, args, cancellationToken);
    }
}
