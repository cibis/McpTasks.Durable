using System.Globalization;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Tests.Protocol;

/// <summary>
/// The <c>pollIntervalMs</c> of a queued task. Below the maximum the value is random, so a test takes
/// many replies and asserts the range and that both of its outer quarters occur (for a uniform draw
/// the chance of missing one in <see cref="_draws"/> replies is below 1e-12). At the maximum the value
/// is exact: the test chooses the task ID and sets the fake wall clock.
/// </summary>
public sealed class QueuedPollIntervalTests
{
    /// <summary>With this many claims in 15 minutes one queued task adds one second of wait.</summary>
    private const long _onePerSecond = 900;

    private const int _draws = 100;

    /// <summary>A task ID whose slot is 0 in any cycle.</summary>
    private const string _slotZero = "0123456789abcdef0123456700000000";

    /// <summary>A task ID whose slot is half a cycle: 13.5 s of 27 s.</summary>
    private const string _slotHalf = "fedcba9876543210fedcba9880000000";

    private static ProtocolHarness NewHarness(Action<DurableTasksOptions>? configure = null) => new(o =>
    {
        o.GetRateLimitBurst = 10_000;
        configure?.Invoke(o);
    });

    private static async Task<long> ReadIntervalAsync(ProtocolHarness harness, Guid taskId) =>
        (await harness.GetAsync(taskId)).Success["pollIntervalMs"]!.GetValue<long>();

