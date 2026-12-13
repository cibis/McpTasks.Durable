using System.Data.Common;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Tests.Fakes;

/// <summary>
/// A provider and its dialect without a database. Every call is recorded; the <c>On…</c> hooks decide
/// what it answers, and may block or throw. Dialect calls record the connection as their first
/// argument.
/// </summary>
internal sealed class FakeStorageProvider(CallLog log) : ITaskStorageProvider, ITaskDialect
{
    /// <summary>The synchronous operation 5; gets the instance id, returns the rows updated.</summary>
    public Func<Guid, int> OnHeartbeat { get; set; } = static _ => 1;

    public Func<Guid, IReadOnlyList<InstancePollRow>> OnPoll { get; set; } = static _ => [];

    /// <summary>Gets the most tasks the claim may take.</summary>
    public Func<int, ClaimResult> OnClaim { get; set; } = static _ => new ClaimResult(true, []);

    public Func<int> OnMarkDeadInstances { get; set; } = static () => 0;

    /// <summary>The reaper sweep; gets the request. Nothing is moved, for any reason, by default.</summary>
    public Func<ReaperMoveRequest, SweepResult> OnSweep { get; set; } = static _ => new SweepResult([]);

    /// <summary>The reaper's TTL statement; gets the request, returns the tasks moved.</summary>
    public Func<ReaperMoveRequest, IReadOnlyList<ReapedTask>> OnExpire { get; set; } = static _ => [];

    /// <summary>The diagnostics read; nothing to report by default.</summary>
    public Func<CancellationToken, Task<StorageDiagnostics>> OnGetDiagnostics { get; set; } =
        static _ => Task.FromResult(new StorageDiagnostics(0, null));

    /// <summary>Runs before a connection is handed out; throwing makes the open fail.</summary>
    public Action<ConnectionPlane> OnOpenConnection { get; set; } = static _ => { };

    /// <summary>The move; gets the request and the caller's token. Every move wins by default.</summary>
    public Func<MoveRequest, CancellationToken, Task<MoveOutcome>> OnMove { get; set; } =
        static (_, _) => Task.FromResult(MoveOutcome.Moved);

    /// <summary>The read; gets the task id and the owner. Nothing is found by default.</summary>
    public Func<Guid, string, string, TaskSnapshot?> OnRead { get; set; } = static (_, _, _) => null;

    /// <summary>The delivery claim; gets the request id. Every claim is won by default.</summary>
    public Func<Guid, Task<DeliveryClaimOutcome>> OnClaimDelivery { get; set; } =
        static _ => Task.FromResult(DeliveryClaimOutcome.Claimed);

    public string Name { get; set; } = "fake";

    /// <summary>The admission statistics the read returns; an empty queue by default.</summary>
    public Func<QueueStatistics> OnStatistics { get; set; } =
        static () => new QueueStatistics(0, null, 0, 0, DateTimeOffset.UnixEpoch);

    public ITaskDialect Dialect => this;

    public int ExpectedSchemaVersion => 1;

    /// <summary>
    /// When it returns a task, the open completes only after that task, as a wait for a pool
    /// connection does. The cancellation token is ignored, as by a driver that keeps waiting.
    /// </summary>
    public Func<ConnectionPlane, Task?> HoldOpen { get; set; } = static _ => null;

    public Func<NewTask, Task> OnEnqueue { get; set; } = static _ => Task.CompletedTask;

    /// <summary>Gets the connection of each enqueue, before <see cref="OnEnqueue"/> runs.</summary>
    public Action<FakeDbConnection> OnEnqueueConnection { get; set; } = static _ => { };

    /// <summary>The answer write; gets the request id. Every answer is written by default.</summary>
    public Func<Guid, AnswerWriteOutcome> OnWriteAnswer { get; set; } =
        static _ => AnswerWriteOutcome.Written;

    public ValueTask<DbConnection> OpenConnectionAsync(
        ConnectionPlane plane,
        CancellationToken cancellationToken)
    {
        OnOpenConnection(plane);
        var connection = new FakeDbConnection(plane);
        if (HoldOpen(plane) is { } hold)
        {
            return new ValueTask<DbConnection>(OpenLaterAsync(hold, connection));
        }

        log.Record(Calls.OpenConnection, connection);
        return ValueTask.FromResult<DbConnection>(connection);
    }

    private async Task<DbConnection> OpenLaterAsync(Task hold, FakeDbConnection connection)
    {
        await hold;
        log.Record(Calls.OpenConnection, connection);
        return connection;
    }

    public DbConnection OpenHeartbeatConnection()
    {
        var connection = new FakeDbConnection(ConnectionPlane.Heartbeat);
        log.Record(Calls.OpenHeartbeatConnection, connection);
        return connection;
    }

    public int Heartbeat(
        DbConnection connection,
        DbTransaction? transaction,
        Guid instanceId,
        TimeSpan lease,
        int claims15m)
    {
        log.Record(Calls.Heartbeat, connection, instanceId, lease, claims15m);
        return OnHeartbeat(instanceId);
    }

