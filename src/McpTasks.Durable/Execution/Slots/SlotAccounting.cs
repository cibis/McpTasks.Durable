using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Execution.Slots;

/// <summary>The running and waiting slots of this instance.</summary>
/// <remarks>EXE-010, EXE-011</remarks>
internal sealed class SlotAccounting : ISlotAccounting, IDisposable
{
    private readonly int _maxRunning;
    private readonly int _maxWaiting;
    private readonly SemaphoreSlim _running;
    private readonly Lock _gate = new();
    private int _held;
    private int _reserved;
    private int _answersWaiting;

    public SlotAccounting(IOptions<DurableTasksOptions> options)
    {
        _maxRunning = options.Value.MaxConcurrentTasks;
        _maxWaiting = options.Value.MaxWaitingTasks;
        _running = new SemaphoreSlim(_maxRunning, _maxRunning);
    }

    public int RunningCount => _maxRunning - _running.CurrentCount;

    public int WaitingCount => Volatile.Read(ref _held);

    public int FreeRunningSlots => _running.CurrentCount;

    public int FreeWaitingSlots
    {
        get
        {
            lock (_gate)
            {
                return Math.Max(0, _maxWaiting - _held - _reserved);
            }
        }
    }

    public int AnswersWaitingForSlot => Volatile.Read(ref _answersWaiting);

    /// <summary>Takes a running slot if one is free now.</summary>
    public bool TryAcquireRunning() => _running.Wait(0);

    /// <summary>Waits until a running slot is free and takes it.</summary>
    public Task AcquireRunningAsync(CancellationToken cancellationToken) =>
        _running.WaitAsync(cancellationToken);

    /// <summary>Gives back a running slot.</summary>
    public void ReleaseRunning() => _running.Release();

    /// <summary>
    /// Sets a waiting slot aside while a task's first request is being stored, if one is free.
    /// </summary>
    /// <remarks>EXE-010, EXE-026</remarks>
    public bool TryReserveWaiting()
    {
        lock (_gate)
        {
            if (_held + _reserved >= _maxWaiting)
            {
                return false;
            }

            _reserved++;
            return true;
        }
    }

    /// <summary>Gives back a reserved waiting slot that no wait took.</summary>
    public void CancelWaitingReservation()
    {
        lock (_gate)
        {
            _reserved--;
        }
    }

    /// <summary>Turns a reservation into the slot of a held wait.</summary>
    public void HoldReservedWaiting()
    {
        lock (_gate)
        {
            _reserved--;
            _held++;
        }
    }

    /// <summary>Gives back the slot of a held wait.</summary>
    public void ReleaseWaiting()
    {
        lock (_gate)
        {
            _held--;
        }
    }

    /// <summary>Adds a task to, or takes it from, those whose answers wait for a running slot.</summary>
    /// <remarks>EXE-011, EXE-021</remarks>
    public void CountAnswerWaiting(bool waiting)
    {
        if (waiting)
        {
            Interlocked.Increment(ref _answersWaiting);
        }
        else
        {
            Interlocked.Decrement(ref _answersWaiting);
        }
    }

    public void Dispose() => _running.Dispose();
}
