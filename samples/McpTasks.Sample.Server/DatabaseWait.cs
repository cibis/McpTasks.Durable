namespace McpTasks.Sample.Server;

/// <summary>Waits for a database that is resuming (for example Azure SQL serverless after an auto-pause).</summary>
/// <remarks>REF-043, REF-044, REF-045</remarks>
internal static class DatabaseWait
{
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Calls <paramref name="open"/> (one attempt, throws on failure) until it succeeds or
    /// <paramref name="budget"/> has passed. Backoff between attempts: 2 s, doubling, at most 15 s.
    /// </summary>
    public static async Task RunAsync(
        Func<CancellationToken, Task> open,
        TimeSpan budget,
        TimeProvider time,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var start = time.GetTimestamp();
        var delay = FirstDelay;
        logger.DatabaseWaitStarted((int)budget.TotalSeconds);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await open(cancellationToken).ConfigureAwait(false);
                logger.DatabaseWaitReady(time.GetElapsedTime(start).TotalSeconds);
                return;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                var elapsed = time.GetElapsedTime(start);
                logger.DatabaseWaitAttemptFailed(attempt, elapsed.TotalSeconds, ex.GetType().Name);
                if (elapsed >= budget)
                {
                    throw new InvalidOperationException(
                        $"The database did not answer within Sample:DatabaseWaitSeconds ({(int)budget.TotalSeconds} s). Last error: {ex.Message}");
                }

                var wait = TimeSpan.FromTicks(Math.Min(delay.Ticks, (budget - elapsed).Ticks));
                await Task.Delay(wait, time, cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxDelay.Ticks));
            }
        }
    }
}
