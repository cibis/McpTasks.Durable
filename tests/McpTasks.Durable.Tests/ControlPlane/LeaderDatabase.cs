using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.ControlPlane;

/// <summary>
/// A control plane in broker mode over the in-memory broker, with what the scheduled leader reads
/// (STO-056…059) kept here. The database's clock starts at <see cref="Epoch"/>, far from the fake wall
/// clock, and runs with the fake monotonic clock: a leader that used the local wall clock for its
/// timers would fire them at the wrong time.
/// </summary>
internal sealed class LeaderDatabase : IAsyncDisposable
{
    public static readonly DateTimeOffset Epoch = new(2031, 5, 6, 7, 0, 0, TimeSpan.Zero);

    private readonly Lock _gate = new();
    private readonly long _start;
    private readonly Dictionary<Guid, DateTimeOffset> _others = [];
    private readonly SortedDictionary<Guid, UnfinishedTask> _tasks = [];
    private Guid? _otherLeader;
    private bool _selfLive = true;
    private DateTimeOffset? _earliestDeleteAfter;
    private string[] _staleTools = [];

    public LeaderDatabase(Action<DurableTasksOptions>? configure = null)
    {
        Plane = new ControlPlaneHarness(
            o =>
            {
                // A heartbeat every 5 s keeps the reaper's heartbeat window (10 s) met throughout,
                // and a short reconnect grace lets the first reaper steps run soon (CTL-031).
                o.HeartbeatIntervalSeconds = 5;
                o.ReaperReconnectGrace = TimeSpan.FromSeconds(1);
                configure?.Invoke(o);
            },
            broker: time => new InMemorySignalBroker(time));
        _start = Plane.Now;
        Plane.Control.OnReadLiveInstances = ReadLive;
        Plane.Control.OnReadUnfinishedTasks = ReadPage;
        Plane.Control.OnReadUnfinishedTask = ReadTask;
        Plane.Control.OnReadStaleQueuedTools = _ =>
        {
            OnStaleRead();
            lock (_gate)
            {
                return new StaleQueuedTools([.. _staleTools], Now);
            }
        };
        Plane.Control.OnReadEarliestDeleteAfter = () =>
        {
            lock (_gate)
            {
                return new EarliestDeleteAfter(_earliestDeleteAfter, Now);
            }
        };
    }

    public ControlPlaneHarness Plane { get; }

    public InMemorySignalBroker Broker => Plane.InMemoryBroker;

    /// <summary>The database's now.</summary>
    public DateTimeOffset Now => Epoch + Plane.Between(_start, Plane.Now);

    /// <summary>Runs before a read of the unfinished tasks returns; may throw.</summary>
    public Action OnPageRead { get; set; } = static () => { };

    /// <summary>Runs before a read of one task returns; may throw.</summary>
    public Action<Guid> OnTaskRead { get; set; } = static _ => { };

    /// <summary>Runs before a read of the stale queued tools returns; may throw.</summary>
    public Action OnStaleRead { get; set; } = static () => { };

    /// <summary>The tool names the read of the stale queued tools (STO-061) returns.</summary>
    public string[] StaleTools
    {
        set
        {
            lock (_gate)
            {
                _staleTools = value;
            }
        }
    }

    /// <summary>The fake monotonic timestamp at which the database's clock shows <paramref name="time"/>.</summary>
    public long At(DateTimeOffset time) => Plane.After(_start, time - Epoch);

    /// <summary>When a timer set on <paramref name="time"/> fires: 2 s after it.</summary>
    public long FiresAt(DateTimeOffset time) => At(time + TimeSpan.FromSeconds(2));

    /// <summary>Whether this instance's own row is live (a live own row with no lower id leads).</summary>
    public bool SelfLive
    {
        set
        {
            lock (_gate)
            {
                _selfLive = value;
            }
        }
    }

