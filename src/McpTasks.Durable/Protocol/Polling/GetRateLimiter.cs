using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Protocol.Polling;

/// <summary>The per-owner bucket of <c>tasks/get</c>.</summary>
/// <remarks>PRO-011</remarks>
internal sealed class GetRateLimiter(IOptions<DurableTasksOptions> options, TimeProvider timeProvider)
    : OwnerRateLimiter(options, timeProvider)
{
    protected override int Rate(DurableTasksOptions options) => options.GetRateLimitPerSecond;

    protected override int Burst(DurableTasksOptions options) => options.GetRateLimitBurst;
}
