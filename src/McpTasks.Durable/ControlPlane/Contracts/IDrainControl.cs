namespace McpTasks.Durable.ControlPlane.Contracts;

/// <summary>Starts the drain of this instance and reports its progress. Safe to call from any thread.</summary>
/// <remarks>CTL-040…045</remarks>
internal interface IDrainControl
{
    /// <summary>
    /// Starts the drain: the instance becomes not ready and stops claiming, while the heartbeat and
    /// the instance loop keep running. Does not wait for the drain and does no I/O on the calling
    /// thread. Calls after the first are ignored and do not move the deadline. Stopping the host also
    /// starts the drain.
    /// </summary>
    /// <remarks>CTL-040, CTL-041, CTL-044</remarks>
    public void BeginDrain();

    /// <summary>
    /// When the remaining tasks are cancelled and moved as drained: the first
    /// <see cref="BeginDrain"/> plus the termination grace period minus <c>DrainSafetyMargin</c>,
    /// never before that call. A monotonic <see cref="TimeProvider.GetTimestamp"/> value, comparable
    /// only with other values from the same <see cref="TimeProvider"/>. Null until a drain starts.
    /// </summary>
    /// <remarks>CTL-042</remarks>
    public long? DrainDeadline { get; }

    /// <summary>
    /// Completes after the deadline, when the instance row has been marked dead (reason drained, or
    /// fenced if the instance is fenced then) or there is no row to mark because the instance never
    /// registered. The same task on every read, also before a drain starts. It does not complete
    /// while the row cannot be marked, or before the hosted service has started, so a caller bounds
    /// its wait.
    /// </summary>
    /// <remarks>CTL-042, CTL-045</remarks>
    public Task Completion { get; }
}
