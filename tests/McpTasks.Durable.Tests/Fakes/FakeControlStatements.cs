using System.Data.Common;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Tests.Fakes;

/// <summary>
/// The shared control statements without a database. The instance row calls record the connection,
/// the instance id and, for <c>MarkDead</c>, the reason; the hooks may block or throw.
/// </summary>
internal sealed class FakeControlStatements(CallLog log) : IControlStatements
{
    private readonly Lock _gate = new();
    private readonly List<(Guid InstanceId, InstanceDeadReason Reason, long At)> _marked = [];

    public Action<Guid> OnRegister { get; set; } = static _ => { };

    public Action<Guid, InstanceDeadReason> OnMarkDead { get; set; } = static (_, _) => { };

    public Func<bool> OnIsLeader { get; set; } = static () => true;

    /// <summary>One cleaner batch; gets the batch size, returns the rows deleted.</summary>
    public Func<int, int> OnDeleteDueFinishedTasks { get; set; } = static _ => 0;

    /// <summary>The cleaner backlog the count returns.</summary>
    public Func<long> OnCountDueFinishedTasks { get; set; } = static () => 0;

    /// <summary>
    /// When one of the three <c>Hold…</c> hooks returns a task, that call completes only after it, with
    /// its failure if it has one. The cancellation token is ignored, as by a round trip that nothing
    /// interrupts (STO-049). The hook gets the call's connection.
    /// </summary>
    public Func<DbConnection, Task?> HoldIsLeader { get; set; } = static _ => null;

    public Func<DbConnection, Task?> HoldDeleteDueFinishedTasks { get; set; } = static _ => null;

    public Func<DbConnection, Task?> HoldCountDueFinishedTasks { get; set; } = static _ => null;

    /// <summary>The <c>MarkDead</c> calls that returned without throwing.</summary>
    public IReadOnlyList<(Guid InstanceId, InstanceDeadReason Reason, long At)> Marked
    {
        get
        {
            lock (_gate)
            {
                return [.. _marked];
            }
        }
    }

    public void Register(DbConnection connection, Guid instanceId, TimeSpan lease, string? labels)
    {
        log.Record(Calls.Register, connection, instanceId, lease, labels);
        OnRegister(instanceId);
    }

    public void MarkDead(DbConnection connection, Guid instanceId, InstanceDeadReason reason)
    {
        var call = log.Record(Calls.MarkDead, connection, instanceId, reason);
        OnMarkDead(instanceId, reason);
        lock (_gate)
        {
            _marked.Add((instanceId, reason, call.At));
        }
    }

    public Task<bool> IsLeaderAsync(
        DbConnection connection,
        Guid instanceId,
        CancellationToken cancellationToken)
    {
        // The second argument says whether the check succeeded; a throwing hook records false.
        bool leader;
        try
        {
            leader = OnIsLeader();
        }
        catch (FakeDbException)
        {
            log.Record(Calls.IsLeader, connection, false);
            throw;
        }

        log.Record(Calls.IsLeader, connection, true);
        return AfterAsync(HoldIsLeader(connection), leader);
    }

    public Task<int> DeleteDueFinishedTasksAsync(
        DbConnection connection,
        int batchSize,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.DeleteDueFinishedTasks, connection, batchSize);
        var deleted = OnDeleteDueFinishedTasks(batchSize);
        return AfterAsync(HoldDeleteDueFinishedTasks(connection), deleted);
    }

    // Not logged: no test asserts on the call, and the log is compared as a whole in places.
    public Task<long> CountDueFinishedTasksAsync(
        DbConnection connection,
        CancellationToken cancellationToken)
    {
        var count = OnCountDueFinishedTasks();
        return AfterAsync(HoldCountDueFinishedTasks(connection), count);
    }

    /// <summary>The live instances and the leader; none by default.</summary>
    public Func<LiveInstances> OnReadLiveInstances { get; set; } =
        static () => new LiveInstances([], null, DateTimeOffset.UnixEpoch);

    /// <summary>One page of unfinished tasks; gets the cursor and the batch size. None by default.</summary>
    public Func<Guid?, int, UnfinishedTasksPage> OnReadUnfinishedTasks { get; set; } =
        static (_, _) => new UnfinishedTasksPage([], DateTimeOffset.UnixEpoch);

    /// <summary>The active row of one task; none by default.</summary>
    public Func<Guid, UnfinishedTask?> OnReadUnfinishedTask { get; set; } = static _ => null;

    /// <summary>The earliest <c>delete_after</c>; none by default.</summary>
    public Func<EarliestDeleteAfter> OnReadEarliestDeleteAfter { get; set; } =
        static () => new EarliestDeleteAfter(null, DateTimeOffset.UnixEpoch);

    /// <summary>The stale queued tools; gets the minimum age. None by default.</summary>
    public Func<TimeSpan, StaleQueuedTools> OnReadStaleQueuedTools { get; set; } =
        static _ => new StaleQueuedTools([], DateTimeOffset.UnixEpoch);

    public Task<StaleQueuedTools> ReadStaleQueuedToolsAsync(
        DbConnection connection,
        TimeSpan minAge,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.ReadStaleQueuedTools, connection, minAge);
        return Task.FromResult(OnReadStaleQueuedTools(minAge));
    }

    public Task<LiveInstances> ReadLiveInstancesAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        log.Record(Calls.ReadLiveInstances, connection);
        return Task.FromResult(OnReadLiveInstances());
    }

    public Task<UnfinishedTasksPage> ReadUnfinishedTasksAsync(
        DbConnection connection,
        Guid? after,
        int batchSize,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.ReadUnfinishedTasks, connection, after, batchSize);
        return Task.FromResult(OnReadUnfinishedTasks(after, batchSize));
    }

    public Task<UnfinishedTask?> ReadUnfinishedTaskAsync(
        DbConnection connection,
        Guid taskId,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.ReadUnfinishedTask, connection, taskId);
        return Task.FromResult(OnReadUnfinishedTask(taskId));
    }

    public Task<EarliestDeleteAfter> ReadEarliestDeleteAfterAsync(
        DbConnection connection,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.ReadEarliestDeleteAfter, connection);
        return Task.FromResult(OnReadEarliestDeleteAfter());
    }

    private static Task<T> AfterAsync<T>(Task? hold, T value)
    {
        return hold is null ? Task.FromResult(value) : WaitAsync();

        async Task<T> WaitAsync()
        {
            await hold;
            return value;
        }
    }
}
