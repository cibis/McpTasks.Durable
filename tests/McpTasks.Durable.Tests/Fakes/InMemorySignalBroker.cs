// Compiled into the unit tests and, linked, into both provider test projects (broker mode end to end).
using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.Tests.Fakes;

/// <summary>The failure an <see cref="InMemorySignalBroker"/> throws while it is out.</summary>
internal sealed class BrokerOutageException() : Exception("The in-memory broker is out.");

/// <summary>
/// An <see cref="IMcpTaskSignalBroker"/> in memory, with fault injection, for one or several instances
/// in one process. It meets the broker contract (HST-045, HST-049, HST-050): signals for an instance
/// that is not subscribed wait until it subscribes; wake-ups go to whichever receiver takes them; the
/// leader channel keeps its signals while no leader is subscribed, delivers to one subscriber at a
/// time (the earliest still subscribed) and gives what that one did not handle to the next. Waits (the
/// receive's <c>maxWait</c>, the delays) run on the given <see cref="TimeProvider"/>. Safe to use from
/// any thread.
/// </summary>
internal sealed class InMemorySignalBroker(TimeProvider? time = null) : IMcpTaskSignalBroker
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Queue<McpTaskWork> _work = new();
    private readonly List<TaskCompletionSource> _workWaiters = [];
    private readonly Dictionary<Guid, List<Subscription>> _subscribers = [];
    private readonly Dictionary<Guid, List<McpTaskSignal>> _held = [];
    private readonly List<McpTaskWork> _announced = [];
    private readonly List<McpTaskWork> _taken = [];
    private readonly List<(Guid InstanceId, McpTaskSignal Signal)> _sent = [];
    private readonly List<Guid> _subscribed = [];
    private readonly List<long> _failures = [];
    private readonly List<TimeSpan> _maxWaits = [];
    private readonly List<Subscription> _leaders = [];
    private readonly List<McpTaskSignal> _leaderHeld = [];
    private readonly List<McpTaskSignal> _leaderSent = [];
    private int _receiveCalls;
    private int _leaderSubscribeCalls;
    private int _dropWork;
    private int _dropSignals;
    private volatile bool _outage;

    /// <summary>While true every call throws <see cref="BrokerOutageException"/>.</summary>
    public bool Outage
    {
        get => _outage;
        set => _outage = value;
    }

    /// <summary>Every accepted wake-up is queued twice.</summary>
    public bool DuplicateWork { get; set; }

    /// <summary>Every accepted signal is delivered twice.</summary>
    public bool DuplicateSignals { get; set; }

    /// <summary>An accepted wake-up is queued only this long after it was accepted.</summary>
    public TimeSpan WorkDelay { get; set; }

    /// <summary>An accepted signal is delivered only this long after it was accepted.</summary>
    public TimeSpan SignalDelay { get; set; }

    /// <summary>
    /// Runs at the start of each <see cref="SendAsync"/>, after it is recorded and before it is
    /// accepted; it may throw (the send throws) or wait for the caller's token (a hanging send).
    /// </summary>
    public Func<Guid, McpTaskSignal, CancellationToken, Task>? BeforeSend { get; set; }

    /// <summary>Runs at the start of each <see cref="AnnounceWorkAsync"/>, as <see cref="BeforeSend"/>.</summary>
    public Func<McpTaskWork, CancellationToken, Task>? BeforeAnnounce { get; set; }

    /// <summary>Every wake-up announced, accepted or not, in order.</summary>
    public IReadOnlyList<McpTaskWork> Announced => Locked(() => _announced.ToArray());

    /// <summary>Every wake-up a receiver took, in order.</summary>
    public IReadOnlyList<McpTaskWork> Taken => Locked(() => _taken.ToArray());

    /// <summary>Every signal sent, accepted or not, in order.</summary>
    public IReadOnlyList<(Guid InstanceId, McpTaskSignal Signal)> Sent => Locked(() => _sent.ToArray());

    /// <summary>The instance of every subscription made, in order.</summary>
    public IReadOnlyList<Guid> Subscribed => Locked(() => _subscribed.ToArray());

    /// <summary>When each call that failed for an outage began, on the broker's clock.</summary>
    public IReadOnlyList<long> Failures => Locked(() => _failures.ToArray());

    /// <summary>The <c>maxWait</c> of every receive, in order.</summary>
    public IReadOnlyList<TimeSpan> MaxWaits => Locked(() => _maxWaits.ToArray());

    /// <summary>How often <see cref="ReceiveWorkAsync"/> was called.</summary>
    public int ReceiveCalls => Volatile.Read(ref _receiveCalls);

    /// <summary>The wake-ups waiting to be taken.</summary>
    public int QueuedWork => Locked(() => _work.Count);

    /// <summary>Accepts and then loses the next <paramref name="count"/> wake-ups.</summary>
    public void DropWork(int count) => Interlocked.Add(ref _dropWork, count);

    /// <summary>Accepts and then loses the next <paramref name="count"/> signals.</summary>
    public void DropSignals(int count) => Interlocked.Add(ref _dropSignals, count);

    /// <summary>Whether an instance is subscribed now.</summary>
    public bool IsSubscribed(Guid instanceId) =>
        Locked(() => _subscribers.TryGetValue(instanceId, out var list) && list.Count > 0);

    public async Task AnnounceWorkAsync(McpTaskWork work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        Locked(() => _announced.Add(work));
        ThrowIfOut();
        if (BeforeAnnounce is { } before)
        {
            await before(work, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (TryTake(ref _dropWork))
        {
            return;
        }

        var copies = DuplicateWork ? 2 : 1;
        if (WorkDelay > TimeSpan.Zero)
        {
            _ = LaterAsync(WorkDelay, () => QueueWork(work, copies));
        }
        else
        {
            QueueWork(work, copies);
        }
    }

    public async Task<McpTaskWork?> ReceiveWorkAsync(TimeSpan maxWait, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _receiveCalls);
        Locked(() => _maxWaits.Add(maxWait));
        ThrowIfOut();
        var deadline = _time.GetTimestamp() + (long)(maxWait.TotalSeconds * _time.TimestampFrequency);
        while (true)
        {
            TaskCompletionSource arrived;
            lock (_gate)
            {
                if (_work.TryDequeue(out var work))
                {
                    _taken.Add(work);
                    return work;
                }

                arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _workWaiters.Add(arrived);
            }

            var left = _time.GetElapsedTime(_time.GetTimestamp(), deadline);
            if (left <= TimeSpan.Zero)
            {
                Locked(() => _workWaiters.Remove(arrived));
                return null;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var delay = Task.Delay(left, _time, timeout.Token);
            await Task.WhenAny(arrived.Task, delay);
            await timeout.CancelAsync();
            Locked(() => _workWaiters.Remove(arrived));
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfOut();
        }
    }

    public async Task SendAsync(Guid instanceId, McpTaskSignal signal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(signal);
        Locked(() => _sent.Add((instanceId, signal)));
        ThrowIfOut();
        if (BeforeSend is { } before)
        {
            await before(instanceId, signal, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (TryTake(ref _dropSignals))
        {
            return;
        }

        var copies = DuplicateSignals ? 2 : 1;
        if (SignalDelay > TimeSpan.Zero)
        {
            _ = LaterAsync(SignalDelay, () => Deliver(instanceId, signal, copies));
        }
        else
        {
            Deliver(instanceId, signal, copies);
        }
    }

    public Task<IAsyncDisposable> SubscribeAsync(
        Guid instanceId,
        Func<McpTaskSignal, CancellationToken, Task> onSignal,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onSignal);
        ThrowIfOut();
        cancellationToken.ThrowIfCancellationRequested();
        var subscription = new Subscription(this, instanceId, onSignal);
        List<McpTaskSignal> held;
        lock (_gate)
        {
            _subscribed.Add(instanceId);
            if (!_subscribers.TryGetValue(instanceId, out var list))
            {
                list = [];
                _subscribers[instanceId] = list;
            }

            list.Add(subscription);
            held = _held.Remove(instanceId, out var waiting) ? waiting : [];
        }

        foreach (var signal in held)
        {
            subscription.Post(signal);
        }

        return Task.FromResult<IAsyncDisposable>(subscription);
    }

    public async Task SendToLeaderAsync(McpTaskSignal signal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(signal);
        Locked(() => _leaderSent.Add(signal));
        ThrowIfOut();
        if (BeforeSend is { } before)
        {
            await before(Guid.Empty, signal, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (TryTake(ref _dropSignals))
        {
            return;
        }

        var copies = DuplicateSignals ? 2 : 1;
        if (SignalDelay > TimeSpan.Zero)
        {
            _ = LaterAsync(SignalDelay, () => DeliverToLeader(signal, copies));
        }
        else
        {
            DeliverToLeader(signal, copies);
        }
    }

    private void DeliverToLeader(McpTaskSignal signal, int copies)
    {
        Subscription? leader;
        lock (_gate)
        {
            leader = _leaders.Count > 0 ? _leaders[0] : null;
            if (leader is null)
            {
                // Kept until a leader subscribes.
                for (var i = 0; i < copies; i++)
                {
                    _leaderHeld.Add(signal);
                }

                return;
            }
        }

        for (var i = 0; i < copies; i++)
        {
            leader.Post(signal);
        }
    }

    public Task<IAsyncDisposable> SubscribeLeaderAsync(
        Func<McpTaskSignal, CancellationToken, Task> onSignal,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onSignal);
        ThrowIfOut();
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _leaderSubscribeCalls);
        var subscription = new Subscription(this, Guid.Empty, onSignal, leaderChannel: true);
        lock (_gate)
        {
            _leaders.Add(subscription);
        }

        HandOverLeaderSignals();
        return Task.FromResult<IAsyncDisposable>(subscription);
    }

    /// <summary>Every signal sent on the leader channel, accepted or not, in order.</summary>
    public IReadOnlyList<McpTaskSignal> LeaderSent => Locked(() => _leaderSent.ToArray());

    /// <summary>The leader-channel subscriptions not yet disposed.</summary>
    public int LeaderSubscriptions => Locked(() => _leaders.Count);

    /// <summary>How many leader-channel subscriptions were made.</summary>
    public int LeaderSubscribeCalls => Volatile.Read(ref _leaderSubscribeCalls);

    private void HandOverLeaderSignals()
    {
        Subscription? leader;
        McpTaskSignal[] held;
        lock (_gate)
        {
            leader = _leaders.Count > 0 ? _leaders[0] : null;
            if (leader is null)
            {
                return;
            }

            held = [.. _leaderHeld];
            _leaderHeld.Clear();
        }

        foreach (var signal in held)
        {
            leader.Post(signal);
        }
    }

    private static bool TryTake(ref int counter)
    {
        while (true)
        {
            var current = Volatile.Read(ref counter);
            if (current <= 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref counter, current - 1, current) == current)
            {
                return true;
            }
        }
    }

    private void ThrowIfOut()
    {
        if (_outage)
        {
            var at = _time.GetTimestamp();
            Locked(() => _failures.Add(at));
            throw new BrokerOutageException();
        }
    }

    private async Task LaterAsync(TimeSpan delay, Action action)
    {
        await Task.Delay(delay, _time, CancellationToken.None);
        action();
    }

    private void QueueWork(McpTaskWork work, int copies)
    {
        TaskCompletionSource[] waiters;
        lock (_gate)
        {
            for (var i = 0; i < copies; i++)
            {
                _work.Enqueue(work);
            }

            waiters = [.. _workWaiters];
        }

        foreach (var waiter in waiters)
        {
            waiter.TrySetResult();
        }
    }

    private void Deliver(Guid instanceId, McpTaskSignal signal, int copies)
    {
        Subscription[] targets;
        lock (_gate)
        {
            targets = _subscribers.TryGetValue(instanceId, out var list) ? [.. list] : [];
            if (targets.Length == 0)
            {
                // The instance is away: the signal waits for its next subscription.
                if (!_held.TryGetValue(instanceId, out var waiting))
                {
                    waiting = [];
                    _held[instanceId] = waiting;
                }

                for (var i = 0; i < copies; i++)
                {
                    waiting.Add(signal);
                }

                return;
            }
        }

        foreach (var target in targets)
        {
            for (var i = 0; i < copies; i++)
            {
                target.Post(signal);
            }
        }
    }

    private void Unsubscribe(Subscription subscription, IReadOnlyList<McpTaskSignal> unhandled)
    {
        lock (_gate)
        {
            if (subscription.LeaderChannel)
            {
                _leaders.Remove(subscription);

                // Handed to this subscriber but not handled: delivered again to the next one.
                _leaderHeld.InsertRange(0, unhandled);
            }
            else if (_subscribers.TryGetValue(subscription.InstanceId, out var list))
            {
                list.Remove(subscription);
            }
        }

        if (subscription.LeaderChannel)
        {
            // The next waiting subscriber receives what was kept meanwhile.
            HandOverLeaderSignals();
        }
    }

    private T Locked<T>(Func<T> read)
    {
        lock (_gate)
        {
            return read();
        }
    }

    private void Locked(Action change)
    {
        lock (_gate)
        {
            change();
        }
    }

    /// <summary>One subscription: its signals are handled one at a time, in arrival order.</summary>
    private sealed class Subscription(
        InMemorySignalBroker owner,
        Guid instanceId,
        Func<McpTaskSignal, CancellationToken, Task> onSignal,
        bool leaderChannel = false) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Lock _chainGate = new();
        private readonly List<McpTaskSignal> _unhandled = [];
        private Task _chain = Task.CompletedTask;

        public Guid InstanceId => instanceId;

        public bool LeaderChannel => leaderChannel;

        public void Post(McpTaskSignal signal)
        {
            lock (_chainGate)
            {
                _unhandled.Add(signal);
                _chain = _chain.ContinueWith(
                    _ => HandleAsync(signal),
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default).Unwrap();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            McpTaskSignal[] unhandled;
            lock (_chainGate)
            {
                unhandled = [.. _unhandled];
                _unhandled.Clear();
            }

            owner.Unsubscribe(this, leaderChannel ? unhandled : []);
        }

        private async Task HandleAsync(McpTaskSignal signal)
        {
            if (_stop.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await onSignal(signal, _stop.Token);
                lock (_chainGate)
                {
                    _unhandled.Remove(signal);
                }
            }
            catch (Exception)
            {
                // A failed handler is the receiver's concern. On the leader channel the signal is
                // delivered again to the next subscriber if this one goes away (HST-050).
                if (!leaderChannel)
                {
                    lock (_chainGate)
                    {
                        _unhandled.Remove(signal);
                    }
                }
            }
        }
    }
}
