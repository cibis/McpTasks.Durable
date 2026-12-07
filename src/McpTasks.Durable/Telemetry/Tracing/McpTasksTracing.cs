using System.Diagnostics;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using McpTasks.Durable.Telemetry.Metrics;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Telemetry.Tracing;

/// <summary>Owns the one <see cref="System.Diagnostics.ActivitySource"/>. Register as a singleton.</summary>
/// <remarks>TEL-001, TEL-008</remarks>
internal sealed class McpTasksTracing(IOptions<DurableTasksOptions> options) : IMcpTasksTracing, IDisposable
{
    /// <inheritdoc />
    public ActivitySource ActivitySource { get; } = new(
        McpTasksTelemetry.ActivitySourceName,
        version: "",
        tags: InstanceLabelAttributes.From(options.Value));

    /// <inheritdoc />
    public void Dispose() => ActivitySource.Dispose();
}
