namespace McpTasks.Durable.AzureServiceBus;

/// <summary>
/// Limits the wake-ups of one tool to about two a second without losing coverage: the first announcement
/// after a quiet half second sends at once; announcements within the half second are counted as followers
/// and are covered by one trailing send at the end of the half second, or by one send per 16 followers.
/// Reads no database and talks to no other instance.
/// </summary>
/// <remarks>SBR-013, SBR-014, SBR-009</remarks>
internal sealed class WakeUpLimiter : IAsyncDisposable
{
    /// <summary>The spacing of sends: the claim spacing of the instance loop (CTL-054).</summary>
    /// <remarks>SBR-013</remarks>
    internal static readonly TimeSpan Spacing = TimeSpan.FromMilliseconds(500);

    /// <summary>The claim batch size: followers one wake-up covers.</summary>
    /// <remarks>SBR-013</remarks>
    internal const int FollowersPerSend = 16;

    /// <summary>How long dispose waits for a trailing send.</summary>
    /// <remarks>SBR-014</remarks>
    internal static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time;
    private readonly Func<CancellationToken, Task> _send;
    private readonly Action<Exception> _onTrailingFailure;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _stopToken;
    private readonly object _gate = new();
    private long _lastSend;
    private bool _hasSent;
    private int _followers;
    private bool _dirty;
    private ITimer? _timer;
    private Task _trailing = Task.CompletedTask;
    private bool _disposed;

    internal WakeUpLimiter(TimeProvider time, Func<CancellationToken, Task> send, Action<Exception> onTrailingFailure)
    {
        _time = time;
        _send = send;
        _onTrailingFailure = onTrailingFailure;
        _stopToken = _stop.Token;
    }

    /// <summary>
    /// Announces one admitted task. Completes when the wake-up that covers it is sent (at once for a follower
    /// of a later trailing send, which is not awaited); throws when the send this call made failed.
    /// </summary>
    /// <remarks>SBR-013</remarks>
    internal async Task AnnounceAsync(CancellationToken cancellationToken)
    {
        bool sendNow;
        lock (_gate)
        {
            var now = _time.GetTimestamp();
            if (_disposed || !_hasSent || _dirty || _time.GetElapsedTime(_lastSend, now) >= Spacing)
            {
                sendNow = true;
                _followers = 0;
                _dirty = false;
                Stamp(now);
            }
            else
            {
                _followers++;
                if (_followers >= FollowersPerSend)
                {
                    _followers -= FollowersPerSend;
                    sendNow = true;
                    Stamp(now);
                }
                else
                {
                    sendNow = false;
                    _timer ??= _time.CreateTimer(OnTimer, null, Spacing - _time.GetElapsedTime(_lastSend, now), Timeout.InfiniteTimeSpan);
                }
            }
        }

        if (!sendNow)
        {
            return;
        }

        try
        {
            await _send(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_gate)
            {
                _dirty = true;
            }

            throw;
        }
    }

    /// <summary>Sends a scheduled trailing send, waits for it (at most <see cref="FlushTimeout"/>) and stops.</summary>
    /// <remarks>SBR-014, SBR-009</remarks>
    public async ValueTask DisposeAsync()
    {
        Task trailing;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        StartTrailing();
        lock (_gate)
        {
            trailing = _trailing;
        }

        try
        {
            await trailing.WaitAsync(FlushTimeout, _time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        _stop.Dispose();
    }

    private void Stamp(long now)
    {
        _lastSend = now;
        _hasSent = true;
    }

    private void OnTimer(object? state) => StartTrailing();

    private void StartTrailing()
    {
        int sends;
        lock (_gate)
        {
            if (_timer is null)
            {
                return;
            }

            _timer.Dispose();
            _timer = null;
            sends = (_followers + FollowersPerSend - 1) / FollowersPerSend;
            _followers = 0;
            if (sends > 0)
            {
                Stamp(_time.GetTimestamp());
            }
        }

        if (sends == 0)
        {
            return;
        }

        var task = SendTrailingAsync(sends);
        lock (_gate)
        {
            _trailing = Task.WhenAll(_trailing, task);
        }
    }

    private async Task SendTrailingAsync(int sends)
    {
        for (var i = 0; i < sends; i++)
        {
            try
            {
                await _send(_stopToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // A trailing send has no caller: the failure is logged and the next announcement sends at once.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                lock (_gate)
                {
                    _dirty = true;
                }

                _onTrailingFailure(ex);
                return;
            }
        }
    }
}
