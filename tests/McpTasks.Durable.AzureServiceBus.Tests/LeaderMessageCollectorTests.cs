// Tests wait through bounded helpers; the timeout attribute is the backstop.
#pragma warning disable xUnit1069

using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.AzureServiceBus.Tests;

/// <summary>SBR-015 and SBR-016: collecting leader signals into one message (unit tests, a manual clock, no Azure).</summary>
public sealed class LeaderMessageCollectorTests
{
    private const int _timeout = 60_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static McpTaskSignal Signal(int i = 0) =>
        new(McpTaskSignalKind.TaskQueued, Guid.NewGuid(), ToolName: "tool-" + i);

    private sealed class Rig : IAsyncDisposable
    {
        private readonly object _gate = new();
        private readonly List<IReadOnlyList<McpTaskSignal>> _batches = [];

        public Rig()
        {
            Collector = new LeaderMessageCollector(
                Time,
                async (signals, _) =>
                {
                    lock (_gate)
                    {
                        _batches.Add(signals.ToArray());
                    }

                    var hook = OnSend;
                    if (hook is not null)
                    {
                        await hook();
                    }
                });
        }

        public ManualTimeProvider Time { get; } = new();

        public LeaderMessageCollector Collector { get; }

        public Func<Task>? OnSend { get; set; }

        public IReadOnlyList<McpTaskSignal>[] Batches
        {
            get
            {
                lock (_gate)
                {
                    return _batches.ToArray();
                }
            }
        }

