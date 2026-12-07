using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

#pragma warning disable MCPEXP002 // The SDK extensibility APIs; the version is pinned (DD-9).

namespace McpTasks.Durable.Protocol.Pipeline;

/// <summary>
/// The second library filter, after the SDK's task filter: the tool of a replayed run gets a token
/// that is also cancelled with the invoker's token.
/// </summary>
/// <remarks>PRO-053</remarks>
internal sealed class CancellationFilter(DurableTaskStore store)
{
    public async ValueTask<ResultOrAlternate<CallToolResult>> InvokeAsync(
        RequestContext<CallToolRequestParams> request,
        McpRequestHandler<CallToolRequestParams, ResultOrAlternate<CallToolResult>> next,
        CancellationToken cancellationToken)
    {
        if (store.RunOf(request.JsonRpcRequest) is not { } run)
        {
            return await next(request, cancellationToken).ConfigureAwait(false);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, run.Token);
        return await next(request, linked.Token).ConfigureAwait(false);
    }
}
