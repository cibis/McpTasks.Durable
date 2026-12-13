namespace McpTasks.Durable.ControlPlane.Contracts;

/// <summary>
/// What this instance currently knows about itself. Every value is held in memory: reading it never
/// blocks or does I/O. Safe to call from any thread. Each property is read on its own, so two reads
/// may see different moments.
/// </summary>
/// <remarks>
/// Every <see cref="long"/> time is a monotonic <see cref="TimeProvider.GetTimestamp"/> value,
/// comparable only with other values from the same <see cref="TimeProvider"/>.
/// <para>CTL-010…016</para>
/// </remarks>
internal interface IInstanceState
{
    /// <summary>
    /// The <c>instance_id</c> of the latest registration; <see cref="Guid.Empty"/> before the first
    /// one. It changes when a fenced instance registers anew.
    /// </summary>
    /// <remarks>CTL-010, CTL-015</remarks>
    public Guid InstanceId { get; }

    /// <summary>
    /// The instance is registered and, as far as it knows, its row is active: false before the first
    /// registration, while fenced, and once drained. Stays true while draining.
    /// </summary>
    /// <remarks>CTL-010, CTL-041, CTL-042</remarks>
    public bool IsActive { get; }

    /// <summary>
    /// The instance has fenced itself and has not yet registered anew. While true it claims nothing
    /// and refuses calls.
    /// </summary>
    /// <remarks>CTL-012, CTL-014, CTL-015</remarks>
    public bool IsFenced { get; }

    /// <summary>A drain has started. It never becomes false again.</summary>
    /// <remarks>CTL-040</remarks>
    public bool IsDraining { get; }

    /// <summary>
    /// The last leader check found this instance to be the leader. False while the instance is not
    /// active, and after a failed leader step. Two instances may both see true for one tick; with the
    /// scheduled leader of broker mode, until the old leader's next read of the live instances.
    /// </summary>
    /// <remarks>CTL-030, CTL-059</remarks>
    public bool IsLeader { get; }

    /// <summary>
    /// When the last successful heartbeat <b>started</b>; a successful registration counts as one.
    /// Null before the first.
    /// </summary>
    /// <remarks>CTL-013</remarks>
    public long? LastHeartbeatStart { get; }

    /// <summary>
    /// When the heartbeat thread last began an iteration, whether or not the database answered. Null
    /// before the first. This is the liveness signal.
    /// </summary>
    /// <remarks>CTL-016</remarks>
    public long? HeartbeatThreadLastTick { get; }

    /// <summary>
    /// When the control plane last got an answer from the database. Null if it never has. In broker
    /// mode, while the broker is reported unreachable, no later than the start of that outage, and
    /// null from each registration until the broker coordinator has subscribed for it, so the
    /// instance is not ready.
    /// </summary>
    /// <remarks>CTL-015, CTL-055, CTL-070</remarks>
    public long? DatabaseLastReachable { get; }

    /// <summary>
    /// <see cref="LastHeartbeatStart"/> plus <c>SelfFenceAfter</c>: the time the instance fences if
    /// no further heartbeat succeeds. Each success moves it later. Once fenced, it does not lie in
    /// the future: a fence before that time, as when a heartbeat updates zero rows, brings it forward
    /// to the time of the fence. Null before the first registration.
    /// </summary>
    /// <remarks>CTL-013, CTL-014</remarks>
    public long? SelfFenceDeadline { get; }

    /// <summary>
    /// Cancelled when the current registration is fenced. Each registration has its own token, so
    /// read it again after <see cref="InstanceId"/> changes. Before the first registration it is the
    /// first registration's token. Callbacks must return quickly and must not throw.
    /// </summary>
    /// <remarks>CTL-014, CTL-015</remarks>
    public CancellationToken FenceToken { get; }
}
