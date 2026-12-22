using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Protocol.Polling;

/// <summary>The per-owner bucket shared by <c>tasks/update</c> and <c>tasks/cancel</c>.</summary>
/// <remarks>PRO-078</remarks>
internal sealed class WriteRateLimiter(IOptions<DurableTasksOptions> options, TimeProvider timeProvider)
    : OwnerRateLimiter(options, timeProvider)
{
    protected override int Rate(DurableTasksOptions options) => options.WriteRateLimitPerSecond;

    protected override int Burst(DurableTasksOptions options) => options.WriteRateLimitBurst;
}