    /// <summary>Adds or renews another live instance; returns its lease end.</summary>
    public DateTimeOffset SetOther(Guid instance, TimeSpan leaseLeft, bool leads = false)
    {
        lock (_gate)
        {
            var end = Now + leaseLeft;
            _others[instance] = end;
            if (leads)
            {
                _otherLeader = instance;
            }

            return end;
        }
    }

    /// <summary>The other instance's row is no longer live.</summary>
    public void RemoveOther(Guid instance)
    {
        lock (_gate)
        {
            _others.Remove(instance);
            if (_otherLeader == instance)
            {
                _otherLeader = null;
            }
        }
    }

    /// <summary>Adds or replaces an unfinished task; returns it.</summary>
    public UnfinishedTask SetTask(Guid taskId, bool queued, TimeSpan expiresIn, string tool = "echo")
    {
        lock (_gate)
        {
            var task = new UnfinishedTask(taskId, tool, queued, Now + expiresIn);
            _tasks[taskId] = task;
            return task;
        }
    }

    /// <summary>The queued task was claimed.</summary>
    public void Claim(Guid taskId)
    {
        lock (_gate)
        {
            _tasks[taskId] = _tasks[taskId] with { IsQueued = false };
        }
    }

    /// <summary>The task ended: it has no active row any more.</summary>
    public void RemoveTask(Guid taskId)
    {
        lock (_gate)
        {
            _tasks.Remove(taskId);
        }
    }

    public DateTimeOffset? EarliestDeleteAfter
    {
        set
        {
            lock (_gate)
            {
                _earliestDeleteAfter = value;
            }
        }
    }

    public Task SendToLeaderAsync(McpTaskSignal signal) =>
        Broker.SendToLeaderAsync(signal, TestContext.Current.CancellationToken);

    /// <summary>Starts and waits until the instance leads and is subscribed to the leader channel.</summary>
    public async Task StartLeadingAsync()
    {
        await Plane.StartActiveAsync();
        await Plane.RunUntilAsync(
            () => Plane.State.IsLeader && Broker.LeaderSubscriptions == 1,
            TimeSpan.FromSeconds(10),
            "the instance to lead");
    }

    /// <summary>Waits until each reaper step of the full check has run at least once.</summary>
    public Task FullCheckReapedAsync() =>
        Plane.RunUntilAsync(
            () => Plane.Log.Count(Calls.Sweep) >= 1 && Plane.Log.Count(Calls.Expire) >= 1,
            TimeSpan.FromSeconds(30),
            "the reaper steps of the full check");

    public ValueTask DisposeAsync() => Plane.DisposeAsync();

    private LiveInstances ReadLive()
    {
        lock (_gate)
        {
            var now = Now;
            var instances = new List<InstanceLease>();
            if (_otherLeader is { } other)
            {
                instances.Add(new InstanceLease(other, _others[other]));
            }

            if (_selfLive)
            {
                instances.Add(new InstanceLease(Plane.State.InstanceId, now + TimeSpan.FromSeconds(90)));
            }

            instances.AddRange(
                _others.Where(o => o.Key != _otherLeader && o.Value > now)
                    .Select(o => new InstanceLease(o.Key, o.Value)));
            var live = instances.Where(i => i.LeaseExpiresAt > now).ToList();
            return new LiveInstances(live, live.Count > 0 ? live[0].InstanceId : null, now);
        }
    }

    private UnfinishedTasksPage ReadPage(Guid? after, int batchSize)
    {
        OnPageRead();
        lock (_gate)
        {
            var page = _tasks.Values
                .Where(t => after is null || t.TaskId.CompareTo(after.Value) > 0)
                .Take(batchSize)
                .ToList();
            return new UnfinishedTasksPage(page, Now);
        }
    }

    private UnfinishedTask? ReadTask(Guid taskId)
    {
        OnTaskRead(taskId);
        lock (_gate)
        {
            return _tasks.GetValueOrDefault(taskId);
        }
    }
}
