using McpTasks.Durable.Telemetry.Metrics;
using McpTasks.Durable.Telemetry.Tracing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace McpTasks.Durable.Telemetry.Contracts;

/// <summary>The registration entry point of Telemetry.</summary>
/// <remarks>HST-001</remarks>
internal static class TelemetryServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IMcpTasksMetrics"/> and <see cref="IMcpTasksTracing"/> as singletons,
    /// <c>IMeterFactory</c>, and the hosted service that reads the storage diagnostics. Calling again
    /// changes nothing. The caller has nothing else to register: instance labels come from
    /// <c>IOptions&lt;DurableTasksOptions&gt;</c>; the hosted service uses
    /// <c>ITaskStorageProvider</c> and <c>TimeProvider</c> if they are registered, and without a
    /// provider does nothing.
    /// </summary>
    /// <remarks>TEL-001, TEL-007, TEL-008, TEL-011, HST-001</remarks>
    public static IServiceCollection AddMcpTasksTelemetry(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddMetrics();
        services.AddLogging();
        services.TryAddSingleton<IMcpTasksMetrics, McpTasksMetrics>();
        services.TryAddSingleton<IMcpTasksTracing, McpTasksTracing>();
        services.AddHostedService<StorageDiagnosticsReader>();
        return services;
    }
}
