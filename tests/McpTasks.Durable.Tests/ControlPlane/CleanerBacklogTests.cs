using System.Collections.Concurrent;
using McpTasks.Durable.Tests.Fakes;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

public sealed class CleanerBacklogTests
{
    private const int _timeout = 60_000;

    private static readonly TimeSpan _cleanerInterval = TimeSpan.FromSeconds(10);

    private static ControlPlaneHarness NewPlane() => new(o => o.CleanerInterval = _cleanerInterval);

    private static Func<long?> Source(ControlPlaneHarness plane) =>
        Assert.Single(plane.Metrics.CleanerBacklogSources);

    /// <summary>Each count returns its own number, 1 for the first.</summary>
    private sealed class Counter
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public long Next() => Interlocked.Increment(ref _calls);
    }

    private static Task RunUntilReportedAsync(ControlPlaneHarness plane) =>
        plane.RunUntilAsync(() => Source(plane)() is not null, TimeSpan.FromSeconds(40), "a backlog");

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-039")]
    public async Task BacklogSource_BeforeTheFirstCountReturns_ReportsNothing()
    {
        await using var plane = NewPlane();
        var gate = plane.NewGate();
        var counting = 0;
        plane.Control.OnCountDueFinishedTasks = () =>
        {
            Interlocked.Increment(ref counting);
            gate.Wait();
            return 42;
        };

        // Set at startup, before anything is started.
        var source = Source(plane);
        Assert.Null(source());
        await plane.StartActiveAsync();
        Assert.Null(source());
        await plane.RunUntilAsync(() => Volatile.Read(ref counting) == 1, TimeSpan.FromSeconds(40), "a count");
        Assert.Null(source());

        gate.Release();
        await plane.WaitForAsync(() => source() == 42, "the counted backlog to be reported");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-039")]
    public async Task BacklogSource_OverRunsAndAFence_IsSetOnce()
    {
        await using var plane = NewPlane();
        await plane.StartActiveAsync();
        await RunUntilReportedAsync(plane);
        var armed = 1;
        plane.Provider.OnHeartbeat = _ => Interlocked.Exchange(ref armed, 0) == 1 ? 0 : 1;

        await plane.RunForAsync(TimeSpan.FromSeconds(40));

        Assert.NotEmpty(plane.Metrics.FenceEvents);
        Assert.Single(plane.Metrics.CleanerBacklogSources);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-039")]
    public async Task BacklogSource_Read_DoesNoIo()
    {
        await using var plane = NewPlane();
        var counter = new Counter();
        plane.Control.OnCountDueFinishedTasks = counter.Next;
        await plane.StartActiveAsync();
        await RunUntilReportedAsync(plane);
        await plane.SettleAsync();
        var source = Source(plane);
        var activity = plane.Time.Activity;
        var counts = counter.Calls;

        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(counts, source());
        }

        // No fake was called and the clock saw no new timer.
        Assert.Equal(activity, plane.Time.Activity);
        Assert.Equal(counts, counter.Calls);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-039")]
    public async Task BacklogCount_AfterEachCleanerRun_IsMadeOnce()
    {
        await using var plane = NewPlane();
        var events = new ConcurrentQueue<char>();
        var batches = 0;
        plane.Control.OnDeleteDueFinishedTasks = size =>
        {
            events.Enqueue('D');
            // The first run needs two batches.
            return Interlocked.Increment(ref batches) == 1 ? size : 0;
        };
        plane.Control.OnCountDueFinishedTasks = () =>
        {
            events.Enqueue('C');
            return 0;
        };
        await plane.StartActiveAsync();

        await plane.RunUntilAsync(() => events.Count(e => e == 'C') >= 4, TimeSpan.FromSeconds(90), "four counts");

        var seen = new string([.. events]);
        Assert.Matches("^DDC(DC){3,}D?$", seen);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-039")]
    public async Task BacklogCount_AfterAFailedCleanerRun_IsMadeOnceTheInstanceIsLeaderAgain()
    {
        await using var plane = NewPlane();
        var events = new ConcurrentQueue<char>();
        var batches = 0;
        plane.Control.OnDeleteDueFinishedTasks = _ =>
        {
            events.Enqueue('D');
            return Interlocked.Increment(ref batches) == 1 ? throw new FakeDbException() : 0;
        };
        plane.Control.OnCountDueFinishedTasks = () =>
        {
            events.Enqueue('C');
            return 5;
        };
        await plane.StartActiveAsync();

        await plane.RunUntilAsync(() => events.Contains('C'), TimeSpan.FromSeconds(40), "a count");

        Assert.StartsWith("DC", new string([.. events]), StringComparison.Ordinal);
        var failed = plane.Log.Of(Calls.DeleteDueFinishedTasks)[0];
        Assert.Contains(
            plane.Log.Of(Calls.IsLeader),
            c => c.Sequence > failed.Sequence && c.Argument<bool>(1));
        await plane.WaitForAsync(() => Source(plane)() == 5, "the counted backlog to be reported");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-039")]
    public async Task BacklogCount_ReaperTickDueWhenTheCleanerRunEnds_RunsAfterTheReaper()
    {
        await using var plane = NewPlane();
        var events = new ConcurrentQueue<char>();
        var gate = plane.NewGate();
        var armed = 0;
        var held = 0;
        plane.Control.OnDeleteDueFinishedTasks = _ =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                Volatile.Write(ref held, 1);
                gate.Wait();
                events.Enqueue('D');
            }

            return 0;
        };
        plane.Control.OnCountDueFinishedTasks = () =>
        {
            events.Enqueue('C');
            return 0;
        };
        plane.Provider.OnMarkDeadInstances = () =>
        {
            events.Enqueue('R');
            return 0;
        };
        await plane.StartActiveAsync();
        await plane.RunUntilMoreAsync(Calls.MarkDeadInstances, 1);
        Volatile.Write(ref armed, 1);
        await plane.RunUntilAsync(() => Volatile.Read(ref held) == 1, TimeSpan.FromSeconds(30), "a held batch");

        // A reaper interval passes while the batch runs; the heartbeats go on.
        await plane.RunForAsync(TimeSpan.FromSeconds(8));
        gate.Release();
        await plane.WaitForAsync(
            () => new string([.. events]) is var s && s.IndexOf('D') is var d and >= 0 && s.IndexOf('C', d) >= 0,
            "the count after the held run");

        var after = new string([.. events]);
        after = after[after.IndexOf('D')..];
        Assert.StartsWith("DRC", after, StringComparison.Ordinal);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-039")]
    public async Task BacklogSource_LeadershipLost_ReportsNothingAndNeverTheOldValueAgain()
    {
        await using var plane = NewPlane();
        var counter = new Counter();
        plane.Control.OnCountDueFinishedTasks = counter.Next;
        await plane.StartActiveAsync();
        await RunUntilReportedAsync(plane);
        var source = Source(plane);

        plane.Control.OnIsLeader = () => false;
        await plane.RunUntilAsync(() => !plane.State.IsLeader, TimeSpan.FromSeconds(10), "the loss of leadership");
        await plane.SettleAsync();
        var old = counter.Calls;
        for (var i = 0; i < 60; i++)
        {
            await plane.AdvanceAsync(ControlPlaneHarness.Step);
            Assert.Null(source());
        }

        Assert.Equal(old, counter.Calls);
        plane.Control.OnIsLeader = () => true;
        for (var i = 0; i < 80; i++)
        {
            await plane.AdvanceAsync(ControlPlaneHarness.Step);
            var value = source();
            Assert.True(value is null || value > old, $"The old backlog {value} was reported again.");
        }

        await RunUntilReportedAsync(plane);
        Assert.True(source() > old);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-039")]
    public async Task BacklogSource_AfterAFailedLeaderStep_NeverReportsTheEarlierValue()
    {
        await using var plane = NewPlane();
        var counter = new Counter();
        plane.Control.OnCountDueFinishedTasks = counter.Next;
        await plane.StartActiveAsync();
        await RunUntilReportedAsync(plane);
        await plane.RunUntilMoreAsync(Calls.MarkDeadInstances, 1);
        await plane.SettleAsync();
        var source = Source(plane);
        var armed = 1;
        var old = 0;
        plane.Provider.OnMarkDeadInstances = () =>
        {
            if (Interlocked.Exchange(ref armed, 0) != 1)
            {
                return 0;
            }

            Volatile.Write(ref old, counter.Calls);
            throw new FakeDbException();
        };

        await plane.RunUntilAsync(() => Volatile.Read(ref armed) == 0, TimeSpan.FromSeconds(10), "the failure");
        await plane.SettleAsync();
        for (var i = 0; i < 80; i++)
        {
            var value = source();
            Assert.True(value is null || value > old, $"The earlier backlog {value} was reported again.");
            await plane.AdvanceAsync(ControlPlaneHarness.Step);
        }
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-039")]
    public async Task BacklogSource_FailedCount_ReportsNothingUntilACountSucceeds()
    {
        await using var plane = NewPlane();
        var fail = false;
        var failures = 0;
        plane.Control.OnCountDueFinishedTasks = () =>
        {
            if (Volatile.Read(ref fail))
            {
                Interlocked.Increment(ref failures);
                throw new FakeDbException();
            }

            return 11;
        };
        await plane.StartActiveAsync();
        await RunUntilReportedAsync(plane);
        var source = Source(plane);

        Volatile.Write(ref fail, true);
        await plane.RunUntilAsync(() => Volatile.Read(ref failures) > 0, TimeSpan.FromSeconds(30), "a failed count");
        await plane.SettleAsync();
        Assert.Null(source());

        Volatile.Write(ref fail, false);
        await plane.RunUntilAsync(() => source() == 11, TimeSpan.FromSeconds(30), "a new backlog");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-039")]
    [Trait("Req", "CTL-031")]
    public async Task Reaper_WhileTheBacklogCountKeepsFailing_KeepsItsInterval()
    {
        await using var plane = NewPlane();
        var failures = 0;
        plane.Control.OnCountDueFinishedTasks = () =>
        {
            Interlocked.Increment(ref failures);
            throw new FakeDbException();
        };
        await plane.StartActiveAsync();
        await plane.RunUntilMoreAsync(Calls.MarkDeadInstances, 1);

        await plane.RunForAsync(TimeSpan.FromSeconds(60));

        Assert.True(failures >= 4, $"Only {failures} counts failed.");
        var runs = plane.Log.Of(Calls.MarkDeadInstances);
        var gaps = runs.Zip(runs.Skip(1), (a, b) => plane.Between(a.At, b.At)).ToList();
        Assert.True(gaps.Count >= 9, $"Only {runs.Count} reaper runs.");
        Assert.All(gaps, gap => Assert.InRange(gap, TimeSpan.FromSeconds(3.75), TimeSpan.FromSeconds(6.75)));
    }
}
