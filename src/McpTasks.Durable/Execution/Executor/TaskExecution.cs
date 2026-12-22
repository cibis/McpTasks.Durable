using McpTasks.Durable.Execution.Results;
using McpTasks.Durable.Execution.Waits;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Execution.Executor;

/// <summary>One started task, from <c>Start</c> until its tool has exited and its move is settled.</summary>
internal sealed class TaskExecution(
    ClaimedTask claimed,
    Guid instanceId,
    StatusMessageWriter status,
    HeldWaitInput input)
{
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _timeoutSettled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _moveOwner;
    private bool _moveStored;

    public ClaimedTask Claimed { get; } = claimed;

    /// <summary>The instance that claimed the task; every write is fenced by it (EXE-005).</summary>
    public Guid InstanceId { get; } = instanceId;

    /// <summary>Takes the tool's status messages.</summary>
    public StatusMessageWriter Status { get; } = status;

    /// <summary>Takes the tool's input requests and owns the task's slots.</summary>
    public HeldWaitInput Input { get; } = input;

    /// <summary>Completes when the tool path has nothing more to do.</summary>
    public Task Settled => _settled.Task;

    /// <summary>Completes when an input timeout that claimed the move has nothing more to do.</summary>
    public Task TimeoutSettled => _timeoutSettled.Task;

    /// <summary>
    /// The tool path is over. Guarded, like <see cref="IsDrainPending"/>, by the executor's lock.
    /// </summary>
    public bool HasToolExited { get; set; }

    /// <summary>The drain-deadline end may still write for the task, so its entry stays (EXE-002).</summary>
    public bool IsDrainPending { get; set; }

    /// <summary>
    /// A final move of this run was stored, or found the task ended elsewhere (EXE-040). Set before the
    /// run's entry is forgotten.
    /// </summary>
    public bool IsMoveStored
    {
        get => Volatile.Read(ref _moveStored);
        set => Volatile.Write(ref _moveStored, value);
    }

    /// <summary>The input timeout claimed the final move.</summary>
    public bool IsTimedOut => (MoveOwner)Volatile.Read(ref _moveOwner) == MoveOwner.InputTimeout;

    /// <summary>
    /// Decides who ends the task, the tool's outcome, the input timeout or the drain: the first claim
    /// wins, and the winner may claim again when it retries.
    /// </summary>
    /// <remarks>EXE-023, EXE-034</remarks>
    public bool TryClaimMove(MoveOwner owner)
    {
        var previous = (MoveOwner)Interlocked.CompareExchange(ref _moveOwner, (int)owner, (int)MoveOwner.None);
        return previous == MoveOwner.None || previous == owner;
    }

    public void Settle() => _settled.TrySetResult();

    public void SettleTimeout() => _timeoutSettled.TrySetResult();
}