    public Task<int> HeartbeatAsync(
        DbConnection connection,
        Guid instanceId,
        TimeSpan lease,
        int claims15m,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.HeartbeatAsync, connection, instanceId, lease, claims15m);
        return Task.FromResult(OnHeartbeat(instanceId));
    }

    public Task<IReadOnlyList<InstancePollRow>> PollInstanceAsync(
        DbConnection connection,
        Guid instanceId,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.Poll, connection, instanceId);
        return Task.FromResult(OnPoll(instanceId));
    }

    public Task<ClaimResult> ClaimAsync(
        DbConnection connection,
        Guid instanceId,
        IReadOnlyCollection<string> toolNames,
        int maxTasks,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.Claim, connection, instanceId, toolNames.ToArray(), maxTasks);
        return Task.FromResult(OnClaim(maxTasks));
    }

    public Task<QueueStatistics> ReadAdmissionStatisticsAsync(
        DbConnection connection,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.Statistics, connection);
        return Task.FromResult(OnStatistics());
    }

    public Task<int> MarkDeadInstancesAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        log.Record(Calls.MarkDeadInstances, connection);
        return Task.FromResult(OnMarkDeadInstances());
    }

    public Task<SweepResult> SweepOrphanedTasksAsync(
        DbConnection connection,
        ReaperMoveRequest request,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.Sweep, connection, request);
        return Task.FromResult(OnSweep(request));
    }

    public Task<IReadOnlyList<ReapedTask>> ExpireTasksAsync(
        DbConnection connection,
        ReaperMoveRequest request,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.Expire, connection, request);
        return Task.FromResult(OnExpire(request));
    }

    public Task<int> DeleteDeadInstancesAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        log.Record(Calls.DeleteDeadInstances, connection);
        return Task.FromResult(0);
    }

    public Task EnqueueAsync(DbConnection connection, NewTask task, CancellationToken cancellationToken)
    {
        // The request is copied: the caller may reuse its buffer.
        var stored = task with { Request = task.Request.ToArray() };
        log.Record(Calls.Enqueue, stored, ((FakeDbConnection)connection).Plane);
        OnEnqueueConnection((FakeDbConnection)connection);
        return OnEnqueue(stored);
    }

    public Task<MoveOutcome> MoveAsync(
        DbConnection connection,
        MoveRequest request,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.Move, connection, request);
        return OnMove(request, cancellationToken);
    }

    public Task<TaskSnapshot?> ReadAsync(
        DbConnection connection,
        Guid taskId,
        string ownerIssuer,
        string ownerSubject,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.Read, connection, taskId, ownerIssuer, ownerSubject);
        return Task.FromResult(OnRead(taskId, ownerIssuer, ownerSubject));
    }

    public Task<DeliveryClaimOutcome> ClaimDeliveryAsync(
        DbConnection connection,
        Guid requestId,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.ClaimDelivery, requestId, ((FakeDbConnection)connection).Plane);
        return OnClaimDelivery(requestId);
    }

    public Task<AnswerWriteOutcome> WriteAnswerAsync(
        DbConnection connection,
        Guid taskId,
        Guid requestId,
        string ownerIssuer,
        string ownerSubject,
        ReadOnlyMemory<byte> answer,
        CancellationToken cancellationToken)
    {
        log.Record(
            Calls.WriteAnswer,
            taskId,
            requestId,
            ownerIssuer,
            ownerSubject,
            answer.ToArray(),
            ((FakeDbConnection)connection).Plane);
        return Task.FromResult(OnWriteAnswer(requestId));
    }

    /// <summary>The provider's startup findings; none by default.</summary>
    public Func<IReadOnlyList<StartupCheckFinding>> OnStartupChecks { get; set; } = static () => [];

    /// <summary>The schema version of the database; the expected one by default.</summary>
    public Func<int?> OnGetSchemaVersion { get; set; } = static () => 1;

    public Func<Task> OnApplySchema { get; set; } = static () => Task.CompletedTask;

    public Task<IReadOnlyList<StartupCheckFinding>> RunStartupChecksAsync(
        CancellationToken cancellationToken)
    {
        log.Record(Calls.StartupChecks);
        return Task.FromResult(OnStartupChecks());
    }

    public Task<int?> GetSchemaVersionAsync(CancellationToken cancellationToken)
    {
        log.Record(Calls.SchemaVersion);
        return Task.FromResult(OnGetSchemaVersion());
    }

    public Task ApplySchemaAsync(CancellationToken cancellationToken)
    {
        log.Record(Calls.ApplySchema);
        return OnApplySchema();
    }

    public Task<StorageDiagnostics> GetDiagnosticsAsync(CancellationToken cancellationToken)
    {
        log.Record(Calls.Diagnostics);
        return OnGetDiagnostics(cancellationToken);
    }
}
