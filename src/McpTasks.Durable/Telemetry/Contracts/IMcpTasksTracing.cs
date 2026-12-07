using System.Diagnostics;

namespace McpTasks.Durable.Telemetry.Contracts;

/// <summary>The only source of traces. The span model is open (TEL-010).</summary>
/// <remarks>TEL-001</remarks>
internal interface IMcpTasksTracing
{
    /// <summary>The one <see cref="System.Diagnostics.ActivitySource"/>.</summary>
    /// <remarks>TEL-001</remarks>
    public ActivitySource ActivitySource { get; }
}
