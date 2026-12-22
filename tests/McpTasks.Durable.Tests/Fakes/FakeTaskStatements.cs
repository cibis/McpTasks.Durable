using System.Data.Common;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Tests.Fakes;

/// <summary>One status write as the executor asked for it.</summary>
internal sealed record StatusWrite(
    Guid TaskId,
    Guid InstanceId,
    ActiveTaskStatus? Status,
    string? StatusMessage);

/// <summary>One input request insert as the executor asked for it.</summary>
internal sealed record InputInsert(
    ConnectionPlane Plane,
    Guid TaskId,
    Guid InstanceId,
    Guid RequestId,
    byte[] Request,
    string? StatusMessage);

/// <summary>
/// The shared statements without a database. Calls are recorded; the <c>On…</c> hooks decide what
/// they answer, and may block or throw. Statements no test needs yet are not supported.
/// </summary>
internal sealed class FakeTaskStatements(CallLog log) : ITaskStatements
{
    /// <summary>Every write matches its row by default.</summary>
    public Func<StatusWrite, Task<bool>> OnUpdateStatus { get; set; } = static _ => Task.FromResult(true);

    /// <summary>Every insert matches its task by default.</summary>
    public Func<InputInsert, Task<bool>> OnInsertInputRequest { get; set; } =
        static _ => Task.FromResult(true);

    /// <summary>Gets the request id. Every request has the answer <see cref="AnswerOf"/> by default.</summary>
    public Func<Guid, Task<ReadOnlyMemory<byte>?>> OnReadAnswer { get; set; } =
        static requestId => Task.FromResult<ReadOnlyMemory<byte>?>(AnswerOf(requestId));

    /// <summary>The answer bytes the fake stores for a request unless a test says otherwise.</summary>
    public static byte[] AnswerOf(Guid requestId) =>
        System.Text.Encoding.UTF8.GetBytes($"answer to {requestId:N}");

    /// <summary>The input request inserts asked for, oldest first.</summary>
    public IReadOnlyList<InputInsert> Inserts =>
        [.. log.Of(Calls.InsertInputRequest).Select(c => c.Argument<InputInsert>(0))];

    public Func<Guid, Task<EndedTaskSummary?>> OnReadEndedTask { get; set; } =
        static _ => Task.FromResult<EndedTaskSummary?>(DefaultSummary);

    public Func<Guid, IReadOnlyList<OutstandingInputRequest>> OnReadOutstandingInputRequests { get; set; } =
        static _ => [];

    public static EndedTaskSummary DefaultSummary { get; } = new(
        "issuer",
        "subject",
        "tool",
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        DateTimeOffset.UnixEpoch);

    /// <summary>The status writes asked for, oldest first.</summary>
    public IReadOnlyList<StatusWrite> StatusWrites =>
        [.. log.Of(Calls.UpdateStatus).Select(c => c.Argument<StatusWrite>(0))];

    public Task<bool> UpdateStatusAsync(
        DbConnection connection,
        Guid taskId,
        Guid instanceId,
        ActiveTaskStatus? status,
        string? statusMessage,
        CancellationToken cancellationToken)
    {
        var write = new StatusWrite(taskId, instanceId, status, statusMessage);
        log.Record(Calls.UpdateStatus, write);
        return OnUpdateStatus(write);
    }

    public Task<EndedTaskSummary?> ReadEndedTaskAsync(
        DbConnection connection,
        Guid taskId,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.ReadEndedTask, taskId);
        return OnReadEndedTask(taskId);
    }

    public Task<IReadOnlyList<OutstandingInputRequest>> ReadOutstandingInputRequestsAsync(
        DbConnection connection,
        Guid taskId,
        string ownerIssuer,
        string ownerSubject,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.ReadOutstandingInputRequests, connection, taskId, ownerIssuer, ownerSubject);
        return Task.FromResult(OnReadOutstandingInputRequests(taskId));
    }

    /// <summary>Gets the owner. Nothing is queued by default.</summary>
    public Func<string, string, int> OnCountQueued { get; set; } = static (_, _) => 0;

    public Task<int> CountQueuedTasksAsync(
        DbConnection connection,
        string ownerIssuer,
        string ownerSubject,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.CountQueued, ((FakeDbConnection)connection).Plane, ownerIssuer, ownerSubject);
        return Task.FromResult(OnCountQueued(ownerIssuer, ownerSubject));
    }

    /// <summary>Gets the task id and the instance id. Every task is requeued by default (STO-060).</summary>
    public Func<Guid, Guid, bool> OnRequeueTask { get; set; } = static (_, _) => true;

    /// <summary>When set, replaces <see cref="OnRequeueTask"/>; may block or throw.</summary>
    public Func<Guid, Guid, Task<bool>>? OnRequeueTaskAsync { get; set; }

    /// <summary>The requeues asked for (task, instance), oldest first.</summary>
    public IReadOnlyList<(Guid TaskId, Guid InstanceId, ConnectionPlane Plane)> Requeues =>
    [
        .. log.Of(Calls.RequeueTask)
            .Select(c => (c.Argument<Guid>(0), c.Argument<Guid>(1), c.Argument<ConnectionPlane>(2))),
    ];

    public Task<bool> RequeueTaskAsync(
        DbConnection connection,
        Guid taskId,
        Guid instanceId,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.RequeueTask, taskId, instanceId, ((FakeDbConnection)connection).Plane);
        return OnRequeueTaskAsync is { } hook
            ? hook(taskId, instanceId)
            : Task.FromResult(OnRequeueTask(taskId, instanceId));
    }

    public Task<bool> InsertInputRequestAsync(
        DbConnection connection,
        Guid taskId,
        Guid instanceId,
        Guid requestId,
        ReadOnlyMemory<byte> request,
        string? statusMessage,
        CancellationToken cancellationToken)
    {
        var insert = new InputInsert(
            ((FakeDbConnection)connection).Plane,
            taskId,
            instanceId,
            requestId,
            request.ToArray(),
            statusMessage);
        log.Record(Calls.InsertInputRequest, insert);
        return OnInsertInputRequest(insert);
    }

    public Task<ReadOnlyMemory<byte>?> ReadAnswerAsync(
        DbConnection connection,
        Guid requestId,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.ReadAnswer, requestId, ((FakeDbConnection)connection).Plane);
        return OnReadAnswer(requestId);
    }
}
