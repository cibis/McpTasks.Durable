using System.Data.Common;

namespace McpTasks.Durable.Storage.Contracts;

/// <summary>
/// Shared statements of the control plane: written once for every provider, unlike the dialect.
/// Every method takes an open connection of the plane named on it, which the caller keeps, and uses the
/// database clock (STO-016). No statement sets a timeout of its own: each round trip is limited as
/// the provider configured the connection (<see cref="ITaskStorageProvider.OpenConnectionAsync"/>),
/// by <c>DurableTasksOptions.ControlStatementTimeout</c> while the server answers and by the
/// provider's client-side limit when it does not.
/// <para>
/// Cancellation: an asynchronous method checks its token before its round trip and throws
/// <see cref="OperationCanceledException"/> there. It does not interrupt a round trip already under
/// way, which ends with its result or with those limits; a call may therefore succeed, or fail with
/// the driver's exception, after its token was cancelled. The driver's exception is not translated
/// and is not always a <see cref="DbException"/>: a driver that closed the connection itself,
/// because the server stopped answering, may throw <see cref="InvalidOperationException"/>.
/// </para>
/// </summary>
/// <remarks>
/// <para>STO-031, STO-040, STO-041, STO-042, STO-043, STO-045, STO-046, STO-048, STO-049, STO-056…059</para>
/// <para>
/// The two statements on the instance row are synchronous, so that they need no thread pool thread
/// (STO-043). They take no cancellation token and block the calling thread until they return.
/// </para>
/// </remarks>
internal interface IControlStatements
{
    /// <summary>
    /// In one transaction, inserts an <c>active</c> instance row with no claims and a lease that ends
    /// <paramref name="lease"/> after now on the database clock; the lease is set by dialect operation
    /// 5 (<see cref="ITaskStorageProvider.Heartbeat"/>). On failure it throws and leaves no row,
    /// unless the connection failed during the commit, when the outcome is unknown. Register a new
    /// instance id on each attempt. Plane: <see cref="ConnectionPlane.Heartbeat"/>.
    /// </summary>
    /// <param name="connection">The heartbeat connection, with no transaction open.</param>
    /// <param name="instanceId">A new random instance id.</param>
    /// <param name="lease">The length of the lease.</param>
    /// <param name="labels">A JSON object of the configured instance labels; null when there are none.</param>
    /// <remarks>STO-040, STO-043</remarks>
    public void Register(DbConnection connection, Guid instanceId, TimeSpan lease, string? labels);

    /// <summary>
    /// Sets the instance's row to <c>dead</c> with <paramref name="reason"/>, only while it is
    /// active. A row that is already dead or missing is not an error and stays as it is. Plane:
    /// <see cref="ConnectionPlane.Heartbeat"/>.
    /// </summary>
    /// <remarks>STO-041, STO-043</remarks>
    public void MarkDead(DbConnection connection, Guid instanceId, InstanceDeadReason reason);

    /// <summary>
    /// The leader check: whether <paramref name="instanceId"/> is the lowest <c>instance_id</c>, in
    /// the database's order for the column, among the <c>active</c> instance rows whose lease ends
    /// after now on the database clock. False otherwise, also when its own row is not one of them or
    /// there is none. Takes no lock and writes nothing, so two instances may both be told they lead
    /// while the rows change. Plane: <see cref="ConnectionPlane.Leader"/>.
    /// </summary>
    /// <param name="connection">An open leader connection, which the caller keeps.</param>
    /// <param name="instanceId">The asking instance.</param>
    /// <param name="cancellationToken">Checked before the statement is sent.</param>
    /// <remarks>STO-016, STO-045, STO-049</remarks>
    public Task<bool> IsLeaderAsync(
        DbConnection connection,
        Guid instanceId,
        CancellationToken cancellationToken);

    /// <summary>
    /// The cleaner delete: deletes one batch of finished tasks whose <c>delete_after</c> is past,
    /// earliest first, and returns how many. The batch is at most <paramref name="batchSize"/> and
    /// never more than 1 000. Plane: <see cref="ConnectionPlane.Leader"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The batch size is not positive.</exception>
    /// <remarks>STO-034, STO-042</remarks>
    public Task<int> DeleteDueFinishedTasksAsync(
        DbConnection connection,
        int batchSize,
        CancellationToken cancellationToken);

