using System.Security.Claims;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Hosting.Registration;

/// <summary>
/// The owner by the options: the token's issuer and subject (default), the issuer and the value of one
/// claim (<c>OwnerBy</c>), or one fixed owner for every caller (<c>OwnerShared</c>). A request that lacks
/// what the first two need is refused.
/// </summary>
/// <remarks>HST-030, HST-038, HST-042</remarks>
internal sealed class DefaultTaskOwnerResolver(IOptions<DurableTasksOptions> options) : IMcpTaskOwnerResolver
{
    internal const string SharedIssuer = "mcptasks:shared";

    private const string IssuerClaim = "iss";
    private const string SubjectClaim = "sub";

    public ValueTask<McpTaskOwner> ResolveOwnerAsync(MessageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var value = options.Value;

        if (value.SharedOwnerName is { } shared)
        {
            return ValueTask.FromResult(new McpTaskOwner(SharedIssuer, shared));
        }

        if (context.User is { Identity.IsAuthenticated: true } user)
        {
            var issuer = user.FindFirst(IssuerClaim)?.Value;

            // ASP.NET Core maps "sub" to the name identifier claim.
            var subject = value.OwnerClaimType is { } claim
                ? user.FindFirst(claim)?.Value
                : (user.FindFirst(SubjectClaim) ?? user.FindFirst(ClaimTypes.NameIdentifier))?.Value;

            if (!string.IsNullOrEmpty(issuer) && !string.IsNullOrEmpty(subject))
            {
                return ValueTask.FromResult(new McpTaskOwner(issuer, subject));
            }
        }

        var needs = value.OwnerClaimType is { } c
            ? $"an authenticated token issuer and a '{c}' claim"
            : "an authenticated token issuer and subject";

        throw new McpProtocolException(
            $"The request has no {needs}, so its task would have no owner. Authenticate the request, " +
            "set DurableTasksOptions.OwnerBy or OwnerShared, or register an IMcpTaskOwnerResolver.",
            McpErrorCode.InvalidRequest);
    }
}
