using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.ControlPlane.Contracts;

/// <summary>
/// Sends the events of broker mode through the registered <see cref="IMcpTaskSignalBroker"/>. Without
/// a broker it is disabled and every call completes at once without doing anything. Safe to call from
/// any thread. <see cref="TaskEnqueued"/> works in both modes.
/// </summary>
/// <remarks>CTL-051, CTL-067</remarks>
internal interface ISignalPublisher
{
    /// <summary>A broker is registered: the instance runs in broker mode (HST-046).</summary>
    /// <remarks>CTL-051</remarks>
    public bool IsEnabled { get; }

    /// <summary>
    /// Announces queued work for <paramref name="toolName"/> (a wake-up). Throws when the broker did not
    /// accept it; the caller decides whether that matters. Does nothing when disabled.
    /// </summary>
    /// <param name="toolName">The tool of the queued task.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when the broker accepted the wake-up.</returns>
    /// <remarks>CTL-051</remarks>
    public Task AnnounceWorkAsync(string toolName, CancellationToken cancellationToken);

    /// <summary>
    /// Sends <paramref name="signal"/> to the instance <paramref name="instanceId"/>. Throws when the
    /// broker did not accept it, so the caller can report a retryable error. Does nothing when disabled.
    /// </summary>
    /// <param name="instanceId">The instance that owns the task.</param>
    /// <param name="signal">The signal.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when the broker accepted the signal.</returns>
    /// <remarks>CTL-051</remarks>
    public Task NotifyAsync(Guid instanceId, McpTaskSignal signal, CancellationToken cancellationToken);

    /// <summary>
    /// Sends <paramref name="signal"/> to the current leader on the broker's leader channel. Protocol sends
    /// <see cref="McpTaskSignalKind.TaskQueued"/> after each enqueue (task id, tool name and the task's
    /// <c>expires_at</c> on the database clock); ControlPlane sends
    /// <see cref="McpTaskSignalKind.InstanceRegistered"/> itself. Throws when the broker did not accept it;
    /// the caller logs that only, as the leader's safety scan finds the task. Does nothing when disabled.
    /// </summary>
    /// <param name="signal">The signal for the leader.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when the broker accepted the signal.</returns>
    /// <remarks>
    /// The default body does nothing, so other implementations (test fakes) need no change.
    /// CTL-067, HST-049
    /// </remarks>
    public Task SendToLeaderAsync(McpTaskSignal signal, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Tells the control plane that a task was enqueued on this instance. In memory: never blocks, does
    /// no I/O and never throws. In polling mode it ends the instance loop's idle back-off, so the next
    /// tick follows at once and the loop runs at its base interval again; in broker mode it changes
    /// nothing. Call it in both modes, also when disabled.
    /// </summary>
    /// <remarks>
    /// The default body does nothing, so other implementations (test fakes) need no change.
    /// CTL-067, CTL-069
    /// </remarks>
    public void TaskEnqueued()
    {
    }
}