    /// <summary>
    /// The cleaner backlog: how many finished tasks have a <c>delete_after</c> that is past, the
    /// condition of <see cref="DeleteDueFinishedTasksAsync"/>. Counts at most 500 000, so that a
    /// large backlog can be counted within the control statement timeout: 500 000 means that many or
    /// more. Writes nothing. Plane: <see cref="ConnectionPlane.Leader"/>.
    /// </summary>
    /// <param name="connection">An open leader connection, which the caller keeps.</param>
    /// <param name="cancellationToken">Checked before the statement is sent.</param>
    /// <remarks>STO-016, STO-048, STO-049</remarks>
    public Task<long> CountDueFinishedTasksAsync(
        DbConnection connection,
        CancellationToken cancellationToken);

    /// <summary>
    /// The live instances for the scheduled leader: every <c>active</c> instance row whose lease ends
    /// after now on the database clock, in the database's order of <c>instance_id</c>, and the leader,
    /// the lowest of them in that order (the rule of <see cref="IsLeaderAsync"/>); null when there is
    /// none. Carries the database's now at the read. Takes no lock and writes nothing. Plane:
    /// <see cref="ConnectionPlane.Leader"/>.
    /// </summary>
    /// <param name="connection">An open leader connection, which the caller keeps.</param>
    /// <param name="cancellationToken">Checked before the statement is sent.</param>
    /// <remarks>STO-016, STO-049, STO-056</remarks>
    public Task<LiveInstances> ReadLiveInstancesAsync(
        DbConnection connection,
        CancellationToken cancellationToken);

    /// <summary>
    /// One page of active tasks (queued, working, input required), any owner, in the database's
    /// order of <c>task_id</c>: those after <paramref name="after"/> in that order, all when it is
    /// null, at most <paramref name="batchSize"/>. A page shorter than asked is the last one. Carries
    /// the database's now at the read. Takes no lock and writes nothing. Plane:
    /// <see cref="ConnectionPlane.Leader"/>.
    /// </summary>
    /// <param name="connection">An open leader connection, which the caller keeps.</param>
    /// <param name="after">The last task id of the previous page; null for the first page.</param>
    /// <param name="batchSize">The most tasks returned: positive, at most 1 000.</param>
    /// <param name="cancellationToken">Checked before the statement is sent.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The batch size is not positive or is more than 1 000.
    /// </exception>
    /// <remarks>STO-016, STO-049, STO-057</remarks>
    public Task<UnfinishedTasksPage> ReadUnfinishedTasksAsync(
        DbConnection connection,
        Guid? after,
        int batchSize,
        CancellationToken cancellationToken);

    /// <summary>
    /// The active row of one task, any owner; null when there is none (the task finished, was deleted
    /// or is unknown). Takes no lock and writes nothing. Plane: <see cref="ConnectionPlane.Leader"/>.
    /// </summary>
    /// <param name="connection">An open leader connection, which the caller keeps.</param>
    /// <param name="taskId">The task.</param>
    /// <param name="cancellationToken">Checked before the statement is sent.</param>
    /// <remarks>STO-049, STO-058</remarks>
    public Task<UnfinishedTask?> ReadUnfinishedTaskAsync(
        DbConnection connection,
        Guid taskId,
        CancellationToken cancellationToken);

    /// <summary>
    /// The distinct tool names of the active tasks whose status is queued and whose <c>queued_at</c>
    /// is at least <paramref name="minAge"/> before now on the database clock, in a stable order,
    /// and the database's now at the read. No task row and no task id are returned; no match gives
    /// an empty list. Takes no lock and writes nothing. Plane: <see cref="ConnectionPlane.Leader"/>.
    /// </summary>
    /// <param name="connection">An open leader connection, which the caller keeps.</param>
    /// <param name="minAge">The least time queued: whole seconds, 1 to 3 600.</param>
    /// <param name="cancellationToken">Checked before the statement is sent.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The age is not a whole number of seconds from 1 to 3 600.
    /// </exception>
    /// <remarks>STO-016, STO-049, STO-061</remarks>
    public Task<StaleQueuedTools> ReadStaleQueuedToolsAsync(
        DbConnection connection,
        TimeSpan minAge,
        CancellationToken cancellationToken);

    /// <summary>
    /// The earliest <c>delete_after</c> of the finished tasks, past or future; null when there is
    /// none. Carries the database's now at the read. Takes no lock and writes nothing. Plane:
    /// <see cref="ConnectionPlane.Leader"/>.
    /// </summary>
    /// <param name="connection">An open leader connection, which the caller keeps.</param>
    /// <param name="cancellationToken">Checked before the statement is sent.</param>
    /// <remarks>STO-016, STO-049, STO-059</remarks>
    public Task<EarliestDeleteAfter> ReadEarliestDeleteAfterAsync(
        DbConnection connection,
        CancellationToken cancellationToken);
}
