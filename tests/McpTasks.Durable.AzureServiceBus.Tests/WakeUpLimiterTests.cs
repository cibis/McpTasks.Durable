// Tests wait through bounded helpers; the timeout attribute is the backstop.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.AzureServiceBus.Tests;

/// <summary>SBR-013 and SBR-014: the per-tool wake-up limit (unit tests, a manual clock, no Azure).</summary>
public sealed class WakeUpLimiterTests
{
    private const int _timeout = 60_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig : IAsyncDisposable
    {
        private int _sent;
        private readonly List<Exception> _trailingFailures = [];

        public Rig()
        {
            Limiter = new WakeUpLimiter(
                Time,
                async _ =>
                {
                    Interlocked.Increment(ref _sent);
                    var hook = OnSend;
                    if (hook is not null)
                    {
                        await hook();
                    }
                },
                e =>
                {
                    lock (_trailingFailures)
                    {
                        _trailingFailures.Add(e);
                    }
                });
        }

        public ManualTimeProvider Time { get; } = new();

        public WakeUpLimiter Limiter { get; }

        public Func<Task>? OnSend { get; set; }

        public int Sent => Volatile.Read(ref _sent);

        public int TrailingFailures
        {
            get
            {
                lock (_trailingFailures)
                {
                    return _trailingFailures.Count;
                }
            }
        }

        public ValueTask DisposeAsync() => Limiter.DisposeAsync();
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-013")]
    public async Task Announce_FirstCall_SendsAtOnceAndCompletes()
    {
        await using var rig = new Rig();

        await rig.Limiter.AnnounceAsync(Ct);

        Assert.Equal(1, rig.Sent);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-013")]
    public async Task Announce_WithinSpacing_IsAFollowerCompletedAtOnceWithoutSend()
    {
        await using var rig = new Rig();
        await rig.Limiter.AnnounceAsync(Ct);

        var follower = rig.Limiter.AnnounceAsync(Ct);

        Assert.True(follower.IsCompletedSuccessfully);
        Assert.Equal(1, rig.Sent);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-013")]
    public async Task Announce_AtLeastSpacingAfterTheLastSend_SendsAtOnce()
    {
        await using var rig = new Rig();
        await rig.Limiter.AnnounceAsync(Ct);

        rig.Time.Advance(WakeUpLimiter.Spacing);
        await rig.Limiter.AnnounceAsync(Ct);

        Assert.Equal(2, rig.Sent);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-013")]
    public async Task Announce_JustBeforeSpacingAfterTheLastSend_IsStillAFollower()
    {
        await using var rig = new Rig();
        await rig.Limiter.AnnounceAsync(Ct);

        rig.Time.Advance(WakeUpLimiter.Spacing - TimeSpan.FromMilliseconds(1));
        await rig.Limiter.AnnounceAsync(Ct);

        Assert.Equal(1, rig.Sent);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-013")]
    public async Task Announce_TheSixteenthFollower_SendsOneWakeUpAtOnceAndWaitsForIt()
    {
        await using var rig = new Rig();
        await rig.Limiter.AnnounceAsync(Ct);
        for (var i = 0; i < WakeUpLimiter.FollowersPerSend - 1; i++)
        {
            await rig.Limiter.AnnounceAsync(Ct);
        }

        Assert.Equal(1, rig.Sent);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnSend = () => gate.Task;
        var sixteenth = rig.Limiter.AnnounceAsync(Ct);

        Assert.Equal(2, rig.Sent);
        Assert.False(sixteenth.IsCompleted);
        gate.SetResult();
        await sixteenth;
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-013")]
    public async Task Announce_FifteenFollowers_DoNotSendBeforeTheTrailingSend()
    {
        await using var rig = new Rig();
        for (var i = 0; i < 16; i++)
        {
            await rig.Limiter.AnnounceAsync(Ct);
        }

        Assert.Equal(1, rig.Sent);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-013")]
    public async Task Announce_LeadingSendFails_ThrowsTheSameExceptionToTheCaller()
    {
        await using var rig = new Rig();
        var failure = new InvalidOperationException("boom");
        rig.OnSend = () => throw failure;

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Limiter.AnnounceAsync(Ct));

        Assert.Same(failure, thrown);
        Assert.Equal(0, rig.TrailingFailures);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-013")]
    public async Task Announce_AfterAFailedSend_SendsAtOnceEvenWithinSpacing()
    {
        await using var rig = new Rig();
        rig.OnSend = () => throw new InvalidOperationException("boom");
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Limiter.AnnounceAsync(Ct));
        rig.OnSend = null;

        await rig.Limiter.AnnounceAsync(Ct);

        Assert.Equal(2, rig.Sent);

        // The successful send clears dirty: the next call within the spacing is a follower again.
        await rig.Limiter.AnnounceAsync(Ct);
        Assert.Equal(2, rig.Sent);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-013")]
    public async Task Announce_CountSendFails_ThrowsToTheCallerAndNextCallSendsAtOnce()
    {
        await using var rig = new Rig();
        for (var i = 0; i < WakeUpLimiter.FollowersPerSend; i++)
        {
            await rig.Limiter.AnnounceAsync(Ct);
        }

        // Leading + 15 followers: the next one reaches 16 and sends.
        rig.OnSend = () => throw new InvalidOperationException("boom");
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Limiter.AnnounceAsync(Ct));
        Assert.Equal(2, rig.Sent);

        rig.OnSend = null;
        await rig.Limiter.AnnounceAsync(Ct);
        Assert.Equal(3, rig.Sent);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-014")]
    public async Task Trailing_FollowersWaiting_SendsOneWakeUpAtLastSendPlusSpacing()
    {
        await using var rig = new Rig();
        await rig.Limiter.AnnounceAsync(Ct);
        await rig.Limiter.AnnounceAsync(Ct);

        rig.Time.Advance(WakeUpLimiter.Spacing - TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, rig.Sent);

        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await Eventually.WaitAsync(() => rig.Sent == 2, "the trailing send");

        // Nothing is left: no further send.
        rig.Time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(2, rig.Sent);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-014")]
    public async Task Trailing_FifteenFollowers_SendOneMessage()
    {
        await using var rig = new Rig();
        for (var i = 0; i < 16; i++)
        {
            await rig.Limiter.AnnounceAsync(Ct);
        }

        rig.Time.Advance(WakeUpLimiter.Spacing);

        await Eventually.WaitAsync(() => rig.Sent == 2, "the trailing send");
        rig.Time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(2, rig.Sent);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-013")]
    [Trait("Req", "SBR-014")]
    public async Task Burst_FortyFollowers_GiveTwoCountSendsAndOneTrailingSend()
    {
        await using var rig = new Rig();
        for (var i = 0; i < 41; i++)
        {
            await rig.Limiter.AnnounceAsync(Ct);
        }

        // 1 leading, 40 followers: two sends of 16 at once, 8 followers left.
        Assert.Equal(3, rig.Sent);

        rig.Time.Advance(WakeUpLimiter.Spacing);
        await Eventually.WaitAsync(() => rig.Sent == 4, "the trailing send of the remaining followers");
        rig.Time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(4, rig.Sent);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-014")]
    public async Task Trailing_SendFails_IsReportedNotThrownAndTheNextAnnounceSendsAtOnce()
    {
        await using var rig = new Rig();
        await rig.Limiter.AnnounceAsync(Ct);
        await rig.Limiter.AnnounceAsync(Ct);
        var failure = new InvalidOperationException("trailing");
        rig.OnSend = () => throw failure;

        rig.Time.Advance(WakeUpLimiter.Spacing);
        await Eventually.WaitAsync(() => rig.TrailingFailures == 1, "the trailing failure report");
        Assert.Equal(2, rig.Sent);

        // Dirty: the next announcement sends at once although the last send is not Spacing ago.
        rig.OnSend = null;
        await rig.Limiter.AnnounceAsync(Ct);
        Assert.Equal(3, rig.Sent);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-014")]
    public async Task Dispose_ScheduledTrailingSend_IsSentAtOnce()
    {
        var rig = new Rig();
        await rig.Limiter.AnnounceAsync(Ct);
        await rig.Limiter.AnnounceAsync(Ct);
        Assert.Equal(1, rig.Sent);

        await rig.DisposeAsync();

        Assert.Equal(2, rig.Sent);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-014")]
    public async Task Dispose_NothingScheduled_SendsNothing()
    {
        var rig = new Rig();
        await rig.Limiter.AnnounceAsync(Ct);

        await rig.DisposeAsync();

        Assert.Equal(1, rig.Sent);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-014")]
    public async Task Dispose_TimerDoesNotRunAfterDispose()
    {
        var rig = new Rig();
        await rig.Limiter.AnnounceAsync(Ct);
        await rig.Limiter.AnnounceAsync(Ct);
        await rig.DisposeAsync();
        var sent = rig.Sent;

        rig.Time.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(sent, rig.Sent);
        Assert.Equal(0, rig.Time.ActiveTimers);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-014")]
    public async Task Dispose_SendUnderWay_WaitsForItAtMostFiveSeconds()
    {
        var rig = new Rig();
        await rig.Limiter.AnnounceAsync(Ct);
        await rig.Limiter.AnnounceAsync(Ct);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnSend = () => gate.Task;

        var dispose = rig.DisposeAsync().AsTask();
        await Eventually.WaitAsync(() => rig.Sent == 2, "the flush send");
        Assert.False(dispose.IsCompleted);

        rig.Time.Advance(WakeUpLimiter.FlushTimeout - TimeSpan.FromMilliseconds(1));
        Assert.False(dispose.IsCompleted);

        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await dispose;
        gate.SetResult();
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-014")]
    public async Task Dispose_Twice_DoesNothingTheSecondTime()
    {
        var rig = new Rig();
        await rig.Limiter.AnnounceAsync(Ct);
        await rig.Limiter.AnnounceAsync(Ct);
        await rig.DisposeAsync();
        var sent = rig.Sent;

        await rig.DisposeAsync();

        Assert.Equal(sent, rig.Sent);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-014")]
    public async Task Announce_AfterDispose_SendsAtOnceEveryTime()
    {
        var rig = new Rig();
        await rig.DisposeAsync();

        await rig.Limiter.AnnounceAsync(Ct);
        await rig.Limiter.AnnounceAsync(Ct);
        await rig.Limiter.AnnounceAsync(Ct);

        Assert.Equal(3, rig.Sent);
        Assert.Equal(0, rig.Time.ActiveTimers);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-013")]
    public async Task Announce_WhileALeadingSendIsUnderWay_DoesNotWaitForIt()
    {
        // A send never runs inside the state lock: a second caller is not blocked by the first one's send.
        await using var rig = new Rig();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnSend = () => gate.Task;
        var leading = rig.Limiter.AnnounceAsync(Ct);
        Assert.False(leading.IsCompleted);

        var follower = Task.Run(() => rig.Limiter.AnnounceAsync(Ct), Ct);

        await follower.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.False(leading.IsCompleted);
        gate.SetResult();
        await leading;
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-013")]
    [Trait("Req", "SBR-014")]
    public async Task Announce_ManyParallelCalls_SendABoundedNumberOfMessagesAndEveryCallCompletes()
    {
        await using var rig = new Rig();
        const int calls = 400;

        var tasks = Enumerable.Range(0, calls)
            .Select(_ => Task.Run(() => rig.Limiter.AnnounceAsync(Ct), Ct))
            .ToArray();
        await Task.WhenAll(tasks);

        rig.Time.Advance(WakeUpLimiter.Spacing);
        rig.Time.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(50, Ct);

        // One leading send, one per 16 followers, one trailing send for the rest: every follower is covered.
        var followers = calls - 1;
        var minimum = 1 + (followers / WakeUpLimiter.FollowersPerSend) + (followers % WakeUpLimiter.FollowersPerSend > 0 ? 1 : 0);
        Assert.InRange(rig.Sent, minimum, minimum + 1);
        Assert.True(rig.Sent < calls / 8);
    }
}
