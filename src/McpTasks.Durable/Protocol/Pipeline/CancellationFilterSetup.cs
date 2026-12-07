using McpTasks.Durable.Protocol.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Server;

#pragma warning disable MCPEXP002 // The SDK extensibility APIs; the version is pinned (DD-9).

namespace McpTasks.Durable.Protocol.Pipeline;

/// <summary>
/// Runs after the SDK's <c>WithTasks</c> setup: adds the filter that goes after the SDK's task filter,
/// and gives the store the client request behind each <c>tasks/*</c> call, from which it takes the
/// owner.
/// </summary>
/// <remarks>PRO-014, PRO-021, PRO-053</remarks>
internal sealed class CancellationFilterSetup(DurableTaskStore store, IServiceProvider services)
    : IConfigureOptions<McpServerOptions>
{
    public void Configure(McpServerOptions options)
    {
        options.Filters.Request.CallToolWithAlternateFilters.Add(new CancellationFilter(store).InvokeAsync);

        var handlers = options.RequestHandlers;
        if (handlers is null)
        {
            return;
        }

        for (var index = 0; index < handlers.Count; index++)
        {
            var handler = handlers[index];
            if (handler.Method is not (TasksProtocol.MethodTasksGet
                    or TasksProtocol.MethodTasksUpdate
                    or TasksProtocol.MethodTasksCancel))
            {
                continue;
            }

            var inner = handler.Handler;
            handlers[index] = new McpServerRequestHandler
            {
                Method = handler.Method,
                RoutingNameParameter = handler.RoutingNameParameter,
                Handler = async (request, cancellationToken) =>
                {
                    store.ClientRequest = new ClientRequest(request, services.GetRequiredService<TaskRequests>());
                    return await inner(request, cancellationToken).ConfigureAwait(false);
                },
            };
        }
    }
}
