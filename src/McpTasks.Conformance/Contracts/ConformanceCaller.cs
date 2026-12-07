using System.Security.Claims;
using McpTasks.Durable.Hosting.Contracts;
using ModelContextProtocol.Server;

namespace McpTasks.Conformance;

/// <summary>The identity the suite gives to each of its MCP clients.</summary>
public static class ConformanceCaller
{
    internal const string IssuerClaim = "iss";
    internal const string SubjectClaim = "sub";

    /// <summary>Returns the caller the suite named for the client that sent this request.</summary>
    /// <param name="context">The context of a request received by a server the suite built.</param>
    /// <exception cref="InvalidOperationException">The request carries no caller named by the suite.</exception>
    public static McpTaskOwner Of(MessageContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        ClaimsPrincipal? user = context.User;
        var issuer = user?.FindFirst(IssuerClaim)?.Value;
        var subject = user?.FindFirst(SubjectClaim)?.Value;
        if (string.IsNullOrEmpty(issuer) || string.IsNullOrEmpty(subject))
        {
            throw new InvalidOperationException("The request carries no caller named by the conformance suite.");
        }

        return new McpTaskOwner(issuer, subject);
    }
}
