namespace McpTasks.Durable.Execution.Contracts;

/// <summary>
/// The running and waiting slots of this instance. Every value is held in memory: reading it never
/// blocks or does I/O. Each property is read on its own, so two reads may see different moments.
/// </summary>
/// <remarks>EXE-010, EXE-011</remarks>
internal interface ISlotAccounting
{
    /// <summary>Tasks holding a running slot.</summary>
    /// <remarks>EXE-010</remarks>
    public int RunningCount { get; }

    /// <summary>
    /// Held waits, including those whose answer is waiting for a running slot. They hold no running
    /// slot.
    /// </summary>
    /// <remarks>EXE-010</remarks>
    public int WaitingCount { get; }

    /// <summary>Running slots not in use, up to <c>MaxConcurrentTasks</c>. Never negative.</summary>
    /// <remarks>EXE-011</remarks>
    public int FreeRunningSlots { get; }

    /// <summary>Waiting slots not in use, up to <c>MaxWaitingTasks</c>. Never negative.</summary>
    /// <remarks>EXE-011</remarks>
    public int FreeWaitingSlots { get; }

    /// <summary>
    /// Tasks whose every input request is answered and which are waiting for a running slot. A task
    /// counts once, and not while any of its requests is unanswered. While above zero the instance
    /// claims no new tasks.
    /// </summary>
    /// <remarks>EXE-011, EXE-021</remarks>
    public int AnswersWaitingForSlot { get; }
}
