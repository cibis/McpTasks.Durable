namespace McpTasks.Durable.Tests.Fakes;

/// <summary>One call on a fake, as it was when the call began.</summary>
/// <param name="Sequence">The position among all calls of all fakes sharing the log.</param>
/// <param name="Name">One of the <see cref="Calls"/> names.</param>
/// <param name="At">The fake monotonic timestamp.</param>
/// <param name="OnThreadPool">Whether the calling thread belongs to the thread pool.</param>
/// <param name="Arguments">The arguments the fake chose to keep.</param>
internal sealed record Call(
    int Sequence,
    string Name,
    long At,
    bool OnThreadPool,
    IReadOnlyList<object?> Arguments)
{
    public T Argument<T>(int index) => (T)Arguments[index]!;
}

/// <summary>The names under which the fakes record calls.</summary>
internal static class Calls
{
    public const string OpenConnection = "OpenConnectionAsync";
    public const string OpenHeartbeatConnection = "OpenHeartbeatConnection";
    public const string Heartbeat = "Heartbeat";
    public const string HeartbeatAsync = "Dialect.HeartbeatAsync";
    public const string Register = "Register";
    public const string MarkDead = "MarkDead";
    public const string IsLeader = "IsLeaderAsync";
    public const string DeleteDueFinishedTasks = "DeleteDueFinishedTasksAsync";
    public const string Poll = "PollInstanceAsync";
    public const string Claim = "ClaimAsync";
    public const string Statistics = "ReadAdmissionStatisticsAsync";
    public const string MarkDeadInstances = "MarkDeadInstancesAsync";
    public const string Sweep = "SweepOrphanedTasksAsync";
    public const string Expire = "ExpireTasksAsync";
    public const string DeleteDeadInstances = "DeleteDeadInstancesAsync";
    public const string Start = "Executor.Start";
    public const string TryDeliverAnswer = "Executor.TryDeliverAnswer";
    public const string CancelAndFailAll = "Executor.CancelAndFailAllAsync";
    public const string TryFailAbandoned = "Executor.TryFailAbandoned";
    public const string Notify = "Notifier.Notify";
    public const string Cancel = "Registry.Cancel";
    public const string CancelAll = "Registry.CancelAll";
    public const string FenceEvent = "Metrics.FenceEvent";
    public const string CacheHit = "Metrics.CacheHit";
    public const string CacheMiss = "Metrics.CacheMiss";
    public const string Move = "MoveAsync";
    public const string Read = "ReadAsync";
    public const string ReadOutstandingInputRequests = "Statements.ReadOutstandingInputRequestsAsync";
    public const string UpdateStatus = "Statements.UpdateStatusAsync";
    public const string ReadEndedTask = "Statements.ReadEndedTaskAsync";
    public const string InsertInputRequest = "Statements.InsertInputRequestAsync";
    public const string ReadAnswer = "Statements.ReadAnswerAsync";
    public const string ClaimDelivery = "ClaimDeliveryAsync";
    public const string Invoke = "Invoker.InvokeAsync";
    public const string TerminalCallback = "Callback.OnTaskEndedAsync";
    public const string Enqueue = "EnqueueAsync";
    public const string WriteAnswer = "WriteAnswerAsync";
    public const string RequeueTask = "Statements.RequeueTaskAsync";
    public const string CountQueued ="Statements.CountQueuedTasksAsync";
    public const string ReaderGet = "Reader.GetAsync";
    public const string StatisticsSource = "Source.TryGetLatest";
    public const string ResolveOwner = "Resolver.ResolveOwnerAsync";
    public const string CallRejected = "Metrics.CallRejected";
    public const string TaskTerminal = "Metrics.TaskTerminal";
    public const string PoolWait = "Metrics.PoolWait";
    public const string StartupChecks = "RunStartupChecksAsync";
    public const string SchemaVersion = "GetSchemaVersionAsync";
    public const string ApplySchema = "ApplySchemaAsync";
    public const string QueueWait = "Metrics.QueueWait";
    public const string InstanceRestarted = "Metrics.InstanceRestarted";
    public const string Diagnostics = "GetDiagnosticsAsync";
    public const string ReadLiveInstances = "ReadLiveInstancesAsync";
    public const string ReadUnfinishedTasks = "ReadUnfinishedTasksAsync";
    public const string ReadUnfinishedTask = "ReadUnfinishedTaskAsync";
    public const string ReadEarliestDeleteAfter = "ReadEarliestDeleteAfterAsync";
    public const string ReadStaleQueuedTools = "ReadStaleQueuedToolsAsync";
}

/// <summary>The ordered record of calls on a set of fakes. Safe to use from any thread.</summary>
internal sealed class CallLog(FakeTimeProvider time)
{
    private readonly Lock _gate = new();
    private readonly List<Call> _calls = [];

    public Call Record(string name, params object?[] arguments)
    {
        Call call;
        lock (_gate)
        {
            call = new Call(
                _calls.Count,
                name,
                time.GetTimestamp(),
                Thread.CurrentThread.IsThreadPoolThread,
                arguments);
            _calls.Add(call);
        }

        time.NoteActivity();
        return call;
    }

    public IReadOnlyList<Call> Of(params string[] names)
    {
        lock (_gate)
        {
            return [.. _calls.Where(c => names.Contains(c.Name))];
        }
    }

    public int Count(string name)
    {
        lock (_gate)
        {
            return _calls.Count(c => c.Name == name);
        }
    }
}
