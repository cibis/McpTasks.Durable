using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.Tests.Fakes;

/// <summary>Records each ended task; <see cref="OnEnded"/> may stay incomplete or throw.</summary>
internal sealed class FakeTerminalCallback(CallLog log) : IMcpTaskTerminalCallback
{
    public Func<TerminalTaskContext, Task> OnEnded { get; set; } = static _ => Task.CompletedTask;

    public IReadOnlyList<TerminalTaskContext> Contexts =>
        [.. log.Of(Calls.TerminalCallback).Select(c => c.Argument<TerminalTaskContext>(0))];

    public Task OnTaskEndedAsync(TerminalTaskContext context, CancellationToken cancellationToken)
    {
        log.Record(Calls.TerminalCallback, context);
        return OnEnded(context);
    }
}
