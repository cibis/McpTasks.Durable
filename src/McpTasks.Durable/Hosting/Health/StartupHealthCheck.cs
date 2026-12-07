using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Registration;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace McpTasks.Durable.Hosting.Health;

/// <summary>
/// Healthy once the startup checks have passed and the instance row has been inserted. Neither turns
/// back, so a later fence or drain does not change the result.
/// </summary>
/// <remarks>HST-022, HST-024</remarks>
internal sealed class StartupHealthCheck(StartupState state, IInstanceState instance) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(
            state.ChecksPassed && instance.InstanceId != Guid.Empty
                ? HealthCheckResult.Healthy()
                : new HealthCheckResult(
                    context.Registration.FailureStatus,
                    "The startup check has not passed or the instance has not registered yet."));
}
