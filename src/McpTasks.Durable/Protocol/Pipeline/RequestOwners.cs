using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Protocol.Pipeline;

/// <summary>
/// Asks the owner resolver who a client request belongs to. Its exceptions are not caught. An owner
/// whose issuer or subject is too long is refused like a missing one.
/// </summary>
/// <remarks>PRO-015, PRO-083, HST-030</remarks>
internal static class RequestOwners
{
    public static async ValueTask<McpTaskOwner> ResolveAsync(
        MessageContext context,
        IServiceProvider services,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var owner = await (context.Services ?? services)
            .GetRequiredService<IMcpTaskOwnerResolver>()
            .ResolveOwnerAsync(context, cancellationToken)
            .ConfigureAwait(false);
        if (owner.Issuer.Length > ProtocolLimits.OwnerPartMaxLength
            || owner.Subject.Length > ProtocolLimits.OwnerPartMaxLength)
        {
            logger.OwnerTooLong();
            throw new McpProtocolException(
                "The request has no usable owner: the issuer or the subject is too long.",
                McpErrorCode.InvalidRequest);
        }

        return owner;
    }
}
