namespace McpTasks.Durable.ControlPlane.InstanceLoop;

/// <summary>
/// The tasks this process claimed in the last 15 minutes, which the heartbeat reports. It spans
/// registrations. Safe to call from any thread.
/// </summary>
/// <remarks>CTL-011, CTL-028</remarks>
internal sealed class ClaimWindow(TimeProvider timeProvider)
{
    private static readonly TimeSpan Length = TimeSpan.FromMinutes(15);

    private readonly Lock _gate = new();
    private readonly Queue<(long At, int Tasks)> _claims = new();
    private int _total;

    public void Record(int tasks)
    {
        if (tasks <= 0)
        {
            return;
        }

        lock (_gate)
        {
            Trim();
            _claims.Enqueue((timeProvider.GetTimestamp(), tasks));
            _total += tasks;
        }
    }

    public int Count()
    {
        lock (_gate)
        {
            Trim();
            return _total;
        }
    }

    private void Trim()
    {
        while (_claims.TryPeek(out var oldest) && timeProvider.GetElapsedTime(oldest.At) >= Length)
        {
            _total -= _claims.Dequeue().Tasks;
        }
    }
}
