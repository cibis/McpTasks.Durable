namespace McpTasks.Durable.Storage.Contracts;

/// <summary>
/// The read path of <c>tasks/get</c>: the finished-task cache, then the database. Safe to call from
/// any thread.
/// </summary>
/// <remarks>STO-015, STO-020, STO-021, STO-022, STO-023</remarks>
internal interface ITaskReader
{
    /// <summary>
    /// Returns the task of this owner, or null when not found, which includes an expired result and
    /// another owner's task. A cached finished task is returned without opening a connection. An
    /// input required task comes with its outstanding input requests. A failed task that stored no
    /// status message comes with the one of its terminal reason
    /// (<see cref="FailedStatusMessages"/>).
    /// </summary>
    /// <remarks>STO-015, STO-021, STO-022, STO-023, STO-024, STO-051</remarks>
    public Task<TaskSnapshot?> GetAsync(
        Guid taskId,
        string ownerIssuer,
        string ownerSubject,
        CancellationToken cancellationToken);
}
