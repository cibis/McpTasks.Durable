using System.Data.Common;

namespace McpTasks.Durable.Storage.Contracts;

/// <summary>
/// The thirteen guarantee-carrying statements, and the only statements written per provider. Do not
/// add members: shared statements are written once, outside the dialect.
/// </summary>
/// <remarks>
/// <para>STO-030, STO-031</para>
/// <para>
/// Every method takes an open connection of the plane named on it, obtained from
/// <see cref="ITaskStorageProvider.OpenConnectionAsync"/>. The caller keeps ownership of the
/// connection. All time comparisons use the database clock (STO-016).
/// </para>
/// </remarks>
internal interface ITaskDialect
{
    /// <summary>1. Inserts a queued task. Plane: <see cref="ConnectionPlane.Data"/>.</summary>
    /// <remarks>STO-030</remarks>
    public Task EnqueueAsync(DbConnection connection, NewTask task, CancellationToken cancellationToken);

    /// <summary>
    /// 2. Claims up to <paramref name="maxTasks"/> queued tasks of the named tools, oldest first, in
    /// one transaction that holds a share lock on the instance's own active row. Rows locked by
    /// another claimer are skipped. Sets <see cref="ClaimedTask.QueuedFor"/> of every claimed task,
    /// from the claiming statement itself. Plane: <see cref="ConnectionPlane.InstanceLoop"/>.
    /// </summary>
    /// <remarks>STO-030, STO-047</remarks>
    public Task<ClaimResult> ClaimAsync(
        DbConnection connection,
        Guid instanceId,
        IReadOnlyCollection<string> toolNames,
        int maxTasks,
        CancellationToken cancellationToken);

    /// <summary>
    /// 3. Ends a task: one statement that deletes the active row and inserts the finished row. Any
    /// plane.
    /// </summary>
    /// <remarks>STO-010, STO-011, STO-012, STO-013, STO-030</remarks>
    public Task<MoveOutcome> MoveAsync(
        DbConnection connection,
        MoveRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// 4. Reads a task of this owner, active first and then finished; a finished task is returned only
    /// before its result expires. Returns null when not found, which includes another owner's task.
    /// Sets <see cref="ActiveTaskSnapshot.RunningTime"/> of a claimed task and
    /// <see cref="FinishedTaskSnapshot.ResultLifetimeRemaining"/> of a finished one. Plane:
    /// <see cref="ConnectionPlane.Data"/>.
    /// </summary>
    /// <remarks>STO-015, STO-021, STO-026, STO-030</remarks>
    public Task<TaskSnapshot?> ReadAsync(
        DbConnection connection,
        Guid taskId,
        string ownerIssuer,
        string ownerSubject,
        CancellationToken cancellationToken);

    /// <summary>
    /// 5. Extends the lease and reports the claim count, only while the instance row is active.
    /// Returns the rows updated (0 or 1). Plane: <see cref="ConnectionPlane.Heartbeat"/>.
    /// </summary>
    /// <remarks>STO-030</remarks>
    public Task<int> HeartbeatAsync(
        DbConnection connection,
        Guid instanceId,
        TimeSpan lease,
        int claims15m,
        CancellationToken cancellationToken);

    /// <summary>
    /// 6. Marks an input request delivered if it is not yet. Plane:
    /// <see cref="ConnectionPlane.InstanceLoop"/> or <see cref="ConnectionPlane.Data"/>.
    /// </summary>
    /// <remarks>STO-030</remarks>
    public Task<DeliveryClaimOutcome> ClaimDeliveryAsync(
        DbConnection connection,
        Guid requestId,
        CancellationToken cancellationToken);

    /// <summary>
    /// 7. Stores an answer if the request has none and its task is active and owned by this owner.
    /// Plane: <see cref="ConnectionPlane.Data"/>.
    /// </summary>
    /// <remarks>STO-030</remarks>
    public Task<AnswerWriteOutcome> WriteAnswerAsync(
        DbConnection connection,
        Guid taskId,
        Guid requestId,
        string ownerIssuer,
        string ownerSubject,
        ReadOnlyMemory<byte> answer,
        CancellationToken cancellationToken);

    /// <summary>
    /// 8. Returns the instance's active tasks and their pending answers in one statement. Plane:
    /// <see cref="ConnectionPlane.InstanceLoop"/>.
    /// </summary>
    /// <remarks>STO-030</remarks>
    public Task<IReadOnlyList<InstancePollRow>> PollInstanceAsync(
        DbConnection connection,
        Guid instanceId,
        CancellationToken cancellationToken);

    /// <summary>
    /// 9. Reads the admission statistics. Plane: <see cref="ConnectionPlane.InstanceLoop"/>.
    /// </summary>
    /// <remarks>STO-030, STO-039</remarks>
    public Task<QueueStatistics> ReadAdmissionStatisticsAsync(
        DbConnection connection,
        CancellationToken cancellationToken);

    /// <summary>
    /// 10. Marks active instances with an expired lease as dead (expired). Returns how many. Plane:
    /// <see cref="ConnectionPlane.Leader"/>.
    /// </summary>
    /// <remarks>STO-030</remarks>
    public Task<int> MarkDeadInstancesAsync(DbConnection connection, CancellationToken cancellationToken);

    /// <summary>
    /// 11. Moves one batch of claimed tasks whose owner has no active row to failed, with the reason
    /// taken from the owner's dead reason (instance dead when expired or missing). Stores no status
    /// message and no result. Returns every task it moved, and no other, from the moving statement
    /// itself, only after the moves have committed. Plane: <see cref="ConnectionPlane.Leader"/>.
    /// </summary>
    /// <remarks>STO-030, STO-038, STO-050</remarks>
    public Task<SweepResult> SweepOrphanedTasksAsync(
        DbConnection connection,
        ReaperMoveRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// 12. Moves one batch of tasks past their expiry to failed (ttl). Stores no status message and
    /// no result. Unlike every other move, it sets <c>result_expires_at</c> to the database's now
    /// plus the task's own TTL, never later than <c>delete_after</c>. Returns every task it moved,
    /// and no other, from the moving statement itself, only after the moves have committed. Plane:
    /// <see cref="ConnectionPlane.Leader"/>.
    /// </summary>
    /// <remarks>STO-013, STO-030, STO-038, STO-050</remarks>
    public Task<IReadOnlyList<ReapedTask>> ExpireTasksAsync(
        DbConnection connection,
        ReaperMoveRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// 13. Deletes dead instance rows that own no active task. Returns how many. Plane:
    /// <see cref="ConnectionPlane.Leader"/>.
    /// </summary>
    /// <remarks>STO-030</remarks>
    public Task<int> DeleteDeadInstancesAsync(DbConnection connection, CancellationToken cancellationToken);
}
