using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Protocol.Pipeline;

/// <summary>
/// Adds the filter that goes before the SDK's task filter, and the message filter of
/// <c>subscriptions/listen</c>.
/// </summary>
/// <remarks>PRO-014, PRO-070</remarks>
internal sealed class ReceivingFilterSetup(DurableTaskStore store, IServiceProvider services)
    : IConfigureOptions<McpServerOptions>
{
    public void Configure(McpServerOptions options)
    {
        options.Filters.Message.IncomingFilters.Add(TaskSubscriptionFilter.Apply);

#pragma warning disable MCPEXP002 // The SDK extensibility APIs; the version is pinned (DD-9).
        options.Filters.Request.CallToolWithAlternateFilters.Add(new ReceivingFilter(store, services).InvokeAsync);
#pragma warning restore MCPEXP002
    }
}
