using McpTasks.Durable.Tests.Fakes;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

/// <summary>A failed leader step during a cleaner run that has more full batches to delete.</summary>
public sealed class CleanerFailedStepTests
{
    private const int _timeout = 60_000;

    // Above the time a test holds the leader thread, and the time budget (30 s) is not reached by then.
    private static readonly TimeSpan _cleanerInterval = TimeSpan.FromSeconds(30);

    // Longer than a reaper interval at its longest (6 s).
    private static readonly TimeSpan _held = TimeSpan.FromSeconds(8);

    private static ControlPlaneHarness NewPlane() => new(o => o.CleanerInterval = _cleanerInterval);

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-036")]
    public async Task Cleaner_ReaperStatementFailsBetweenTwoBatches_DeletesNoFurtherBatchOfTheRun()
    {
        await using var plane = NewPlane();
        var (batch, first) = await HoldFirstBatchOfARunAsync(plane);
        var armed = 1;
        plane.Provider.OnMarkDeadInstances = () =>
            Interlocked.Exchange(ref armed, 0) == 1 ? throw new FakeDbException() : 0;

        batch.Release();
        await plane.RunUntilAsync(
            () => Volatile.Read(ref armed) == 0, TimeSpan.FromSeconds(2), "the failing reaper statement");

        await AssertRunEndedAsync(plane, first, batchesOfTheRun: 1);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-036")]
    public async Task Cleaner_LeaderAgainBeforeTheNextBatch_DeletesNoFurtherBatchOfTheRun()
    {
        await using var plane = NewPlane();
        var (batch, first) = await HoldFirstBatchOfARunAsync(plane);
        var tick = plane.NewGate();
        var armed = 1;
        var failing = 0;
        plane.Provider.OnMarkDeadInstances = () =>
        {
            if (Interlocked.Exchange(ref armed, 0) != 1)
            {
                return 0;
            }

            Volatile.Write(ref failing, 1);
            tick.Wait();
            throw new FakeDbException();
        };
        batch.Release();
        await plane.RunUntilAsync(
            () => Volatile.Read(ref failing) == 1, TimeSpan.FromSeconds(2), "the failing reaper statement");
        var failed = plane.Log.Of(Calls.MarkDeadInstances)[^1];

        // The failing tick takes longer than the reaper's interval, so the next one is due at its end.
        await plane.RunForAsync(_held);
        tick.Release();

        // Without moving the clock: the instance is leader again before any further batch could be due.
        await plane.WaitForAsync(
            () => plane.Log.Of(Calls.IsLeader).Any(c => c.Sequence > failed.Sequence && c.Argument<bool>(1)),
            "the next leader check");
        await plane.SettleAsync();

        await AssertRunEndedAsync(plane, first, batchesOfTheRun: 1);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-036")]
    public async Task Cleaner_BatchFails_DeletesNoFurtherBatchOfTheRun()
    {
        await using var plane = NewPlane();
        await plane.StartActiveAsync();
        await plane.RunUntilMoreAsync(Calls.MarkDeadInstances, 1);
        await plane.SettleAsync();
        var before = plane.Log.Count(Calls.DeleteDueFinishedTasks);
        var batches = 0;
        plane.Control.OnDeleteDueFinishedTasks = size => Interlocked.Increment(ref batches) switch
        {
            1 => size,
            2 => throw new FakeDbException(),
            _ => 0,
        };

        await plane.RunUntilAsync(
            () => Volatile.Read(ref batches) >= 2, TimeSpan.FromSeconds(40), "a failed second batch");
        var first = plane.Log.Of(Calls.DeleteDueFinishedTasks)[before];

        await AssertRunEndedAsync(plane, first, batchesOfTheRun: 2);
    }

    /// <summary>
    /// Starts, lets the reaper run, and holds the first batch of the next cleaner run, which comes back
    /// full, until a reaper tick is overdue. Returns the batch's gate and its call.
    /// </summary>
    private static async Task<(Gate Batch, Call First)> HoldFirstBatchOfARunAsync(ControlPlaneHarness plane)
    {
        await plane.StartActiveAsync();
        await plane.RunUntilMoreAsync(Calls.MarkDeadInstances, 1);
        await plane.SettleAsync();
        var before = plane.Log.Count(Calls.DeleteDueFinishedTasks);
        var gate = plane.NewGate();
        var armed = 1;
        plane.Control.OnDeleteDueFinishedTasks = size =>
        {
            if (Interlocked.Exchange(ref armed, 0) != 1)
            {
                return 0;
            }

            gate.Wait();
            return size;
        };
        await plane.RunUntilAsync(
            () => plane.Log.Count(Calls.DeleteDueFinishedTasks) > before,
            TimeSpan.FromSeconds(40),
            "a held batch");
        var first = plane.Log.Of(Calls.DeleteDueFinishedTasks)[before];

        // The heartbeats go on meanwhile.
        await plane.RunForAsync(_held);
        return (gate, first);
    }

    /// <summary>
    /// The batch that follows the run's batches belongs to the next run: it comes an interval after the
    /// start of the ended one, no sooner, and does come.
    /// </summary>
    private static async Task AssertRunEndedAsync(ControlPlaneHarness plane, Call first, int batchesOfTheRun)
    {
        IReadOnlyList<Call> Later() =>
            [.. plane.Log.Of(Calls.DeleteDueFinishedTasks).Where(c => c.Sequence >= first.Sequence)];

        await plane.RunUntilAsync(
            () => Later().Count > batchesOfTheRun, TimeSpan.FromSeconds(45), "the next cleaner run");

        var next = Later()[batchesOfTheRun];
        // At most one longest reaper interval and a step of slack for the leader tick that starts it.
        Assert.InRange(
            plane.Between(first.At, next.At),
            _cleanerInterval - ControlPlaneHarness.Step,
            _cleanerInterval + TimeSpan.FromSeconds(7));
        Assert.Contains(
            plane.Log.Of(Calls.IsLeader),
            c => c.Sequence > first.Sequence && c.Sequence < next.Sequence && c.Argument<bool>(1));
    }
}
