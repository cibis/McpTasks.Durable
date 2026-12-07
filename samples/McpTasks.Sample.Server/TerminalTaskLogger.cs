using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Sample.Server;

/// <summary>Logs each task this instance ends. Best effort, like every terminal callback.</summary>
internal sealed class TerminalTaskLogger(SampleInstance instance, ILogger<TerminalTaskLogger> logger)
    : IMcpTaskTerminalCallback
{
    public Task OnTaskEndedAsync(TerminalTaskContext context, CancellationToken cancellationToken)
    {
        logger.TaskEnded(
            context.TaskId.ToString("N"),
            context.ToolName,
            context.Status,
            context.Reason,
            instance.Name,
            context.InstanceId);
        return Task.CompletedTask;
    }
}
