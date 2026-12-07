using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Tests.Fakes;

/// <summary>
/// An instance the test drives. By default it is registered, healthy and its self-fence deadline is
/// always 75 s ahead, as with heartbeats that keep succeeding.
/// </summary>
internal sealed class FakeInstanceState(FakeTimeProvider time) : IInstanceState, IDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _fence = new();
    private Guid _instanceId = StorageIds.NewInstanceId();
    private bool _fenced;
    private long? _deadline;

    public Guid InstanceId
    {
        get
        {
            lock (_gate)
            {
                return _instanceId;
            }
        }
    }

    public bool IsActive => !IsFenced;

    public bool IsFenced
    {
        get
        {
            lock (_gate)
            {
                return _fenced;
            }
        }
    }

    public bool IsDraining => false;

    public bool IsLeader => false;

    public long? LastHeartbeatStart => time.GetTimestamp();

    public long? HeartbeatThreadLastTick => time.GetTimestamp();

    public long? DatabaseLastReachable => time.GetTimestamp();

    public long? SelfFenceDeadline
    {
        get
        {
            lock (_gate)
            {
                return _deadline ?? time.GetTimestamp() + TimeSpan.FromSeconds(75).Ticks;
            }
        }
    }

    public CancellationToken FenceToken => _fence.Token;

    /// <summary>Stops the deadline moving: it now lies <paramref name="fromNow"/> ahead.</summary>
    public long SetDeadline(TimeSpan fromNow)
    {
        lock (_gate)
        {
            var deadline = time.GetTimestamp() + fromNow.Ticks;
            _deadline = deadline;
            return deadline;
        }
    }

    /// <summary>Marks the instance fenced. Cancelling local work is the caller's part.</summary>
    public void Fence()
    {
        lock (_gate)
        {
            _fenced = true;
            _deadline = time.GetTimestamp();
        }

        _fence.Cancel();
    }

    public void Dispose() => _fence.Dispose();

    /// <summary>Gives the instance a new id, as a registration after a fence does.</summary>
    public void RegisterAnew()
    {
        lock (_gate)
        {
            _instanceId = StorageIds.NewInstanceId();
            _fenced = false;
            _deadline = null;
        }
    }
}
