using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Hosting.Health;

/// <summary>
/// Healthy while the instance is active, not fenced, not draining, and the database answered
/// recently. Capacity plays no part: admission handles load.
/// </summary>
/// <remarks>HST-021</remarks>
internal sealed class ReadinessHealthCheck(
    IInstanceState instance,
    IOptions<DurableTasksOptions> options,
    TimeProvider time) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var reason = NotReadyReason();

        return Task.FromResult(
            reason is null
                ? HealthCheckResult.Healthy()
                : new HealthCheckResult(context.Registration.FailureStatus, reason));
    }

    private string? NotReadyReason()
    {
        if (instance.IsDraining)
        {
            return "The instance is draining.";
        }

        if (instance.IsFenced)
        {
            return "The instance is fenced.";
        }

        if (!instance.IsActive)
        {
            return "The instance is not active.";
        }

        return DurableTasksHealthChecks.IsRecent(instance.DatabaseLastReachable, options.Value, time)
            ? null
            : "The database has not answered recently, or the signal broker is unreachable or not yet subscribed.";
    }
}
