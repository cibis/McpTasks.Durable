using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Protocol.Admission;

/// <summary>The estimated queue wait: queue depth divided by the fleet's drain rate.</summary>
/// <remarks>PRO-004, PRO-016</remarks>
internal sealed class AdmissionEstimate
{
    private const double DrainWindowSeconds = 900;
    private const int MinRetryAfterSeconds = 5;
    private const int MaxRetryAfterSeconds = 60;

    private readonly IAdmissionStatisticsSource _source;
    private readonly IOptions<DurableTasksOptions> _options;

    public AdmissionEstimate(
        IAdmissionStatisticsSource source,
        IOptions<DurableTasksOptions> options,
        IMcpTasksMetrics metrics)
    {
        _source = source;
        _options = options;
        metrics.ObserveEstimatedWait(() => Read().EstimatedWait);
    }

    /// <summary>The latest statistics, whatever their age. Never blocks.</summary>
    /// <remarks>PRO-004, PRO-005</remarks>
    public AdmissionSnapshot Read()
    {
        if (!_source.TryGetLatest(out var statistics, out _))
        {
            return default;
        }

        // Without a single claim there is no rate to divide by.
        if (statistics.ClaimsInWindow < _options.Value.AdmissionMinClaims || statistics.Claims15mSum <= 0)
        {
            return new AdmissionSnapshot(statistics, null);
        }

        var seconds = statistics.Depth * DrainWindowSeconds / statistics.Claims15mSum;
        return new AdmissionSnapshot(statistics, TimeSpan.FromSeconds(seconds));
    }

    /// <summary>A tenth of the estimated wait, 5 to 60 seconds; 5 while it is unknown.</summary>
    /// <remarks>PRO-006</remarks>
    public static int RetryAfterSeconds(TimeSpan? estimatedWait) =>
        estimatedWait is { } wait
            ? (int)Math.Clamp(Math.Ceiling(wait.TotalSeconds / 10), MinRetryAfterSeconds, MaxRetryAfterSeconds)
            : MinRetryAfterSeconds;
}
