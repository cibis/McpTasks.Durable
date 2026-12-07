using McpTasks.Durable.Protocol.Admission;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

#pragma warning disable MCPEXP002 // The SDK extensibility APIs; the version is pinned (DD-9).

namespace McpTasks.Durable.Protocol.Pipeline;

/// <summary>
/// The first library filter: it turns a client's call into a queued task without calling the rest of
/// the pipeline, and lets the replayed call of a claimed task through.
/// </summary>
/// <remarks>PRO-001, PRO-015, PRO-050</remarks>
internal sealed class ReceivingFilter(DurableTaskStore store, IServiceProvider services)
{
    public async ValueTask<ResultOrAlternate<CallToolResult>> InvokeAsync(
        RequestContext<CallToolRequestParams> request,
        McpRequestHandler<CallToolRequestParams, ResultOrAlternate<CallToolResult>> next,
        CancellationToken cancellationToken)
    {
        // Matched by the request object, which only the invoker can bind: a client cannot forge it.
        if (store.RunOf(request.JsonRpcRequest) is { } run)
        {
            store.CurrentRun = run;
            run.ClientCapabilities = request.JsonRpcRequest.Context?.ClientCapabilities;
            return await next(request, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return await services.GetRequiredService<TaskAdmission>()
                .ReceiveAsync(request, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (McpProtocolException)
        {
            throw;
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Left as it is, the SDK would report this as the tool's own error result.
            services.GetRequiredService<ILogger<ReceivingFilter>>().CallFailed(exception);
            throw new McpProtocolException(
                "The server could not accept the call.", exception, McpErrorCode.InternalError);
        }
    }
}
