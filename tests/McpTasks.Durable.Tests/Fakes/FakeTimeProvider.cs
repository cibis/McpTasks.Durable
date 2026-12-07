namespace McpTasks.Durable.Tests.Fakes;

/// <summary>
/// A clock that moves only when a test moves it. Timers fire during <see cref="Advance"/>, on the
/// advancing thread, in due order. Safe to use from any thread.
/// </summary>
internal sealed class FakeTimeProvider : TimeProvider
{
    private static readonly DateTimeOffset _epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly Lock _gate = new();
    private readonly List<FakeTimer> _timers = [];
    private long _now = TimeSpan.TicksPerDay;
    private TimeSpan _wallOffset = TimeSpan.Zero;
    private long _activity;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>Grows with every timer change and every recorded call of a fake.</summary>
    public long Activity => Interlocked.Read(ref _activity);

    public override long GetTimestamp()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _epoch + TimeSpan.FromTicks(_now) + _wallOffset;
        }
    }

    /// <summary>Moves the wall clock only; monotonic time and timers are not affected.</summary>
    public void JumpWallClock(TimeSpan offset)
    {
        lock (_gate)
        {
            _wallOffset += offset;
        }
    }

    public void NoteActivity() => Interlocked.Increment(ref _activity);

    /// <summary>
    /// Whether some timer is set to fire within <paramref name="span"/> from now. A test uses it to
    /// wait until the code under test has started a delay, before it moves the clock.
    /// </summary>
    public bool HasTimerDueWithin(TimeSpan span)
    {
        lock (_gate)
        {
            return _timers.Any(t => t.Due is { } due && due - _now <= span.Ticks);
        }
    }

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state);
        lock (_gate)
        {
            _timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan delta)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delta, TimeSpan.Zero);

        long target;
        lock (_gate)
        {
            target = _now + delta.Ticks;
        }

        while (true)
        {
            FakeTimer? next = null;
            lock (_gate)
            {
                foreach (var timer in _timers)
                {
                    if (timer.Due is { } due && due <= target && (next is null || due < next.Due))
                    {
                        next = timer;
                    }
                }

                if (next is null)
                {
                    _now = Math.Max(_now, target);
                    break;
                }

                _now = Math.Max(_now, next.Due!.Value);
                next.Due = next.Period > TimeSpan.Zero ? _now + next.Period.Ticks : null;
            }

            next.Fire();
        }

        NoteActivity();
    }

    private sealed class FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        private bool _disposed;

        public long? Due { get; set; }

        public TimeSpan Period { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            var fireNow = false;
            lock (owner._gate)
            {
                if (_disposed)
                {
                    return false;
                }

                Period = period;
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    Due = null;
                }
                else if (dueTime <= TimeSpan.Zero)
                {
                    Due = period > TimeSpan.Zero ? owner._now + period.Ticks : null;
                    fireNow = true;
                }
                else
                {
                    Due = owner._now + dueTime.Ticks;
                }
            }

            owner.NoteActivity();
            if (fireNow)
            {
                Fire();
            }

            return true;
        }

        public void Fire()
        {
            owner.NoteActivity();
            callback(state);
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                _disposed = true;
                Due = null;
                owner._timers.Remove(this);
            }

            owner.NoteActivity();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
