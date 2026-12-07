using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Protocol.Pipeline;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Protocol.Replay;

/// <summary>
/// Runs a claimed task by sending its stored call to an in-process MCP server of its own, with the
/// server's root options. Returns only when the tool has ended.
/// </summary>
/// <remarks>PRO-050, PRO-051, PRO-052, PRO-053, PRO-055, PRO-056, EXE-031</remarks>
internal sealed class ReplayToolInvoker(
    IServiceProvider services,
    DurableTaskStore store,
    RequestCipher cipher,
    ILoggerFactory loggerFactory) : ITaskToolInvoker
{
    private const string IssuerClaim = "iss";
    private const string SubjectClaim = "sub";
    private const string AuthenticationType = "McpTasks";

    public async Task<ToolOutcome> InvokeAsync(
        ClaimedTask task,
        IProgress<string> status,
        ITaskInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);

        // The run is never part of a client's request, whatever flow it was started from.
        store.ClientRequest = null;

        var call = await cipher.DecryptAsync(task, cancellationToken).ConfigureAwait(false);
        var run = new ReplayRun(
            TaskIds.ToWire(task.TaskId),
            input,
            loggerFactory.CreateLogger<ReplayToolInvoker>(),
            cancellationToken);
        var options = services.GetRequiredService<IOptions<McpServerOptions>>().Value;
        var transport = new ReplayTransport(status);
        var request = CreateRequest(run, call, transport);

        store.Add(run, request);
        try
        {
            var server = McpServer.Create(transport, options, loggerFactory, services);
            await using (server.ConfigureAwait(false))
            {
                try
                {
                    var serving = server.RunAsync(CancellationToken.None);
                    transport.Send(request);

                    if (await Task.WhenAny(transport.Reply, serving).ConfigureAwait(false) != transport.Reply
                        && !transport.Reply.IsCompleted)
                    {
                        await serving.ConfigureAwait(false);
                        throw new InvalidOperationException("The in-process server stopped without a reply.");
                    }

                    var reply = await transport.Reply.ConfigureAwait(false);
                    return await OutcomeAsync(run, reply).ConfigureAwait(false);
                }
                finally
                {
                    transport.Complete();
                }
            }
        }
        finally
        {
            store.Remove(run);
        }
    }

    private static JsonRpcRequest CreateRequest(ReplayRun run, StoredCall call, ReplayTransport transport)
    {
        if (call.Params["_meta"] is not JsonObject meta)
        {
            call.Params["_meta"] = meta = [];
        }

        // Replaces the client's token: progress of this run goes to the task, not to the client.
        meta["progressToken"] = run.TaskId;

        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(IssuerClaim, call.Owner.Issuer), new Claim(SubjectClaim, call.Owner.Subject)],
            AuthenticationType));

        return new JsonRpcRequest
        {
            Id = new RequestId(1),
            Method = RequestMethods.ToolsCall,
            Params = call.Params,
            Context = new JsonRpcMessageContext { User = user, RelatedTransport = transport },
        };
    }

    private static async Task<ToolOutcome> OutcomeAsync(ReplayRun run, JsonRpcMessage reply)
    {
        if (reply is JsonRpcError error)
        {
            run.Token.ThrowIfCancellationRequested();
            return new ToolOutcome(
                JsonSerializer.SerializeToUtf8Bytes(error.Error, McpJsonUtilities.DefaultOptions), Failed: true);
        }

        var result = ((JsonRpcResponse)reply).Result;
        if (!IsTask(result))
        {
            // A filter of the host answered the call itself.
            run.Token.ThrowIfCancellationRequested();
            return new ToolOutcome(JsonSerializer.SerializeToUtf8Bytes(result, McpJsonUtilities.DefaultOptions));
        }

        if (!run.Created)
        {
            throw new InvalidOperationException("The call returned a task that is not the claimed one.");
        }

        var outcome = await run.Outcome.ConfigureAwait(false);
        run.Token.ThrowIfCancellationRequested();
        return outcome.Kind switch
        {
            ReplayOutcomeKind.Completed => new ToolOutcome(outcome.Payload),
            ReplayOutcomeKind.Failed => new ToolOutcome(outcome.Payload, Failed: true),
            _ => throw new InvalidOperationException("The run ended as cancelled without being asked to."),
        };
    }

    private static bool IsTask(JsonNode? result) =>
        result is JsonObject value
        && value["resultType"] is JsonValue type
        && type.TryGetValue<string>(out var text)
        && text == "task";
}
