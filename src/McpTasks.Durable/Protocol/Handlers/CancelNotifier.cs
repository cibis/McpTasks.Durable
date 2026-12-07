using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Protocol.Pipeline;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.Protocol.Handlers;

/// <summary>
/// Runs the terminal callback of a task this instance cancelled, if one is registered, without making
/// the caller wait.
/// </summary>
/// <remarks>PRO-043, HST-031</remarks>
internal sealed class CancelNotifier(
    IServiceScopeFactory scopes,
    ITaskStorageProvider storage,
    ITaskStatements statements,
    IInstanceState instance,
    ILogger<CancelNotifier> logger)
{
    public void Notify(Guid taskId)
    {
        var instanceId = instance.InstanceId;

        // The callback outlives the request, so it must not inherit the request's ambient state.
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(() => NotifyAsync(taskId, instanceId));
        }
    }

    private async Task NotifyAsync(Guid taskId, Guid instanceId)
    {
        try
        {
            var scope = scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                if (scope.ServiceProvider.GetService<IMcpTaskTerminalCallback>() is not { } callback)
                {
                    return;
                }

                EndedTaskSummary? ended;
                var connection = await storage
                    .OpenConnectionAsync(ConnectionPlane.Data, CancellationToken.None)
                    .ConfigureAwait(false);
                await using (connection.ConfigureAwait(false))
                {
                    ended = await statements
                        .ReadEndedTaskAsync(connection, taskId, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                if (ended is null)
                {
                    return;
                }

                await callback
                    .OnTaskEndedAsync(
                        new TerminalTaskContext
                        {
                            TaskId = taskId,
                            Owner = new McpTaskOwner(ended.OwnerIssuer, ended.OwnerSubject),
                            ToolName = ended.ToolName,
                            Status = TaskTerminalStatus.Cancelled,
                            Reason = TaskTerminalReason.None,
                            QueuedDuration = ended.QueuedDuration,
                            RunDuration = ended.RunDuration,
                            EndedAt = ended.EndedAt,
                            InstanceId = instanceId,
                        },
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            logger.TerminalCallbackFailed(taskId, exception);
        }
    }
}