    private static Guid Queued(ProtocolHarness harness, string? id = null)
    {
        var taskId = id is null ? Guid.NewGuid() : Guid.ParseExact(id, "N");
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Queued);
        return taskId;
    }

    private static async Task<List<long>> ReadManyAsync(ProtocolHarness harness)
    {
        var taskId = Queued(harness);
        var values = new List<long>(_draws);
        for (var i = 0; i < _draws; i++)
        {
            values.Add(await ReadIntervalAsync(harness, taskId));
        }

        return values;
    }

    private static async Task<List<long>> CreateManyAsync(ProtocolHarness harness)
    {
        var values = new List<long>(_draws);
        for (var i = 0; i < _draws; i++)
        {
            values.Add((await harness.CallToolAsync()).Success["pollIntervalMs"]!.GetValue<long>());
        }

        return values;
    }

    private static void AssertSpread(List<long> values, long low, long high)
    {
        Assert.All(values, v => Assert.InRange(v, low, high));
        var quarter = (high - low) / 4;
        Assert.True(
            values.Min() < low + quarter && values.Max() > high - quarter,
            $"Expected values spread over {low}-{high}, got {values.Min()}-{values.Max()}.");
    }

    private static decimal UnixSeconds(ProtocolHarness harness) =>
        (harness.Time.GetUtcNow() - DateTimeOffset.UnixEpoch).Ticks / (decimal)TimeSpan.TicksPerSecond;

    /// <summary>Moves the wall clock forward until the Unix time modulo the cycle is the one given.</summary>
    private static void SetTimeInCycle(ProtocolHarness harness, decimal cycle, decimal time)
    {
        var ahead = (time - (UnixSeconds(harness) % cycle) + cycle) % cycle;
        harness.Time.JumpWallClock(TimeSpan.FromTicks((long)(ahead * TimeSpan.TicksPerSecond)));
        Assert.Equal(time, UnixSeconds(harness) % cycle);
    }

    /// <summary>The slot rule of PRO-017 with the default options, in milliseconds, untruncated.</summary>
    private static decimal SlotInterval(string taskId, decimal unixSeconds)
    {
        const decimal Low = 24, High = 30, Cycle = 27;
        var number = uint.Parse(taskId[^8..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var slot = number / 4_294_967_296m * Cycle;
        var wait = (((slot - unixSeconds - Low) % Cycle) + Cycle) % Cycle;
        var interval = Low + wait <= High ? Low + wait
            : Low + wait - High < Cycle - wait ? High
            : Low;
        return interval * 1000;
    }

    // Below the maximum: A = estimated wait / 4, or by the depth while the wait is unknown.

    [Theory]
    [Trait("Req", "PRO-010")]
    [Trait("Req", "PRO-017")]
    [InlineData(4L, 5_000, 6_000)]
    [InlineData(20L, 5_000, 6_000)]
    [InlineData(40L, 8_000, 12_000)]
    [InlineData(110L, 22_000, 30_000)]
    public async Task PollInterval_QueuedBelowTheMaximum_IsSpreadAroundAQuarterOfTheWait(
        long waitSeconds, long low, long high)
    {
        await using var harness = NewHarness();
        harness.Statistics.Set(waitSeconds, _onePerSecond);

        var values = await ReadManyAsync(harness);

        AssertSpread(values, low, high);
    }

    [Theory]
    [Trait("Req", "PRO-010")]
    [Trait("Req", "PRO-017")]
    [InlineData(4L, 5_000, 6_000)]
    [InlineData(40L, 8_000, 12_000)]
    [InlineData(110L, 22_000, 30_000)]
    public async Task PollInterval_CreationReplyBelowTheMaximum_IsSpreadByTheQueuedRule(
        long waitSeconds, long low, long high)
    {
        await using var harness = NewHarness();
        harness.Statistics.Set(waitSeconds, _onePerSecond);

        var values = await CreateManyAsync(harness);

        AssertSpread(values, low, high);
    }

    // While the estimate is unknown: A = depth / 200 s (PRO-018).

    [Theory]
    [Trait("Req", "PRO-010")]
    [Trait("Req", "PRO-018")]
    [InlineData(null, 0L, 5_000, 6_000)]
    [InlineData(0L, 0L, 5_000, 6_000)]
    [InlineData(1_000L, 0L, 5_000, 6_000)]
    [InlineData(2_000L, 9L, 8_000, 12_000)]
    [InlineData(4_000L, 0L, 16_000, 24_000)]
    [InlineData(5_500L, 0L, 22_000, 30_000)]
    public async Task PollInterval_UnknownWait_FollowsTheQueueDepth(long? depth, long claims, long low, long high)
    {
        await using var harness = NewHarness();
        if (depth is { } queued)
        {
            harness.Statistics.Set(queued, claims);
        }

        var values = await ReadManyAsync(harness);

        AssertSpread(values, low, high);
    }

    [Theory]
    [Trait("Req", "PRO-018")]
    [InlineData(null, 0L, 5_000, 6_000)]
    [InlineData(0L, 0L, 5_000, 6_000)]
    [InlineData(1_000L, 0L, 5_000, 6_000)]
    [InlineData(2_000L, 9L, 8_000, 12_000)]
    [InlineData(4_000L, 0L, 16_000, 24_000)]
    [InlineData(5_500L, 0L, 22_000, 30_000)]
    public async Task PollInterval_CreationReplyWithUnknownWait_FollowsTheQueueDepth(
        long? depth, long claims, long low, long high)
    {
        await using var harness = NewHarness();
        if (depth is { } queued)
        {
            harness.Statistics.Set(queued, claims);
        }

        var values = await CreateManyAsync(harness);

        AssertSpread(values, low, high);
    }

    [Theory]
    [Trait("Req", "PRO-018")]
    [InlineData(6_000L, 0L, 25.0, 29_000)]
    [InlineData(6_000L, 0L, 15.0, 30_000)]
    [InlineData(10_000L, 0L, 25.0, 29_000)]
    [InlineData(10_000L, 9L, 12.0, 24_000)]
    public async Task PollInterval_UnknownWaitWithADeepQueue_FollowsTheSlotRule(
        long depth, long claims, double time, long expected)
    {
        await using var harness = NewHarness(o => o.MaxQueuedTasks = 100_000);
        harness.Statistics.Set(depth, claims);
        var taskId = Queued(harness, _slotZero);
        SetTimeInCycle(harness, 27, (decimal)time);

        var interval = await ReadIntervalAsync(harness, taskId);

        Assert.Equal(expected, interval);
    }

    [Theory]
    [Trait("Req", "PRO-018")]
    [InlineData(6_000L)]
    [InlineData(10_000L)]
    public async Task PollInterval_CreationReplyWithADeepQueueAndUnknownWait_FollowsTheSlotRule(long depth)
    {
        await using var harness = NewHarness(o => o.MaxQueuedTasks = 100_000);
        harness.Statistics.Set(depth, 0);

        await AssertCreationRepliesFollowTheSlotRuleAsync(harness);
    }

    [Fact]
    [Trait("Req", "PRO-018")]
    public async Task PollInterval_OldStatisticsWithUnknownWait_AreUsedLikeFreshOnes()
    {
        await using var harness = NewHarness();
        harness.Statistics.Set(4_000, 0, age: TimeSpan.FromHours(1));

        var values = await ReadManyAsync(harness);

        AssertSpread(values, 16_000, 24_000);
    }

    [Theory]
    [Trait("Req", "PRO-018")]
    [InlineData(1L, 10L, 18_000, 27_000)] // a wait of 90 s; by the depth it would be 5-6 s
    [InlineData(40L, 900L, 8_000, 12_000)]
    public async Task PollInterval_EnoughClaims_FollowsTheWaitNotTheDepth(
        long depth, long claims, long low, long high)
    {
        await using var harness = NewHarness();
        harness.Statistics.Set(depth, claims);

        var values = await ReadManyAsync(harness);

        AssertSpread(values, low, high);
    }

    [Theory]
    [Trait("Req", "PRO-018")]
    [InlineData(2_000L)] // by the depth it would be 8-12 s
    [InlineData(10_000L)]
    public async Task PollInterval_TenClaimsAndALongWait_FollowsTheSlotRule(long depth)
    {
        await using var harness = NewHarness();
        harness.Statistics.Set(depth, 10);
        var taskId = Queued(harness, _slotZero);
        SetTimeInCycle(harness, 27, 25);

        var interval = await ReadIntervalAsync(harness, taskId);

        Assert.Equal(29_000, interval);
    }

    [Fact]
    [Trait("Req", "PRO-018")]
    public async Task PollInterval_UnknownWaitWithOtherClamps_ClampsTheDepthRuleTheSameWay()
    {
        await using var harness = NewHarness(o =>
        {
            o.QueuedPollIntervalMin = TimeSpan.FromSeconds(2);
            o.QueuedPollIntervalMax = TimeSpan.FromSeconds(10);
        });
        harness.Statistics.Set(1_000, 0);

        var values = await ReadManyAsync(harness);

        AssertSpread(values, 4_000, 6_000);
    }

    [Fact]
    [Trait("Req", "PRO-018")]
    [Trait("Req", "PRO-006")]
    [Trait("Req", "PRO-016")]
    public async Task UnknownWaitWithADeepQueue_ForAdmissionAndTheGauge_StaysUnknown()
    {
        await using var harness = NewHarness();
        await harness.StartAsync();
        harness.Statistics.Set(4_000, 0);

        _ = (await harness.CallToolAsync()).Success;
        harness.Statements.OnCountQueued = (_, _) => 100;
        var refused = await harness.CallToolAsync();

        Assert.Equal("owner_queue_full", refused.Data!["reason"]!.GetValue<string>());
        Assert.Equal(5, refused.Data!["retryAfterSeconds"]!.GetValue<int>());
        Assert.Null(harness.Metrics.EstimatedWaitSource!());
    }

    // At the maximum: the slot rule.

    [Theory]
    [Trait("Req", "PRO-010")]
    [Trait("Req", "PRO-017")]
    [InlineData(_slotZero, 0.0, 27_000)] // L + d = 27 s
    [InlineData(_slotZero, 3.0, 24_000)] // d = 0
    [InlineData(_slotZero, 24.0, 30_000)] // L + d = H exactly
    [InlineData(_slotZero, 25.0, 29_000)]
    [InlineData(_slotZero, 15.0, 30_000)] // past H, the slot just out of reach
    [InlineData(_slotZero, 12.0, 24_000)] // past H, nearer from L
    [InlineData(_slotHalf, 13.5, 27_000)]
    [InlineData(_slotZero, 13.5, 24_000)] // a tie: L + d - H = C - d
    [InlineData(_slotZero, 25.0005, 28_999)] // 28 999.5 ms, truncated
    public async Task PollInterval_QueuedAtTheMaximum_AimsAtTheSlotOfTheTask(string id, double time, long expected)
    {
        foreach (var waitSeconds in new long[] { 120, 5_000 })
        {
            await using var harness = NewHarness();
            harness.Statistics.Set(waitSeconds, _onePerSecond);
            var taskId = Queued(harness, id);
            SetTimeInCycle(harness, 27, (decimal)time);

            var first = await ReadIntervalAsync(harness, taskId);
            var again = await ReadIntervalAsync(harness, taskId);

            Assert.Equal(expected, first);
            Assert.Equal(expected, again);
        }
    }

    [Theory]
    [Trait("Req", "PRO-017")]
    [InlineData(1.0, 10_000)]
    [InlineData(4.5, 9_000)]
    [InlineData(5.5, 8_000)]
    public async Task PollInterval_AtAnotherMaximum_DerivesTheCycleFromTheClamps(double time, long expected)
    {
        // A = 10 s, L = 8 s, H = 10 s, C = 9 s; the slot is 4.5 s.
        await using var harness = NewHarness(o =>
        {
            o.QueuedPollIntervalMin = TimeSpan.FromSeconds(2);
            o.QueuedPollIntervalMax = TimeSpan.FromSeconds(10);
        });
        harness.Statistics.Set(120, _onePerSecond);
        var taskId = Queued(harness, _slotHalf);
        SetTimeInCycle(harness, 9, (decimal)time);

        var interval = await ReadIntervalAsync(harness, taskId);

        Assert.Equal(expected, interval);
    }

    [Fact]
    [Trait("Req", "PRO-017")]
    public async Task PollInterval_CreationReplyAtTheMaximum_FollowsTheSlotRuleOfTheNewTask()
    {
        await using var harness = NewHarness();
        harness.Statistics.Set(120, _onePerSecond);

        await AssertCreationRepliesFollowTheSlotRuleAsync(harness);
    }

    private static async Task AssertCreationRepliesFollowTheSlotRuleAsync(ProtocolHarness harness)
    {
        for (var i = 0; i < 20; i++)
        {
            var now = UnixSeconds(harness);

            var result = (await harness.CallToolAsync()).Success;

            var expected = SlotInterval(result["taskId"]!.GetValue<string>(), now);
            // The slot of a random ID is no whole number of milliseconds: truncation may differ by one.
            Assert.InRange(
                result["pollIntervalMs"]!.GetValue<long>(), (long)expected - 1, (long)expected + 1);
            harness.Time.Advance(TimeSpan.FromSeconds(1.7));
        }
    }

    [Theory]
    [Trait("Req", "PRO-017")]
    [InlineData(_slotZero, 0.0)]
    [InlineData(_slotZero, 5.0)]
    [InlineData(_slotZero, 12.0)]
    [InlineData(_slotZero, 19.0)]
    [InlineData(_slotZero, 26.0)]
    [InlineData(_slotHalf, 0.0)]
    [InlineData(_slotHalf, 7.0)]
    [InlineData(_slotHalf, 20.0)]
    [InlineData(_slotHalf, 25.5)]
    public async Task PollInterval_ClientWaitingEachAdvisedTime_ReachesItsSlotAndStays(string id, double start)
    {
        const decimal Cycle = 27;
        var slot = id == _slotZero ? 0m : 13.5m;
        await using var harness = NewHarness();
        harness.Statistics.Set(120, _onePerSecond);
        var taskId = Queued(harness, id);
        SetTimeInCycle(harness, Cycle, (decimal)start);

        var replies = new List<(long Interval, bool Lands)>();
        for (var i = 0; i < 9; i++)
        {
            var interval = await ReadIntervalAsync(harness, taskId);
            var next = UnixSeconds(harness) + (interval / 1000m);
            replies.Add((interval, next % Cycle == slot));
            harness.Time.Advance(TimeSpan.FromMilliseconds(interval));
        }

        Assert.All(replies, r => Assert.InRange(r.Interval, 24_000, 30_000));
        var landed = replies.FindIndex(r => r.Lands);
        Assert.InRange(landed, 0, 4);
        Assert.All(replies.Skip(landed + 1), r => Assert.Equal((27_000L, true), r));
    }

    [Theory]
    [Trait("Req", "PRO-017")]
    [InlineData(null)]
    [InlineData(4L)]
    [InlineData(40L)]
    [InlineData(5_000L)]
    public async Task PollInterval_MinimumEqualsMaximum_IsExactlyThatValue(long? waitSeconds)
    {
        await using var harness = NewHarness(o =>
        {
            o.QueuedPollIntervalMin = TimeSpan.FromSeconds(10);
            o.QueuedPollIntervalMax = TimeSpan.FromSeconds(10);
        });
        if (waitSeconds is { } wait)
        {
            harness.Statistics.Set(wait, _onePerSecond);
        }

        var taskId = Queued(harness);
        var read = new List<long>();
        for (var i = 0; i < 5; i++)
        {
            read.Add(await ReadIntervalAsync(harness, taskId));
            harness.Time.Advance(TimeSpan.FromSeconds(1.3));
        }

        Assert.All(read, v => Assert.Equal(10_000, v));
        // A wait above AdmissionMaxWait refuses the call.
        if (waitSeconds is null or <= 1_800)
        {
            var created = (await harness.CallToolAsync()).Success;
            Assert.Equal(10_000, created["pollIntervalMs"]!.GetValue<long>());
        }
    }
}
