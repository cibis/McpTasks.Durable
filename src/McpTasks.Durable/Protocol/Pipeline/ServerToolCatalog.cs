using McpTasks.Durable.ControlPlane.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Protocol.Pipeline;

/// <summary>
/// The tools of the server's tool collection: the ones a call may name and the instance may claim. The
/// options are resolved on first use, because building them must not depend on this class.
/// </summary>
/// <remarks>PRO-057, PRO-013, CTL-024</remarks>
internal sealed class ServerToolCatalog(IServiceProvider services) : ITaskToolCatalog
{
    public IReadOnlyCollection<string> ToolNames =>
        services.GetRequiredService<IOptions<McpServerOptions>>().Value.ToolCollection is { } tools
            ? [.. tools.PrimitiveNames]
            : [];
}
