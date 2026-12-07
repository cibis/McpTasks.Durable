namespace McpTasks.Durable.ControlPlane.Heartbeat;

/// <summary>
/// A dedicated thread, outside the thread pool, with a wait that ends at a monotonic time or when it
/// is woken. Started at most once.
/// </summary>
/// <remarks>CTL-001, CTL-003</remarks>
internal sealed class ControlThread(string name, TimeProvider timeProvider) : IDisposable
{
    private static readonly TimeSpan DisposeJoinTimeout = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private Thread? _thread;
    private bool _woken;
    private bool _disposed;

    /// <summary>A random duration within 20 % of <paramref name="interval"/>.</summary>
    /// <remarks>CTL-011, CTL-020</remarks>
    public static TimeSpan Jittered(TimeSpan interval) => interval * (0.8 + (Random.Shared.NextDouble() * 0.4));

    /// <summary>The monotonic time <paramref name="duration"/> after <paramref name="timestamp"/>.</summary>
    public static long After(TimeProvider timeProvider, long timestamp, TimeSpan duration) =>
        timestamp + (long)Math.Ceiling(
            duration.Ticks * ((double)timeProvider.TimestampFrequency / TimeSpan.TicksPerSecond));

    /// <summary>Runs <paramref name="body"/> on the thread. It must not throw.</summary>
    public void Start(Action<CancellationToken> body)
    {
        var token = _stop.Token;
        _thread = new Thread(() =>
        {
            try
            {
                body(token);
            }
            finally
            {
                _exited.TrySetResult();
            }
        })
        {
            IsBackground = true,
            Name = name,
        };
        _thread.Start();
    }

    /// <summary>Ends the current wait, or the next one if none is under way.</summary>
    public void Wake()
    {
        lock (_gate)
        {
            _woken = true;
            Monitor.Pulse(_gate);
        }
    }

    /// <summary>Blocks the calling thread until <paramref name="due"/> or until woken.</summary>
    public void WaitUntil(long due)
    {
        var remaining = timeProvider.GetElapsedTime(timeProvider.GetTimestamp(), due);
        if (remaining <= TimeSpan.Zero)
        {
            return;
        }

        // Timers of the system provider fire on the thread pool, which may be starved (CTL-003), so
        // the thread then times its own wait. Any other provider times it through its timers.
        if (ReferenceEquals(timeProvider, TimeProvider.System))
        {
            lock (_gate)
            {
                // A timed wait can end a little early, so the clock decides.
                while (!_woken && remaining > TimeSpan.Zero)
                {
                    Monitor.Wait(_gate, TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)));
                    remaining = timeProvider.GetElapsedTime(timeProvider.GetTimestamp(), due);
                }

                _woken = false;
            }

            return;
        }

        using var timer = timeProvider.CreateTimer(
            static state => ((ControlThread)state!).Wake(), this, remaining, Timeout.InfiniteTimeSpan);

        // The clock may have moved past the due time before the timer existed.
        if (timeProvider.GetTimestamp() >= due)
        {
            return;
        }

        WaitForWake();
    }

    /// <summary>Blocks the calling thread until woken.</summary>
    public void WaitForWake()
    {
        lock (_gate)
        {
            while (!_woken)
            {
                Monitor.Wait(_gate);
            }

            _woken = false;
        }
    }

    /// <summary>
    /// Waits at most <paramref name="timeout"/> of real time for a started thread to exit. Returns
    /// whether it has.
    /// </summary>
    public bool Join(TimeSpan timeout) => _thread?.Join(timeout) ?? true;

    /// <summary>Asks the thread to stop. The task completes when it has.</summary>
    public Task StopAsync()
    {
        if (!_disposed)
        {
            _stop.Cancel();
            Wake();
        }

        return _thread is null ? Task.CompletedTask : _exited.Task;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _stop.Cancel();
        Wake();
        var exited = _thread?.Join(DisposeJoinTimeout) ?? true;
        _disposed = true;
        if (exited)
        {
            _stop.Dispose();
        }
    }
}
