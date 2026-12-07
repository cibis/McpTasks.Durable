using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Hosting.Registration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Hosting.Health;

/// <summary>The three health checks. Their names and tags are the contract.</summary>
/// <remarks>HST-024</remarks>
internal static class DurableTasksHealthChecks
{
    public static void AddDurableTasksChecks(this IHealthChecksBuilder builder)
    {
        Add(builder, "mcptasks-live", "live", static services => new LivenessHealthCheck(
            services.GetRequiredService<IInstanceState>(),
            services.GetRequiredService<IOptions<DurableTasksOptions>>(),
            services.GetRequiredService<TimeProvider>()));

        Add(builder, "mcptasks-ready", "ready", static services => new ReadinessHealthCheck(
            services.GetRequiredService<IInstanceState>(),
            services.GetRequiredService<IOptions<DurableTasksOptions>>(),
            services.GetRequiredService<TimeProvider>()));

        Add(builder, "mcptasks-startup", "startup", static services => new StartupHealthCheck(
            services.GetRequiredService<StartupState>(),
            services.GetRequiredService<IInstanceState>()));
    }

    /// <summary>
    /// Whether <paramref name="timestamp"/> lies within the last three heartbeat intervals.
    /// </summary>
    /// <remarks>HST-020, HST-021</remarks>
    public static bool IsRecent(long? timestamp, DurableTasksOptions options, TimeProvider time) =>
        timestamp is { } value
        && time.GetElapsedTime(value) <= TimeSpan.FromSeconds(3L * options.HeartbeatIntervalSeconds);

    private static void Add(
        IHealthChecksBuilder builder,
        string name,
        string tag,
        Func<IServiceProvider, IHealthCheck> factory) =>
        builder.Add(new HealthCheckRegistration(name, factory, HealthStatus.Unhealthy, [tag]));
}
