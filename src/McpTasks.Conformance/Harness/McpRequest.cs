using System.Text.Json.Nodes;

namespace McpTasks.Conformance.Harness;

/// <summary>
/// One MCP request before it is sent: the JSON-RPC message and the headers the transport mirrors from it.
/// <see cref="McpConnection"/> builds a well-formed one; a test of the transport rules changes it.
/// </summary>
internal sealed record McpRequest(JsonObject Body, Dictionary<string, string> Headers)
{
    public const string VersionHeader = "MCP-Protocol-Version";
    public const string MethodHeader = "Mcp-Method";
    public const string NameHeader = "Mcp-Name";

    public const string VersionKey = "io.modelcontextprotocol/protocolVersion";
    public const string ClientInfoKey = "io.modelcontextprotocol/clientInfo";
    public const string CapabilitiesKey = "io.modelcontextprotocol/clientCapabilities";

    public JsonObject Parameters => Body["params"]!.AsObject();

    public JsonObject Meta => Parameters["_meta"]!.AsObject();
}
