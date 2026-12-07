using System.Buffers.Binary;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Protocol.Admission;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Protocol.Polling;

/// <summary>The <c>pollIntervalMs</c> of a task that has not ended.</summary>
/// <remarks>PRO-010, PRO-017, PRO-018</remarks>
internal sealed class PollIntervals(
    AdmissionEstimate estimate,
    IOptions<DurableTasksOptions> options,
    TimeProvider timeProvider)
{
    private const double Spread = 0.2;

    // The queued-task reads per second of the whole fleet that the advice aims at while the wait is unknown: what a
    // quarter of the wait gives at the envelope's 50 claims/s. It leaves room under LT-L3's 500/s for uneven seconds.
    private const double UnknownWaitReadsPerSecond = 200;

    private static readonly TimeSpan ShortRun = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MediumRun = TimeSpan.FromSeconds(60);

    /// <summary>The advised interval of a queued task, spread so that clients drift apart.</summary>
    /// <remarks>PRO-010, PRO-017, PRO-018</remarks>
    public long Queued(Guid taskId)
    {
        var settings = options.Value;
        var snapshot = estimate.Read();
        var advised = snapshot.EstimatedWait is { } wait
            ? wait / 4
            : TimeSpan.FromSeconds((snapshot.Statistics?.Depth ?? 0) / UnknownWaitReadsPerSecond);
        if (advised < settings.QueuedPollIntervalMin)
        {
            advised = settings.QueuedPollIntervalMin;
        }
        else if (advised > settings.QueuedPollIntervalMax)
        {
            advised = settings.QueuedPollIntervalMax;
        }

        var low = advised * (1 - Spread);
        if (low < settings.QueuedPollIntervalMin)
        {
            low = settings.QueuedPollIntervalMin;
        }

        var high = advised * (1 + Spread);
        if (high > settings.QueuedPollIntervalMax)
        {
            high = settings.QueuedPollIntervalMax;
        }

        if (high <= low)
        {
            return Milliseconds(advised);
        }

        // A random draw disperses too slowly in the narrow range at the maximum, where the backlog is deep.
        // The slot rule needs a range that stays the same from reply to reply, so it applies only there.
        return Milliseconds(advised < settings.QueuedPollIntervalMax
            ? low + ((high - low) * Random.Shared.NextDouble())
            : ToSlot(taskId, low, high));
    }

    /// <param name="runningTime">The time since the claim, measured on the database clock.</param>
    public long Running(TimeSpan runningTime)
    {
        var settings = options.Value;
        if (runningTime < ShortRun)
        {
            return Milliseconds(settings.ShortRunPollInterval);
        }

        return Milliseconds(
            runningTime <= MediumRun ? settings.MediumRunPollInterval : settings.LongRunPollInterval);
    }

    public long Waiting() => Milliseconds(options.Value.WaitingPollInterval);

    private static long Milliseconds(TimeSpan interval) => (long)interval.TotalMilliseconds;

    /// <summary>
    /// The interval from <paramref name="low"/> to <paramref name="high"/> that brings the next poll to the
    /// task's slot in a cycle of their mean, or as near to it as the range allows. The cycle is counted on
    /// this instance's clock; it is never compared with database time.
    /// </summary>
    /// <remarks>PRO-017</remarks>
    private TimeSpan ToSlot(Guid taskId, TimeSpan low, TimeSpan high)
    {
        Span<byte> id = stackalloc byte[16];
        taskId.TryWriteBytes(id, bigEndian: true, out _);
        var cycle = (low.Ticks + high.Ticks) / 2;
        var slot = (long)(BinaryPrimitives.ReadUInt32BigEndian(id[12..]) / (uint.MaxValue + 1.0) * cycle);
        var earliest = (timeProvider.GetUtcNow() - DateTimeOffset.UnixEpoch + low).Ticks;
        var ahead = (slot - (earliest % cycle) + cycle) % cycle;
        var interval = low.Ticks + ahead;
        if (interval <= high.Ticks)
        {
            return TimeSpan.FromTicks(interval);
        }

        // Out of reach: the end of the range that is nearer to a slot.
        return interval - high.Ticks < cycle - ahead ? high : low;
    }
}
