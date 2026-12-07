using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Tests.Fakes;

/// <summary>Records what the caller asks of the executor; runs nothing.</summary>
internal sealed class FakeTaskExecutor(CallLog log) : ITaskExecutor
{
    public Func<Guid, Guid, bool> OnTryDeliverAnswer { get; set; } = static (_, _) => true;

    public Func<CancellationToken, Task> OnCancelAndFailAll { get; set; } = static _ => Task.CompletedTask;

    public Func<Guid, Guid, bool> OnTryFailAbandoned { get; set; } = static (_, _) => true;

    public void Start(ClaimedTask task) => log.Record(Calls.Start, task);

    public bool TryFailAbandoned(Guid taskId, Guid instanceId)
    {
        log.Record(Calls.TryFailAbandoned, taskId, instanceId);
        return OnTryFailAbandoned(taskId, instanceId);
    }

    public bool TryDeliverAnswer(Guid taskId, Guid requestId)
    {
        log.Record(Calls.TryDeliverAnswer, taskId, requestId);
        return OnTryDeliverAnswer(taskId, requestId);
    }

    public Task CancelAndFailAllAsync(TaskTerminalReason reason, CancellationToken cancellationToken)
    {
        log.Record(Calls.CancelAndFailAll, reason, cancellationToken);
        return OnCancelAndFailAll(cancellationToken);
    }
}

/// <summary>Records the tasks handed over for the terminal callback; runs nothing.</summary>
internal sealed class FakeTerminalNotifier(CallLog log) : ITerminalNotifier
{
    /// <summary>Runs on the caller's thread after the call is recorded; may block or throw.</summary>
    public Action<ReapedTask> OnNotify { get; set; } = static _ => { };

    public void Notify(ReapedTask task, Guid instanceId)
    {
        log.Record(Calls.Notify, task, instanceId);
        OnNotify(task);
    }

    public IReadOnlyList<(ReapedTask Task, Guid InstanceId)> Notified =>
        [.. log.Of(Calls.Notify).Select(c => (c.Argument<ReapedTask>(0), c.Argument<Guid>(1)))];
}

/// <summary>A registry whose entries the test adds. Cancelled entries stay, as a slow tool's do.</summary>
internal sealed class FakeCancellationRegistry(CallLog log, FakeTimeProvider time) : ICancellationRegistry
{
    private readonly Lock _gate = new();
    private readonly List<CancellationRegistryEntry> _entries = [];

    /// <summary>Adds an entry created now, on the fake clock.</summary>
    public void Add(Guid taskId)
    {
        lock (_gate)
        {
            _entries.Add(new CancellationRegistryEntry(taskId, time.GetTimestamp()));
        }
    }

    public IReadOnlyList<CancellationRegistryEntry> Snapshot()
    {
        lock (_gate)
        {
            return [.. _entries];
        }
    }

    /// <summary>Removes the entry, as Execution does when the task has ended.</summary>
    public void Remove(Guid taskId)
    {
        lock (_gate)
        {
            _entries.RemoveAll(entry => entry.TaskId == taskId);
        }
    }

    public void Cancel(Guid taskId) => log.Record(Calls.Cancel, taskId);

    public void CancelAll() => log.Record(Calls.CancelAll);

    public IReadOnlyList<Guid> Cancelled => [.. log.Of(Calls.Cancel).Select(c => c.Argument<Guid>(0))];
}

/// <summary>
/// Slot counts the test sets. The free counts follow from them and the configured limits, as the
/// contract describes.
/// </summary>
internal sealed class FakeSlotAccounting(Func<DurableTasksOptions> options) : ISlotAccounting
{
    private volatile int _running;
    private volatile int _waiting;
    private volatile int _answers;

    public int RunningCount
    {
        get => _running;
        set => _running = value;
    }

    public int WaitingCount
    {
        get => _waiting;
        set => _waiting = value;
    }

    public int AnswersWaitingForSlot
    {
        get => _answers;
        set => _answers = value;
    }

    public int FreeRunningSlots => Math.Max(0, options().MaxConcurrentTasks - _running);

    public int FreeWaitingSlots => Math.Max(0, options().MaxWaitingTasks - _waiting);
}
