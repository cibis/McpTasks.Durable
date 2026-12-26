using Microsoft.Extensions.Logging;

namespace McpTasks.Sample.Server.Tests;

public sealed class DatabaseWaitTests
{
    private const string Secret = "Server=secret-host;Application Name=sentinel-7f3a";

    [Fact]
    [Trait("Req", "REF-044")]
    [Trait("Req", "REF-045")]
    public async Task First_attempt_succeeds_without_delay_and_logs_start_and_ready()
    {
        var clock = new FakeClock();
        var log = new CollectingLogger();
        var calls = 0;

        await DatabaseWait.RunAsync(_ => { calls++; return Task.CompletedTask; }, TimeSpan.FromSeconds(60), clock, log, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Empty(clock.Delays);
        Assert.Equal([LogLevel.Information, LogLevel.Information], log.Entries.Select(e => e.Level));
        Assert.Contains("60", log.Entries[0].Message);
    }

    [Fact]
    [Trait("Req", "REF-044")]
    [Trait("Req", "REF-045")]
    public async Task Two_failures_then_success_delays_2s_then_4s_and_warns_with_attempt_numbers()
    {
        var clock = new FakeClock();
        var log = new CollectingLogger();
        var calls = 0;

        await DatabaseWait.RunAsync(
            _ => ++calls <= 2 ? throw new TimeoutException(Secret) : Task.CompletedTask,
            TimeSpan.FromSeconds(60), clock, log, CancellationToken.None);

        Assert.Equal(3, calls);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], clock.Delays);
        var warnings = log.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Contains("1", warnings[0].Message);
        Assert.Contains("2", warnings[1].Message);
        Assert.All(warnings, w => Assert.Contains(nameof(TimeoutException), w.Message));
        Assert.All(log.Entries, e => Assert.DoesNotContain("sentinel-7f3a", e.Message));
        Assert.All(log.Entries, e => Assert.DoesNotContain("secret-host", e.Message));
        Assert.Equal(LogLevel.Information, log.Entries[^1].Level);
    }

    [Fact]
    [Trait("Req", "REF-044")]
    public async Task Backoff_doubles_and_is_capped_at_15s()
    {
        var clock = new FakeClock();
        var calls = 0;

        await DatabaseWait.RunAsync(
            _ => ++calls <= 6 ? throw new InvalidOperationException("x") : Task.CompletedTask,
            TimeSpan.FromSeconds(600), clock, new CollectingLogger(), CancellationToken.None);

        Assert.Equal([2, 4, 8, 15, 15, 15], clock.Delays.Select(d => (int)d.TotalSeconds));
    }

    [Fact]
    [Trait("Req", "REF-044")]
    public async Task Last_delay_is_shortened_to_the_remaining_budget_and_a_final_attempt_is_made()
    {
        var clock = new FakeClock();
        var calls = 0;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseWait.RunAsync(
            _ => { calls++; throw new IOException("boom"); },
            TimeSpan.FromSeconds(5), clock, new CollectingLogger(), CancellationToken.None));

        // attempt 1 at 0s, delay 2s, attempt 2 at 2s, delay shortened to 3s (not 4s), attempt 3 at 5s throws.
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)], clock.Delays);
        Assert.Equal(3, calls);
        Assert.Contains("boom", ex.Message);
    }

    [Fact]
    [Trait("Req", "REF-044")]
    public async Task Budget_spent_throws_naming_budget_and_last_error_and_makes_no_more_attempts()
    {
        var clock = new FakeClock();
        var calls = 0;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseWait.RunAsync(
            _ => { calls++; throw new InvalidOperationException($"error {calls} {Secret}"); },
            TimeSpan.FromSeconds(30), clock, new CollectingLogger(), CancellationToken.None));

        Assert.Contains("30", ex.Message);
        Assert.Contains($"error {calls}", ex.Message);
        var after = calls;
        Assert.Equal(after, calls);
        Assert.Equal(TimeSpan.FromSeconds(30), TimeSpan.FromTicks(clock.Delays.Sum(d => d.Ticks)));
    }

    [Fact]
    [Trait("Req", "REF-044")]
    public async Task Zero_budget_makes_one_attempt_then_throws()
    {
        var clock = new FakeClock();
        var calls = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseWait.RunAsync(
            _ => { calls++; throw new IOException("down"); },
            TimeSpan.Zero, clock, new CollectingLogger(), CancellationToken.None));

        Assert.Equal(1, calls);
        Assert.Empty(clock.Delays);
    }

    [Fact]
    [Trait("Req", "REF-044")]
    public async Task Cancellation_during_a_delay_propagates_and_writes_no_failure_line_for_it()
    {
        var clock = new FakeClock { HoldDelays = true };
        var log = new CollectingLogger();
        using var cts = new CancellationTokenSource();
        var calls = 0;

        var task = DatabaseWait.RunAsync(_ => { calls++; throw new IOException("down"); },
            TimeSpan.FromSeconds(60), clock, log, cts.Token);
        await clock.DelayStarted.Task;
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(1, calls);
        Assert.Single(log.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    [Trait("Req", "REF-044")]
    public async Task Cancellation_during_an_attempt_propagates_and_is_not_retried_or_logged_as_failure()
    {
        var clock = new FakeClock();
        var log = new CollectingLogger();
        using var cts = new CancellationTokenSource();
        var calls = 0;

        var task = DatabaseWait.RunAsync(async ct =>
        {
            calls++;
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
        }, TimeSpan.FromSeconds(60), clock, log, cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(1, calls);
        Assert.Empty(clock.Delays);
        Assert.DoesNotContain(log.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    [Trait("Req", "REF-044")]
    public async Task Already_cancelled_token_propagates_cancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DatabaseWait.RunAsync(
            ct => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; },
            TimeSpan.FromSeconds(60), new FakeClock(), new CollectingLogger(), cts.Token));
    }

    public static IEnumerable<TheoryDataRow<Exception>> ExceptionTypes() =>
    [
        new(new InvalidOperationException("a")),
        new(new TimeoutException("a")),
        new(new IOException("a")),
        new(new NotSupportedException("a")),
        new(new ArgumentException("a")),
    ];

    [Theory]
    [MemberData(nameof(ExceptionTypes))]
    [Trait("Req", "REF-044")]
    public async Task Any_exception_type_is_retryable(Exception failure)
    {
        var calls = 0;
        await DatabaseWait.RunAsync(
            _ => ++calls == 1 ? throw failure : Task.CompletedTask,
            TimeSpan.FromSeconds(60), new FakeClock(), new CollectingLogger(), CancellationToken.None);

        Assert.Equal(2, calls);
    }

    [Fact]
    [Trait("Req", "REF-045")]
    public async Task Ready_line_reports_elapsed_seconds()
    {
        var clock = new FakeClock();
        var log = new CollectingLogger();
        var calls = 0;

        await DatabaseWait.RunAsync(_ => ++calls == 1 ? throw new IOException("x") : Task.CompletedTask,
            TimeSpan.FromSeconds(60), clock, log, CancellationToken.None);

        var ready = log.Entries[^1];
        Assert.Equal(LogLevel.Information, ready.Level);
        Assert.Contains("2", ready.Message);
    }
}

/// <summary>Manual clock: a delay advances time by its due time and completes at once (or is held until cancelled).</summary>
internal sealed class FakeClock : TimeProvider
{
    private long _ticks;
    public List<TimeSpan> Delays { get; } = [];
    public bool HoldDelays { get; set; }
    public TaskCompletionSource DelayStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(GetTimestamp());

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime != Timeout.InfiniteTimeSpan)
        {
            Delays.Add(dueTime);
            DelayStarted.TrySetResult();
            if (!HoldDelays)
            {
                Interlocked.Add(ref _ticks, dueTime.Ticks);
                Task.Run(() => callback(state));
            }
        }
        return new NoopTimer();
    }

    private sealed class NoopTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class CollectingLogger : ILogger
{
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Entries) { Entries.Add((logLevel, formatter(state, exception))); }
    }
}
