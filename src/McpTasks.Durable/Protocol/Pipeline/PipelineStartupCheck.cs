using McpTasks.Durable.Protocol.Admission;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Server;

#pragma warning disable MCPEXP002 // The SDK extensibility APIs; the version is pinned (DD-9).

namespace McpTasks.Durable.Protocol.Pipeline;

/// <summary>
/// Stops startup unless the built server options have the task filters as the library registered
/// them. It runs before any hosted service starts.
/// </summary>
/// <remarks>PRO-014, PRO-016, HST-002</remarks>
internal sealed class PipelineStartupCheck(IServiceProvider services) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken)
    {
        var filters = services.GetRequiredService<IOptions<McpServerOptions>>().Value
            .Filters.Request.CallToolWithAlternateFilters;

        var sdk = typeof(IMcpTaskStore).Assembly;
        var sdkFilters = filters.Count(filter => filter.Method.Module.Assembly == sdk);
        if (sdkFilters > 1)
        {
            throw new InvalidOperationException(
                "The MCP server has more than one task filter of the SDK. WithDurableTasks already calls "
                + "WithTasks: remove your own WithTasks call.");
        }

        var ordered = Enumerable.Range(0, Math.Max(0, filters.Count - 2)).Any(index =>
            filters[index].Target is ReceivingFilter
            && filters[index + 1].Method.Module.Assembly == sdk
            && filters[index + 2].Target is CancellationFilter);
        if (!ordered)
        {
            throw new InvalidOperationException(
                "The tools/call filters of durable tasks are out of order: the library's receiving filter, "
                + "the SDK's task filter and the library's cancellation filter must be adjacent, in this "
                + "order. Do not call WithTasks yourself and do not insert a CallToolWithAlternateFilters "
                + "entry between the filters that WithDurableTasks registers.");
        }

        // Creating it sets the source of the estimated wait gauge.
        _ = services.GetRequiredService<AdmissionEstimate>();
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
