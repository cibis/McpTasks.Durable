using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

namespace McpTasks.Durable.Protocol.Pipeline;

/// <summary>Whether a request declares the tasks extension, and the error for one that does not.</summary>
/// <remarks>PRO-012, PRO-070</remarks>
internal static class TasksCapability
{
    private const string FirstTasksProtocolVersion = "2026-07-28";

    /// <summary>A request under an older protocol revision counts as not declaring it.</summary>
    /// <remarks>PRO-012</remarks>
    public static bool IsDeclared(JsonRpcRequest request)
    {
        if (string.CompareOrdinal(request.Context?.ProtocolVersion, FirstTasksProtocolVersion) < 0)
        {
            return false;
        }

        if (request.Context?.ClientCapabilities?.Extensions?.ContainsKey(TasksProtocol.ExtensionId) == true)
        {
            return true;
        }

        return request.Params is JsonObject parameters
            && parameters["_meta"] is JsonObject meta
            && meta["io.modelcontextprotocol/clientCapabilities"] is JsonObject capabilities
            && capabilities["extensions"] is JsonObject extensions
            && extensions.ContainsKey(TasksProtocol.ExtensionId);
    }

    /// <summary>The error <c>-32021</c>, naming the extension in <c>data.requiredCapabilities</c>.</summary>
    /// <remarks>PRO-012, PRO-070</remarks>
    public static MissingRequiredClientCapabilityException Missing() =>
        new(
            new ClientCapabilities
            {
                Extensions = new Dictionary<string, object> { [TasksProtocol.ExtensionId] = new JsonObject() },
            },
            $"The request requires the '{TasksProtocol.ExtensionId}' client extension capability.");
}
