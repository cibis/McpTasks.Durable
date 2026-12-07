namespace McpTasks.Durable.Protocol.Contracts;

/// <summary>The origins the check of the MCP endpoint lets through. Resolved through <c>IOptions</c>.</summary>
/// <remarks>PRO-060</remarks>
internal sealed class OriginCheckOptions
{
    /// <summary>
    /// The allowed values of the HTTP <c>Origin</c> header, each as a browser sends it
    /// (<c>scheme://host</c>, with <c>:port</c> unless it is the scheme's default). A request is
    /// compared with them as a whole, ignoring case; there are no wildcards. Empty by default: every
    /// request that has the header is refused.
    /// </summary>
    /// <remarks>PRO-060</remarks>
    public IList<string> AllowedOrigins { get; } = [];
}
