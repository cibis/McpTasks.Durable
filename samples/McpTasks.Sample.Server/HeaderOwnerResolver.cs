using McpTasks.Durable.Hosting.Contracts;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace McpTasks.Sample.Server;

/// <summary>
/// Takes the owner from the <c>X-Sample-Owner</c> header. <b>Not authentication:</b> any caller can
/// claim to be anyone. Registered only when <c>Sample:TrustOwnerHeader</c> is true; a real server
/// authenticates its callers and keeps the default resolver, or resolves from verified claims.
/// </summary>
internal sealed class HeaderOwnerResolver(IHttpContextAccessor accessor) : IMcpTaskOwnerResolver
{
    private const string HeaderName = "X-Sample-Owner";

    public ValueTask<McpTaskOwner> ResolveOwnerAsync(MessageContext context, CancellationToken cancellationToken)
    {
        var owner = accessor.HttpContext?.Request.Headers[HeaderName].ToString();
        return string.IsNullOrWhiteSpace(owner)
            ? throw new McpProtocolException($"Send the header {HeaderName}.", McpErrorCode.InvalidRequest)
            : ValueTask.FromResult(new McpTaskOwner("sample-header", owner));
    }
}
