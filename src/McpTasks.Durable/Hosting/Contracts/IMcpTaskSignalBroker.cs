namespace McpTasks.Durable.Hosting.Contracts;

/// <summary>
/// Carries the events between instances that otherwise come from polling the database: a wake-up
/// when work is queued, and signals for one instance (a task was cancelled, an answer arrived, a task
/// ended elsewhere), and a leader channel (an instance started, a task was queued). Optional: a host or a broker package registers one in DI, before or after
/// <c>WithDurableTasks</c>; its presence switches the instance to broker mode. Without one the
/// instance polls the database as before.
/// </summary>
/// <remarks>
/// <para>The contract every broker must meet:</para>
/// <list type="bullet">
/// <item>Signals are delivered at least once; the library's handlers are idempotent, so a duplicate is harmless.</item>
/// <item>Work messages are wake-ups only: they may be lost or duplicated. The instance then runs its
/// normal claim, and the leader re-announces queued work that waits too long.</item>
/// <item>A signal for an instance waits while that instance is briefly away (not subscribed) and may
/// expire after the lease (90 s by default): an instance gone longer is dead and its tasks are failed anyway.</item>
/// <item>No ordering is guaranteed; every handler reads the database before acting.</item>
/// <item>Messages carry ids, tool names and a time only, never payloads: the database stays the single source.</item>
/// <item>The leader channel keeps a signal until the current leader receives it, and has at most one
/// receiving subscriber in the whole deployment at a time (<see cref="SendToLeaderAsync"/>,
/// <see cref="SubscribeLeaderAsync"/>).</item>
/// <item><see cref="SendAsync"/> and <see cref="SendToLeaderAsync"/> throw when the signal could not be accepted, so the caller can report
/// a retryable error.</item>
/// </list>
/// <para>Broker mode is supported and optional with every provider (PostgreSQL, SQL Server and
/// Azure SQL). HST-045, HST-046, HST-049, HST-050.</para>
/// </remarks>
public interface IMcpTaskSignalBroker
{
    /// <summary>
    /// Announces queued work to the instances that serve <see cref="McpTaskWork.ToolName"/> (a topic).
    /// </summary>
    /// <param name="work">The wake-up.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when the broker accepted the message.</returns>
    /// <remarks>HST-045</remarks>
    public Task AnnounceWorkAsync(McpTaskWork work, CancellationToken cancellationToken);

    /// <summary>
    /// Takes one wake-up, waiting at most <paramref name="maxWait"/>. An instance calls it only when it
    /// has a free slot, so a message it does not take stays for another instance.
    /// </summary>
    /// <param name="maxWait">The longest time to wait for a message.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The wake-up, or null when none arrived within <paramref name="maxWait"/>.</returns>
    /// <remarks>HST-045</remarks>
    public Task<McpTaskWork?> ReceiveWorkAsync(TimeSpan maxWait, CancellationToken cancellationToken);

    /// <summary>Sends a signal to one instance.</summary>
    /// <param name="instanceId">The receiving instance.</param>
    /// <param name="signal">The signal.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when the broker accepted the signal.</returns>
    /// <exception cref="Exception">Any exception when the signal could not be accepted.</exception>
    /// <remarks>HST-045</remarks>
    public Task SendAsync(Guid instanceId, McpTaskSignal signal, CancellationToken cancellationToken);

    /// <summary>
    /// Starts receiving the signals sent to <paramref name="instanceId"/>; signals sent while the
    /// instance was briefly away are delivered too.
    /// </summary>
    /// <param name="instanceId">This instance.</param>
    /// <param name="onSignal">Called for each signal; idempotent.</param>
    /// <param name="cancellationToken">Cancels the subscription start.</param>
    /// <returns>A handle; disposing it stops receiving.</returns>
    /// <remarks>HST-045</remarks>
    public Task<IAsyncDisposable> SubscribeAsync(
        Guid instanceId,
        Func<McpTaskSignal, CancellationToken, Task> onSignal,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sends a signal to the current leader (<see cref="McpTaskSignalKind.InstanceRegistered"/>,
    /// <see cref="McpTaskSignalKind.TaskQueued"/>) on the leader channel.
    /// </summary>
    /// <param name="signal">The signal.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when the broker accepted the signal.</returns>
    /// <exception cref="Exception">Any exception when the signal could not be accepted.</exception>
    /// <remarks>
    /// The broker keeps the signal until the current leader receives it, also while no leader is
    /// subscribed (between leaders); the next subscriber of <see cref="SubscribeLeaderAsync"/> receives it.
    /// Delivered at least once; no ordering. HST-049.
    /// </remarks>
    public Task SendToLeaderAsync(McpTaskSignal signal, CancellationToken cancellationToken);

    /// <summary>
    /// Starts receiving the leader channel. At most one subscriber in the whole deployment receives at a
    /// time: a second subscriber waits, receiving nothing, until the first disposes its handle or dies;
    /// then it receives, including the signals kept meanwhile.
    /// </summary>
    /// <param name="onSignal">Called for each signal; idempotent.</param>
    /// <param name="cancellationToken">Cancels the subscription start.</param>
    /// <returns>A handle; disposing it stops receiving and releases the channel to a waiting subscriber.</returns>
    /// <remarks>
    /// The returned task completes once the subscription is set up, not when this subscriber starts
    /// receiving. A signal handed to a subscriber that disposes or dies before handling it is delivered
    /// again to the next one. HST-050.
    /// </remarks>
    public Task<IAsyncDisposable> SubscribeLeaderAsync(
        Func<McpTaskSignal, CancellationToken, Task> onSignal,
        CancellationToken cancellationToken);
}
