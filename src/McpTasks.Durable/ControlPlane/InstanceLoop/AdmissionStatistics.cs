using System.Diagnostics.CodeAnalysis;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;

namespace McpTasks.Durable.ControlPlane.InstanceLoop;

/// <summary>Holds the latest admission statistics and supplies the queue gauges.</summary>
/// <remarks>CTL-028</remarks>
internal sealed class AdmissionStatistics : IAdmissionStatisticsSource
{
    private readonly TimeProvider _timeProvider;
    private volatile Reading? _latest;

    public AdmissionStatistics(TimeProvider timeProvider, IMcpTasksMetrics metrics)
    {
        _timeProvider = timeProvider;
        metrics.ObserveQueue(() => _latest?.Statistics);
    }

    /// <summary>Keeps the result of a refresh that started at <paramref name="startedAt"/>.</summary>
    public void Publish(QueueStatistics statistics, long startedAt) => _latest = new Reading(statistics, startedAt);

    public bool TryGetLatest([NotNullWhen(true)] out QueueStatistics? statistics, out TimeSpan age)
    {
        if (_latest is not { } latest)
        {
            statistics = null;
            age = TimeSpan.Zero;
            return false;
        }

        statistics = latest.Statistics;
        age = _timeProvider.GetElapsedTime(latest.StartedAt);
        return true;
    }

    private sealed record Reading(QueueStatistics Statistics, long StartedAt);
}
