using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Protocol.Polling;

/// <summary>
/// One token bucket for each owner on this instance. A bucket that has filled up again is the same
/// as none, so such buckets are dropped.
/// </summary>
/// <remarks>PRO-011, PRO-078</remarks>
internal abstract class OwnerRateLimiter(IOptions<DurableTasksOptions> options, TimeProvider timeProvider)
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private readonly Dictionary<McpTaskOwner, Bucket> _buckets = [];
    private long _sweptAt = timeProvider.GetTimestamp();

    /// <summary>The sustained rate, in calls per second.</summary>
    protected abstract int Rate(DurableTasksOptions options);

    /// <summary>The burst, in calls.</summary>
    protected abstract int Burst(DurableTasksOptions options);

    /// <summary>Takes a token of <paramref name="owner"/> if there is one.</summary>
    /// <param name="owner">Who is asking.</param>
    /// <param name="retryAfterSeconds">
    /// When refused, the time until a token is available, rounded up, at least 1; otherwise zero.
    /// </param>
    public bool TryAcquire(McpTaskOwner owner, out int retryAfterSeconds)
    {
        var settings = options.Value;
        double rate = Rate(settings);
        double burst = Burst(settings);

        lock (_gate)
        {
            var now = timeProvider.GetTimestamp();
            Sweep(now, rate, burst);

            var tokens = _buckets.TryGetValue(owner, out var bucket) ? Refill(bucket, now, rate, burst) : burst;
            var allowed = tokens >= 1;
            if (allowed)
            {
                tokens--;
                retryAfterSeconds = 0;
            }
            else
            {
                retryAfterSeconds = (int)Math.Max(1, Math.Ceiling((1 - tokens) / rate));
            }

            _buckets[owner] = new Bucket(tokens, now);
            return allowed;
        }
    }

    private double Refill(Bucket bucket, long now, double rate, double burst) =>
        Math.Min(burst, bucket.Tokens + (timeProvider.GetElapsedTime(bucket.At, now).TotalSeconds * rate));

    private void Sweep(long now, double rate, double burst)
    {
        if (timeProvider.GetElapsedTime(_sweptAt, now) < SweepInterval)
        {
            return;
        }

        _sweptAt = now;
        foreach (var (owner, bucket) in _buckets)
        {
            if (Refill(bucket, now, rate, burst) >= burst)
            {
                // Removing during enumeration is supported by Dictionary.
                _buckets.Remove(owner);
            }
        }
    }

    private readonly record struct Bucket(double Tokens, long At);
}
