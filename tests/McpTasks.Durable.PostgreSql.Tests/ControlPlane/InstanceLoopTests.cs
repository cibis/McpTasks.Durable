// Compiled into both provider test projects.
using System.Diagnostics;
using McpTasks.Durable.Storage.Contracts;

#if SQLSERVER_TESTS
namespace McpTasks.Durable.SqlServer.Tests.ControlPlane;
#else
namespace McpTasks.Durable.PostgreSql.Tests.ControlPlane;
#endif

/// <summary>The poll and the admission statistics of a running instance.</summary>
public sealed class InstanceLoopTests(TestServer server) : IServerTests
{
    /// <summary>Above every random id, so that this row never makes it the leader.</summary>
    private static readonly Guid Highest = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "CTL-020")]
    public async Task Poll_EveryInterval_HandsOnTheAnsweredRequestsOfItsOwnTasksOnly()
    {
        await using var db = await CreateAsync(server);
        var foreign = await db.RegisterAsync(Highest);
        var foreignTask = await db.ClaimNewAsync(foreign);
        await using var plane = new RunningControlPlane(
            db.Database.App, options => options.InstanceLoopInterval = TimeSpan.FromMilliseconds(500));
        var task = await ClaimByAsync(db, plane);
        Guid answered = Guid.NewGuid(), unanswered = Guid.NewGuid(), foreignRequest = Guid.NewGuid();
        Assert.True(await db.AskAsync(task, plane.State.InstanceId, answered));
        Assert.True(await db.AskAsync(task, plane.State.InstanceId, unanswered));
        Assert.True(await db.AskAsync(foreignTask, foreign, foreignRequest));

        await db.AnswerAsync(foreignTask, foreignRequest);
        await db.AnswerAsync(task, answered);

        await UntilAsync(() => plane.Executor.Deliveries.Count >= 11, "eleven polls with the answer");
        var deliveries = plane.Executor.Deliveries.Take(11).ToArray();
        Assert.All(deliveries, d => Assert.Equal((task, answered), (d.TaskId, d.RequestId)));

        // A delivery is seen when its poll has returned, so a gap is the interval (500 ms +- 20 %)
        // plus the change in the time a tick and its statement took. Load can stretch one tick,
        // which makes one gap long and, where the interval runs from start to start, the next one
        // short. So two of the ten gaps may lie outside the wide range, and the median, which such
        // a stall does not move, is held closer to the interval.
        var gaps = deliveries.Zip(deliveries.Skip(1), (a, b) => Stopwatch.GetElapsedTime(a.At, b.At))
            .Order()
            .ToArray();
        var seen = string.Join(", ", gaps.Select(gap => (int)gap.TotalMilliseconds));
        var outside = gaps.Count(gap =>
            gap < TimeSpan.FromMilliseconds(350) || gap > TimeSpan.FromMilliseconds(900));
        Assert.True(outside <= 2, $"{outside} gaps outside 350 to 900 ms: {seen}");
        var median = (gaps[4] + gaps[5]) / 2;
        Assert.True(
            median >= TimeSpan.FromMilliseconds(375) && median <= TimeSpan.FromMilliseconds(750),
            $"Median gap {median.TotalMilliseconds} ms of: {seen}");
    }

    [Fact]
    [Trait("Req", "CTL-020")]
    [Trait("Req", "CTL-021")]
    public async Task Poll_RegistryEntries_AreCancelledUnlessTheTaskIsActiveOnThisInstance()
    {
        await using var db = await CreateAsync(server);
        var foreign = await db.RegisterAsync(Highest);
        var foreignTask = await db.ClaimNewAsync(foreign);
        await using var plane = new RunningControlPlane(db.Database.App);
        var working = await ClaimByAsync(db, plane);
        var waiting = await ClaimByAsync(db, plane);
        Assert.True(await db.AskAsync(waiting, plane.State.InstanceId, Guid.NewGuid()));
        var unknown = StorageIds.NewTaskId();

        foreach (var task in new[] { working, waiting, foreignTask, unknown })
        {
            plane.Registry.Add(task);
        }

        await UntilAsync(() => plane.Registry.Cancelled.Count(t => t == unknown) >= 3, "three polls");
        var cancelled = plane.Registry.Cancelled.ToArray();
        Assert.Contains(foreignTask, cancelled);
        Assert.DoesNotContain(working, cancelled);
        Assert.DoesNotContain(waiting, cancelled);
    }

    [Fact]
    [Trait("Req", "CTL-028")]
    public async Task Statistics_AfterARefresh_GiveDepthOldestAgeAndTheClaimsOfActiveInstances()
    {
        await using var db = await CreateAsync(server);
        var busy = await db.RegisterAsync();
        var late = await db.RegisterAsync();
        var dead = await db.RegisterAsync();
        await db.Admin.ExecuteAsync($"UPDATE mcptasks.instances SET claims_15m = 20 WHERE instance_id = '{busy}'");
        await db.Admin.ExecuteAsync($"UPDATE mcptasks.instances SET claims_15m = 10 WHERE instance_id = '{late}'");
        await db.SetTimeAsync("instances", "lease_expires_at", -3600, $"instance_id = '{late}'");
        await db.Admin.ExecuteAsync(
            "UPDATE mcptasks.instances SET claims_15m = 40, state = 'dead', dead_reason = 'expired' " +
            $"WHERE instance_id = '{dead}'");
        var aged = await db.EnqueueAsync();
        await db.EnqueueAsync();
        await db.EnqueueAsync();
        await db.SetTimeAsync("active_tasks", "queued_at", -100, $"task_id = '{aged}'");
        // No reaper, which would mark the expired row dead.
        await using var plane = new RunningControlPlane(
            db.Database.App, options => options.ReaperReconnectGrace = Hour);

        await plane.StartActiveAsync();

        await UntilAsync(() => plane.Statistics.TryGetLatest(out _, out _), "the first refresh");
        Assert.True(plane.Statistics.TryGetLatest(out var statistics, out var age));
        Assert.Equal((3L, 30L, 30L), (statistics.Depth, statistics.Claims15mSum, statistics.ClaimsInWindow));
        Assert.InRange(statistics.OldestQueuedAge!.Value, TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(130));
        Assert.InRange(age, TimeSpan.Zero, TimeSpan.FromSeconds(3));
    }

    [Fact]
    [Trait("Req", "CTL-028")]
    public async Task Statistics_WhileRunning_AreRefreshedEveryInterval()
    {
        await using var db = await CreateAsync(server);
        await using var plane = new RunningControlPlane(
            db.Database.App, options => options.AdmissionStatisticsInterval = TimeSpan.FromSeconds(2));
        await plane.StartActiveAsync();
        var reads = new List<DateTimeOffset>();
        var depths = new List<long>();
        var clock = Stopwatch.StartNew();

        // One more task after each refresh, which the next one has to show.
        while (reads.Count < 4)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"Only {reads.Count} refreshes.");
            if (plane.Statistics.TryGetLatest(out var statistics, out var age) &&
                (reads.Count == 0 || statistics.ReadAt != reads[^1]))
            {
                reads.Add(statistics.ReadAt);
                depths.Add(statistics.Depth);
                await db.EnqueueAsync();
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), Token);
        }

        Assert.Equal([0L, 1L, 2L, 3L], depths);
        // Refreshes run at a fixed rate from start to start and each read is stamped when it completes,
        // so the span between two reads is the number of intervals times the interval plus the
        // difference of the durations of the last and the first statement. The first refresh runs right
        // after the instance starts, so it can take longer (a new connection), which shortens the first
        // gap; the first refresh is therefore not used for the span. The span from the second to the
        // fourth refresh is two intervals (4 s), at least 3.5 s and at most 6 s. Each of the two gaps
        // after the second refresh is at least half an interval: a double refresh still fails.
        var gaps = reads.Zip(reads.Skip(1), (from, to) => to - from).ToList();
        var span = reads[3] - reads[1];
        var report = TimingReport.Write(
            nameof(Statistics_WhileRunning_AreRefreshedEveryInterval),
            ("gaps_ms", TimingReport.List(gaps)),
            ("span2to4_ms", TimingReport.Ms(span)),
            ("bounds", $"span2to4 {TimingReport.Bounds(3.5, 6)}, gap2+gap3 >= 3000, gap1 not checked"));
        Assert.True(
            span >= TimeSpan.FromSeconds(3.5) && span <= TimeSpan.FromSeconds(6), report);
        // A delayed refresh is followed by an early one on a loaded runner: bound the two gaps together
        // (two intervals, 3.2 s at least); a double refresh still fails.
        Assert.True(gaps[1] + gaps[2] >= TimeSpan.FromSeconds(3), report);
    }

    /// <summary>Starts the instance if need be and lets it claim one new task.</summary>
    private static async Task<Guid> ClaimByAsync(ProviderDatabase db, RunningControlPlane plane)
    {
        if (!plane.State.IsActive)
        {
            await plane.StartActiveAsync();
        }

        var task = await db.EnqueueAsync();
        plane.Catalog.ToolNames = [Tool];
        await UntilAsync(() => plane.Executor.Started.Contains(task), "the claim");
        plane.Catalog.ToolNames = [];
        return task;
    }
}
