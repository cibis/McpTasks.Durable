using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Protocol.Pipeline;

/// <summary>
/// Refuses a <c>subscriptions/listen</c> that asks for task status notifications without declaring the
/// tasks extension. Every other message passes unchanged.
/// </summary>
/// <remarks>
/// A message filter, because the SDK's type of the notification filter has no <c>taskIds</c>: only the
/// raw parameters still hold them. The SDK has refused older protocol revisions before it runs.
/// <para>PRO-070</para>
/// </remarks>
internal static class TaskSubscriptionFilter
{
    /// <remarks>PRO-070</remarks>
    public static McpMessageHandler Apply(McpMessageHandler next) =>
        (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.SubscriptionsListen } request
                && AsksForTaskStatus(request)
                && !TasksCapability.IsDeclared(request))
            {
                throw TasksCapability.Missing();
            }

            return next(context, cancellationToken);
        };

    // An empty list asks for no notification.
    private static bool AsksForTaskStatus(JsonRpcRequest request) =>
        request.Params is JsonObject parameters
        && parameters["notifications"] is JsonObject notifications
        && notifications["taskIds"] is { } taskIds
        && taskIds is not JsonArray { Count: 0 };
}
