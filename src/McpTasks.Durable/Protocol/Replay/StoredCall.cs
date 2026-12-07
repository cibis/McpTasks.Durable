using System.Text.Json.Nodes;
using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.Protocol.Replay;

/// <summary>A decrypted stored request.</summary>
/// <param name="Owner">The task's owner.</param>
/// <param name="Params">The <c>tools/call</c> parameters, detached from any other node.</param>
/// <remarks>PRO-009</remarks>
internal sealed record StoredCall(McpTaskOwner Owner, JsonObject Params);
