using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Protocol.Pipeline;

/// <summary>
/// Asks the owner resolver who a client request belongs to. Its exceptions are not caught.
/// </summary>
/// <remarks>PRO-015, HST-030</remarks>
internal static class RequestOwners
{
    public static ValueTask<McpTaskOwner> ResolveAsync(
        MessageContext context,
        IServiceProvider services,
        CancellationToken cancellationToken) =>
        (context.Services ?? services)
            .GetRequiredService<IMcpTaskOwnerResolver>()
            .ResolveOwnerAsync(context, cancellationToken);
}