        public ValueTask DisposeAsync() => Collector.DisposeAsync();
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-015")]
    public async Task Add_FirstSignal_IsNotSentAloneAtOnceButAtTheEndOfTheWindow()
    {
        await using var rig = new Rig();
        var signal = Signal();

        var add = rig.Collector.AddAsync(signal, Ct);

        Assert.Empty(rig.Batches);
        Assert.False(add.IsCompleted);

        rig.Time.Advance(LeaderMessageCollector.Window - TimeSpan.FromMilliseconds(1));
        Assert.Empty(rig.Batches);

        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await add.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal([signal], Assert.Single(rig.Batches));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-015")]
    public async Task Add_SignalsInsideTheWindow_AreSentTogetherInOrderWhenTheWindowFromTheFirstEnds()
    {
        await using var rig = new Rig();
        var a = Signal(1);
        var b = Signal(2);
        var c = Signal(3);

        var addA = rig.Collector.AddAsync(a, Ct);
        rig.Time.Advance(TimeSpan.FromMilliseconds(300));
        var addB = rig.Collector.AddAsync(b, Ct);
        rig.Time.Advance(TimeSpan.FromMilliseconds(100));
        var addC = rig.Collector.AddAsync(c, Ct);
        Assert.Empty(rig.Batches);

        // The window ends 500 ms after the first signal, not after the last one.
        rig.Time.Advance(TimeSpan.FromMilliseconds(100));
        await Task.WhenAll(addA, addB, addC).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.Equal([a, b, c], Assert.Single(rig.Batches));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-015")]
    public async Task Add_SignalAfterASend_StartsTheNextWindow()
    {
        await using var rig = new Rig();
        var first = rig.Collector.AddAsync(Signal(1), Ct);
        rig.Time.Advance(LeaderMessageCollector.Window);
        await first.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        var second = rig.Collector.AddAsync(Signal(2), Ct);
        Assert.Single(rig.Batches);
        Assert.False(second.IsCompleted);
        rig.Time.Advance(LeaderMessageCollector.Window);
        await second.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.Equal([1, 1], rig.Batches.Select(b => b.Count));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-015")]
    public async Task Add_HundredSignals_AreSentAtOnceInOneBatch()
    {
        await using var rig = new Rig();
        var signals = Enumerable.Range(0, LeaderMessageCollector.MaxSignals).Select(Signal).ToArray();

        var adds = signals.Select(s => rig.Collector.AddAsync(s, Ct)).ToArray();

        await Task.WhenAll(adds).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal(signals, Assert.Single(rig.Batches));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-015")]
    public async Task Add_NinetyNineSignals_WaitForTheEndOfTheWindow()
    {
        await using var rig = new Rig();
        var adds = Enumerable.Range(0, LeaderMessageCollector.MaxSignals - 1)
            .Select(i => rig.Collector.AddAsync(Signal(i), Ct)).ToArray();

        Assert.Empty(rig.Batches);
        rig.Time.Advance(LeaderMessageCollector.Window);
        await Task.WhenAll(adds).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.Equal(99, Assert.Single(rig.Batches).Count);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-015")]
    public async Task Add_HundredAndFirstSignal_StartsANewWindow()
    {
        await using var rig = new Rig();
        var adds = Enumerable.Range(0, LeaderMessageCollector.MaxSignals)
            .Select(i => rig.Collector.AddAsync(Signal(i), Ct)).ToList();
        var extra = Signal(1000);
        adds.Add(rig.Collector.AddAsync(extra, Ct));

        await Task.WhenAll(adds.Take(LeaderMessageCollector.MaxSignals)).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Single(rig.Batches);
        Assert.False(adds[^1].IsCompleted);

        rig.Time.Advance(LeaderMessageCollector.Window);
        await adds[^1].WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal([extra], rig.Batches[1]);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-015")]
    public async Task Add_SendFails_EveryCallerOfTheBatchGetsTheSameException()
    {
        await using var rig = new Rig();
        var failure = new InvalidOperationException("boom");
        rig.OnSend = () => throw failure;
        var a = rig.Collector.AddAsync(Signal(1), Ct);
        var b = rig.Collector.AddAsync(Signal(2), Ct);

        rig.Time.Advance(LeaderMessageCollector.Window);

        var errorA = await Assert.ThrowsAsync<InvalidOperationException>(() => a.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        var errorB = await Assert.ThrowsAsync<InvalidOperationException>(() => b.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.Same(failure, errorA);
        Assert.Same(failure, errorB);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-015")]
    public async Task Add_AfterAFailedSend_TheNextBatchIsSentNormally()
    {
        await using var rig = new Rig();
        rig.OnSend = () => throw new InvalidOperationException("boom");
        var failed = rig.Collector.AddAsync(Signal(1), Ct);
        rig.Time.Advance(LeaderMessageCollector.Window);
        await Assert.ThrowsAsync<InvalidOperationException>(() => failed.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        rig.OnSend = null;

        var next = rig.Collector.AddAsync(Signal(2), Ct);
        rig.Time.Advance(LeaderMessageCollector.Window);

        await next.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal(2, rig.Batches.Length);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-015")]
    public async Task Add_CallerCancelsItsWait_TheSignalIsStillSentAndOthersAreNotAffected()
    {
        await using var rig = new Rig();
        using var cts = new CancellationTokenSource();
        var cancelled = Signal(1);
        var other = Signal(2);
        var addCancelled = rig.Collector.AddAsync(cancelled, cts.Token);
        var addOther = rig.Collector.AddAsync(other, Ct);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => addCancelled);
        Assert.Empty(rig.Batches);

        rig.Time.Advance(LeaderMessageCollector.Window);
        await addOther.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.Equal([cancelled, other], Assert.Single(rig.Batches));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-015")]
    public async Task Add_WhileASendIsUnderWay_IsNotBlockedAndGoesIntoTheNextWindow()
    {
        // A send never runs inside the lock.
        await using var rig = new Rig();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnSend = () => gate.Task;
        var first = rig.Collector.AddAsync(Signal(1), Ct);
        var advance = Task.Run(() => rig.Time.Advance(LeaderMessageCollector.Window), Ct);
        await Eventually.WaitAsync(() => rig.Batches.Length == 1, "the send under way");

        var second = await Task.Run(() => Task.FromResult(rig.Collector.AddAsync(Signal(2), Ct)), Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.False(first.IsCompleted);

        gate.SetResult();
        await advance;
        await first.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        rig.Time.Advance(LeaderMessageCollector.Window);
        await Eventually.WaitAsync(() => rig.Batches.Length == 2, "the second window");
        Assert.Equal(2, rig.Batches.Length);
        _ = second;
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-015")]
    public async Task Add_ManyParallelCalls_EverySignalIsSentOnceInBatchesOfAtMostHundred()
    {
        await using var rig = new Rig();
        const int calls = 450;
        var signals = Enumerable.Range(0, calls).Select(Signal).ToArray();

        var adds = signals.Select(s => Task.Run(() => Task.FromResult(rig.Collector.AddAsync(s, Ct)), Ct)).ToArray();
        var tasks = await Task.WhenAll(adds);
        rig.Time.Advance(LeaderMessageCollector.Window);
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        var sent = rig.Batches.SelectMany(b => b).ToArray();
        Assert.Equal(calls, sent.Length);
        Assert.Equal(signals.OrderBy(s => s.TaskId), sent.OrderBy(s => s.TaskId));
        Assert.All(rig.Batches, b => Assert.InRange(b.Count, 1, LeaderMessageCollector.MaxSignals));
        Assert.True(rig.Batches.Length <= (calls / LeaderMessageCollector.MaxSignals) + 2);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-016")]
    public async Task Dispose_CollectedSignals_AreSentAtOnceAndTheirCallersComplete()
    {
        var rig = new Rig();
        var a = Signal(1);
        var b = Signal(2);
        var addA = rig.Collector.AddAsync(a, Ct);
        var addB = rig.Collector.AddAsync(b, Ct);
        Assert.Empty(rig.Batches);

        await rig.DisposeAsync();

        Assert.Equal([a, b], Assert.Single(rig.Batches));
        await Task.WhenAll(addA, addB).WaitAsync(TimeSpan.FromSeconds(20), Ct);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-016")]
    public async Task Dispose_NothingCollected_SendsNothing()
    {
        var rig = new Rig();

        await rig.DisposeAsync();

        Assert.Empty(rig.Batches);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-016")]
    public async Task Dispose_SendUnderWay_WaitsForItAtMostFiveSeconds()
    {
        var rig = new Rig();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnSend = () => gate.Task;
        _ = rig.Collector.AddAsync(Signal(1), Ct);

        var dispose = rig.DisposeAsync().AsTask();
        await Eventually.WaitAsync(() => rig.Batches.Length == 1, "the flush send");
        Assert.False(dispose.IsCompleted);

        rig.Time.Advance(LeaderMessageCollector.FlushTimeout - TimeSpan.FromMilliseconds(1));
        Assert.False(dispose.IsCompleted);

        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await dispose.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        gate.SetResult();
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-016")]
    public async Task Dispose_Twice_SendsNothingTheSecondTimeAndNoTimerRunsAfterwards()
    {
        var rig = new Rig();
        _ = rig.Collector.AddAsync(Signal(1), Ct);
        await rig.DisposeAsync();

        await rig.DisposeAsync();
        rig.Time.Advance(TimeSpan.FromMinutes(1));

        Assert.Single(rig.Batches);
        Assert.Equal(0, rig.Time.ActiveTimers);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "SBR-016")]
    public async Task Add_AfterDispose_SendsThatSignalAloneAtOnce()
    {
        var rig = new Rig();
        await rig.DisposeAsync();
        var a = Signal(1);
        var b = Signal(2);

        await rig.Collector.AddAsync(a, Ct);
        await rig.Collector.AddAsync(b, Ct);

        Assert.Equal(2, rig.Batches.Length);
        Assert.Equal([a], rig.Batches[0]);
        Assert.Equal([b], rig.Batches[1]);
        Assert.Equal(0, rig.Time.ActiveTimers);
    }
}
