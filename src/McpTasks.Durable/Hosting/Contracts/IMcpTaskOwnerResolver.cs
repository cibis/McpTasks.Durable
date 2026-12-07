using ModelContextProtocol.Server;

namespace McpTasks.Durable.Hosting.Contracts;

/// <summary>
/// Decides the owner of a request. The default is the token's issuer and subject, and it refuses a
/// request that lacks either; one registration replaces it, for example to scope tasks by tenant or
/// to serve unauthenticated callers.
/// </summary>
/// <remarks>HST-030, HST-038</remarks>
public interface IMcpTaskOwnerResolver
{
    /// <summary>Returns the owner of the request in <paramref name="context"/>.</summary>
    /// <param name="context">The MCP request context.</param>
    /// <param name="cancellationToken">Cancels the resolution.</param>
    /// <returns>The owner.</returns>
    /// <remarks>HST-030</remarks>
    public ValueTask<McpTaskOwner> ResolveOwnerAsync(MessageContext context, CancellationToken cancellationToken);
}
