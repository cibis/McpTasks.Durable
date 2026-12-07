using McpTasks.Durable.Protocol.Handlers;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Protocol.Pipeline;

/// <summary>
/// A client's <c>tasks/*</c> request being handled. The SDK's store interface has no request
/// parameter, so the store keeps it for the execution flow of the handler.
/// </summary>
/// <remarks>PRO-021, HST-030</remarks>
internal sealed record ClientRequest(MessageContext Context, TaskRequests Handlers);
