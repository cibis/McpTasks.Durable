using System.Diagnostics.CodeAnalysis;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.ControlPlane.InstanceLoop;

/// <summary>
/// Holds the latest admission statistics and supplies the queue gauges. In polling mode the loop
/// refreshes them every interval; in broker mode a read of stale statistics asks the coordinator for
/// a refresh (on demand), and the gauges never do.
/// </summary>
/// <remarks>CTL-028, CTL-068</remarks>
internal sealed class AdmissionStatistics : IAdmissionStatisticsSource
{
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _interval;
    private volatile Reading? _latest;
    private Action? _request;
    private int _requested;

    public AdmissionStatistics(TimeProvider timeProvider, IMcpTasksMetrics metrics, IOptions<DurableTasksOptions> options)
    {
        _timeProvider = timeProvider;
        _interval = options.Value.AdmissionStatisticsInterval;
        metrics.ObserveQueue(() => _latest?.Statistics);
    }

    /// <summary>A refresh was asked for since the last <see cref="TakeRequest"/>.</summary>
    /// <remarks>CTL-068</remarks>
    public bool IsRequested => Volatile.Read(ref _requested) == 1;

    /// <summary>No statistics yet, or the latest are at least the refresh interval old.</summary>
    /// <remarks>CTL-068</remarks>
    public bool IsStale => _latest is not { } latest || _timeProvider.GetElapsedTime(latest.StartedAt) >= _interval;

    /// <summary>
    /// Switches to on-demand refresh (broker mode): <paramref name="request"/> is called, at most once
    /// until <see cref="TakeRequest"/>, when <see cref="TryGetLatest"/> finds the statistics stale. It
    /// must not block.
    /// </summary>
    /// <remarks>CTL-068</remarks>
    public void RefreshOnDemand(Action request) => Volatile.Write(ref _request, request);

    /// <summary>Whether a refresh was asked for; clears the request.</summary>
    /// <remarks>CTL-068</remarks>
    public bool TakeRequest() => Interlocked.Exchange(ref _requested, 0) == 1;

    /// <summary>Keeps the result of a refresh that started at <paramref name="startedAt"/>.</summary>
    public void Publish(QueueStatistics statistics, long startedAt) => _latest = new Reading(statistics, startedAt);

    public bool TryGetLatest([NotNullWhen(true)] out QueueStatistics? statistics, out TimeSpan age)
    {
        // Never waits for the refresh: the caller gets what is there (CTL-068).
        if (Volatile.Read(ref _request) is { } request && IsStale && Interlocked.Exchange(ref _requested, 1) == 0)
        {
            request();
        }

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
