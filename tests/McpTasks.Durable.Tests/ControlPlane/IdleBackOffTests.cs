using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

/// <summary>Polling mode: the instance loop backs off while idle (CTL-069).</summary>
public sealed class IdleBackOffTests
{
    private const int _timeout = 90_000;

    private static readonly TimeSpan _fine = TimeSpan.FromMilliseconds(100);

    /// <summary>The longest gap the back-off allows: 5 s plus 20 % jitter, plus one clock step.</summary>
    private static readonly TimeSpan _longest = TimeSpan.FromSeconds(6) + _fine;

    /// <summary>The longest gap at the base interval: 500 ms plus 20 %, plus one clock step.</summary>
    private static readonly TimeSpan _short = TimeSpan.FromMilliseconds(600) + _fine;

    private static List<TimeSpan> Gaps(ControlPlaneHarness plane, int skip = 0)
    {
        var polls = plane.Log.Of(Calls.Poll).Skip(skip).ToList();
        return [.. polls.Zip(polls.Skip(1), (a, b) => plane.Between(a.At, b.At))];
    }

    private static async Task BackOffAsync(ControlPlaneHarness plane)
    {
        await plane.StartActiveAsync();
        await plane.RunForAsync(TimeSpan.FromSeconds(20), _fine);
        Assert.True(Gaps(plane)[^1] >= TimeSpan.FromSeconds(4), "the loop did not back off");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-069")]
    [Trait("Req", "CTL-020")]
    public async Task IdleInstance_IntervalDoublesUpToFiveSeconds()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();

        await plane.RunForAsync(TimeSpan.FromSeconds(40), _fine);

        var gaps = Gaps(plane);
        Assert.True(gaps.Count >= 6, $"{gaps.Count} gaps");
        Assert.All(gaps, gap => Assert.True(gap <= _longest, $"A gap of {gap}."));
        for (var i = 1; i < gaps.Count; i++)
        {
            // Doubling with ± 20 % jitter: never more than 2 × 1.2 ÷ 0.8 = 3 times the previous gap.
            Assert.True(gaps[i] <= (gaps[i - 1] * 3) + _fine, $"Gap {i} is {gaps[i]} after {gaps[i - 1]}.");
        }

        Assert.All(gaps.TakeLast(3), gap => Assert.True(gap >= TimeSpan.FromSeconds(4) - _fine, $"A late gap of {gap}."));
        Assert.True(gaps.Count(gap => gap <= _short) <= 2, "the interval did not grow");
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-069")]
    [InlineData("owned task")]
    [InlineData("running task")]
    [InlineData("waiting task")]
    public async Task BusyInstance_KeepsTheBaseInterval(string busy)
    {
        await using var plane = new ControlPlaneHarness();
        switch (busy)
        {
            case "owned task":
                var owned = Guid.NewGuid();
                plane.Registry.Add(owned);
                plane.Provider.OnPoll = _ => [new InstancePollRow(owned, null)];
                break;
            case "running task":
                plane.Slots.RunningCount = 1;
                break;
            default:
                plane.Slots.WaitingCount = 1;
                break;
        }

        await plane.StartActiveAsync();
        var start = plane.Log.Count(Calls.Poll);

        await plane.RunForAsync(TimeSpan.FromSeconds(15), _fine);

        var gaps = Gaps(plane, start);
        Assert.True(gaps.Count >= 15, $"{gaps.Count} gaps");
        Assert.All(gaps, gap => Assert.True(gap <= _short, $"A gap of {gap}."));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-069")]
    public async Task BackedOff_PollShowsAnOwnedTask_ResetsTheInterval()
    {
        await using var plane = new ControlPlaneHarness();
        await BackOffAsync(plane);
        var owned = Guid.NewGuid();
        plane.Registry.Add(owned);
        plane.Provider.OnPoll = _ => [new InstancePollRow(owned, null)];
        await plane.RunUntilMoreAsync(Calls.Poll, 1);
        var from = plane.Log.Count(Calls.Poll) - 1;

        await plane.RunForAsync(TimeSpan.FromSeconds(5), _fine);

        var gaps = Gaps(plane, from);
        Assert.True(gaps.Count >= 5, $"{gaps.Count} gaps");
        Assert.All(gaps, gap => Assert.True(gap <= _short, $"A gap of {gap}."));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-069")]
    [Trait("Req", "CTL-024")]
    public async Task BackedOff_ClaimReturnsWork_ResetsTheInterval()
    {
        await using var plane = new ControlPlaneHarness();
        await BackOffAsync(plane);
        var once = 1;
        plane.Provider.OnClaim = _ => Interlocked.Exchange(ref once, 0) == 1
            ? new ClaimResult(true, [new ClaimedTask(Guid.NewGuid(), new byte[] { 1 }, "echo", "1")])
            : new ClaimResult(true, []);
        await plane.RunUntilAsync(() => Volatile.Read(ref once) == 0, TimeSpan.FromSeconds(10), "the claim with work", _fine);
        var claimedAt = plane.Log.Of(Calls.Claim)[^1].At;

        await plane.RunUntilAsync(
            () => plane.Log.Of(Calls.Poll).Any(p => p.At > claimedAt),
            TimeSpan.FromSeconds(10),
            "the next poll",
            _fine);

        var next = plane.Log.Of(Calls.Poll).First(p => p.At > claimedAt);
        Assert.True(plane.Between(claimedAt, next.At) <= _short, $"The next poll came {plane.Between(claimedAt, next.At)} later.");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-069")]
    [Trait("Req", "CTL-067")]
    public async Task BackedOff_TaskEnqueued_EndsTheWaitAtOnceAndResetsTheInterval()
    {
        await using var plane = new ControlPlaneHarness();
        await BackOffAsync(plane);
        var polls = plane.Log.Count(Calls.Poll);
        var at = plane.Now;

        plane.Publisher.TaskEnqueued();

        // Without moving the clock.
        await plane.WaitForAsync(() => plane.Log.Count(Calls.Poll) > polls, "a poll right after the call");
        Assert.Equal(at, plane.Log.Of(Calls.Poll)[polls].At);
        await plane.RunForAsync(TimeSpan.FromSeconds(1), _fine);
        Assert.True(plane.Log.Count(Calls.Poll) >= polls + 2, "the interval was not reset");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-069")]
    [Trait("Req", "CTL-024")]
    public async Task BackedOff_IdleClaim_RunsAtMostOncePerTick()
    {
        await using var plane = new ControlPlaneHarness();
        await BackOffAsync(plane);
        var from = plane.Now;

        await plane.RunForAsync(TimeSpan.FromSeconds(20), _fine);

        var polls = plane.Log.Of(Calls.Poll).Count(p => p.At > from);
        var claims = plane.Log.Of(Calls.Claim).Count(c => c.At > from);
        Assert.True(claims <= polls + 1, $"{claims} claims in {polls} ticks.");
    }
}
