namespace McpTasks.SystemTests.Infrastructure;

/// <summary>
/// The one place where the harness starts the tools of a target (<c>docker</c>, <c>az</c>). Fakes record the
/// command lines in unit tests.
/// </summary>
public interface IProcessRunner
{
    public Task<CommandResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken);
}

/// <summary>Runs a real process through <see cref="CommandLine"/>.</summary>
public sealed class SystemProcessRunner : IProcessRunner
{
    public Task<CommandResult> RunAsync(
        string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken) =>
        CommandLine.RunAsync(fileName, arguments, null, timeout, cancellationToken);
}
