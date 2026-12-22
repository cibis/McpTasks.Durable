using System.Data.Common;

namespace McpTasks.Durable.Storage.Contracts;

/// <summary>
/// Shared statements: written once for every provider, unlike the dialect. Every method takes an
/// open <see cref="ConnectionPlane.Data"/> connection, which the caller keeps. The control plane's
/// shared statements are in <see cref="IControlStatements"/>.
/// <para>
/// Cancellation: every method checks its token before each round trip, a transaction's begin and
/// commit included, and throws <see cref="OperationCanceledException"/> there, rolling back an open
/// transaction. It does not interrupt a round trip already under way, which ends with its result or
/// with the connection's limits (the data statement timeout, then the client's own wait for a server
/// that does not answer); a call may therefore succeed, or fail with the driver's exception, after
/// its token was cancelled. The driver's exception is not translated and is not always a
/// <see cref="DbException"/>: a driver that closed the connection itself may throw
/// <see cref="InvalidOperationException"/>.
/// </para>
/// <para>
/// Owners: a statement that takes an owner matches that issuer and subject only; an owner that
/// differs only by trailing spaces is another owner.
/// </para>
/// </summary>
/// <remarks>STO-017, STO-018, STO-019, STO-024, STO-027, STO-031, STO-049</remarks>
internal interface ITaskStatements
{
    /// <summary>
    /// How many <c>queued</c> tasks this owner has, for the per-owner admission limit. Claimed and
    /// finished tasks are not counted. The count is not locked: concurrent enqueues may change it
    /// before the caller acts on it.
    /// </summary>
    /// <remarks>STO-027</remarks>
    public Task<int> CountQueuedTasksAsync(
        DbConnection connection,
        string ownerIssuer,
        string ownerSubject,
        CancellationToken cancellationToken);

    /// <summary>
    /// The unanswered input requests of an active task of this owner. Empty when there are none,
    /// which includes an unknown or ended task and another owner's task. <see cref="ITaskReader"/>
    /// calls it; a caller that answers a client uses the reader.
    /// </summary>
    /// <remarks>STO-024</remarks>
    public Task<IReadOnlyList<OutstandingInputRequest>> ReadOutstandingInputRequestsAsync(
        DbConnection connection,
        Guid taskId,
        string ownerIssuer,
        string ownerSubject,
        CancellationToken cancellationToken);

    /// <summary>
    /// In one transaction, sets a task owned by <paramref name="instanceId"/> to input required with
    /// this status message and inserts the input request. Returns false, writing nothing, when the
    /// instance owns no active task with this id.
    /// </summary>
    /// <remarks>STO-018</remarks>
    public Task<bool> InsertInputRequestAsync(
        DbConnection connection,
        Guid taskId,
        Guid instanceId,
        Guid requestId,
        ReadOnlyMemory<byte> request,
        string? statusMessage,
        CancellationToken cancellationToken);

    /// <summary>
    /// Writes the status message, and the status if one is given, of a task owned by
    /// <paramref name="instanceId"/>. Returns false when no row matched.
    /// </summary>
    /// <exception cref="ArgumentException">The status is queued: no task goes back to it.</exception>
    /// <remarks>STO-017</remarks>
    public Task<bool> UpdateStatusAsync(
        DbConnection connection,
        Guid taskId,
        Guid instanceId,
        ActiveTaskStatus? status,
        string? statusMessage,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns a task that <paramref name="instanceId"/> claimed but never started to the queue: status
    /// <c>queued</c>, no instance, no claim time; <c>queued_at</c> (its place in the queue) and every
    /// other column are kept. Applies only to a <c>working</c> task owned by the instance that has no
    /// input request. Returns true if a row changed; false, changing nothing, otherwise (unknown,
    /// ended, owned by another instance, not working, or with an input request). Never touches
    /// finished tasks.
    /// </summary>
    /// <remarks>STO-060</remarks>
    public Task<bool> RequeueTaskAsync(
        DbConnection connection,
        Guid taskId,
        Guid instanceId,
        CancellationToken cancellationToken);

    /// <summary>
    /// The answer of a delivered input request; call it after winning the delivery claim. Null when
    /// the request is gone because its task ended.
    /// </summary>
    /// <remarks>STO-019</remarks>
    public Task<ReadOnlyMemory<byte>?> ReadAnswerAsync(
        DbConnection connection,
        Guid requestId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Describes a finished task; call it after a move this instance won. Not owner-filtered and not
    /// limited by result expiry, so never use it to answer a client. Null when there is no row.
    /// </summary>
    /// <remarks>STO-019</remarks>
    public Task<EndedTaskSummary?> ReadEndedTaskAsync(
        DbConnection connection,
        Guid taskId,
        CancellationToken cancellationToken);
}
