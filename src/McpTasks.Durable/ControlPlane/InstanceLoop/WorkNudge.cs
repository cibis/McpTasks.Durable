namespace McpTasks.Durable.ControlPlane.InstanceLoop;

/// <summary>
/// A task was enqueued on this instance: ends the polling loop's idle back-off. Safe to call from any
/// thread; never blocks.
/// </summary>
/// <remarks>CTL-067, CTL-069</remarks>
internal sealed class WorkNudge
{
    private Action? _wake;
    private int _pending;

    /// <summary>Called on each nudge, by the polling loop that waits for it.</summary>
    public void Attach(Action wake) => Volatile.Write(ref _wake, wake);

    /// <summary>Records the nudge and wakes the loop, if one is attached.</summary>
    public void Nudge()
    {
        Volatile.Write(ref _pending, 1);
        Volatile.Read(ref _wake)?.Invoke();
    }

    /// <summary>A nudge came since the last <see cref="Take"/>; does not clear it.</summary>
    public bool IsPending => Volatile.Read(ref _pending) == 1;

    /// <summary>Whether a nudge came since the last call.</summary>
    public bool Take() => Interlocked.Exchange(ref _pending, 0) == 1;
}
