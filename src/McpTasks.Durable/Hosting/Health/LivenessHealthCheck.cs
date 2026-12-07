using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Hosting.Health;

/// <summary>
/// Healthy while the heartbeat thread ticks, whether or not the database answers. Reads memory
/// only: a database outage must never restart processes.
/// </summary>
/// <remarks>HST-020</remarks>
internal sealed class LivenessHealthCheck(
    IInstanceState instance,
    IOptions<DurableTasksOptions> options,
    TimeProvider time) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(
            DurableTasksHealthChecks.IsRecent(instance.HeartbeatThreadLastTick, options.Value, time)
                ? HealthCheckResult.Healthy()
                : new HealthCheckResult(
                    context.Registration.FailureStatus,
                    "The heartbeat thread has not ticked recently."));
}
