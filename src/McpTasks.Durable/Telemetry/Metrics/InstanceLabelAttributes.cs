using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.Telemetry.Metrics;

/// <summary>The instance labels as attributes of the meter and the activity source.</summary>
/// <remarks>TEL-008, HST-032</remarks>
internal static class InstanceLabelAttributes
{
    /// <summary>A copy of the labels under their own keys; null when none is configured.</summary>
    /// <remarks>TEL-008</remarks>
    public static KeyValuePair<string, object?>[]? From(DurableTasksOptions options) =>
        options.InstanceLabels.Count == 0
            ? null
            : [.. options.InstanceLabels.Select(label => KeyValuePair.Create(label.Key, (object?)label.Value))];
}
