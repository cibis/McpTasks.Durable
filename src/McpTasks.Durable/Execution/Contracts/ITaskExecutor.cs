using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Execution.Contracts;

/// <summary>
/// Runs the tasks this instance has claimed, delivers answers to them, ends them at the drain
/// deadline and ends those it was claimed for but is not running. Safe to call from any thread.
/// </summary>
/// <remarks>EXE-001, EXE-021, EXE-034, EXE-038, EXE-039</remarks>
internal interface ITaskExecutor
{
    /// <summary>
    /// Starts the tool of a claimed task in-process. The task has a cancellation registry entry, and
    /// takes a running slot if one is free, before this returns; otherwise its tool waits for a slot.
    /// Does not wait for the tool.
    /// </summary>
    /// <param name="task">A task just claimed by this instance, within its free running slots.</param>
    /// <exception cref="InvalidOperationException">
    /// The task has already been started; the earlier run is not affected.
    /// </exception>
    /// <remarks>
    /// <para>
    /// If it throws, for any reason, this call has left no registry entry and holds no slot, and the
    /// tool is not run: the task is abandoned (<see cref="TryFailAbandoned"/>).
    /// </para>
    /// <para>EXE-001, EXE-003, EXE-010, EXE-038</para>
    /// </remarks>
    public void Start(ClaimedTask task);

    /// <summary>
    /// Ends a task that the database shows as claimed by this instance and that this instance is not
    /// running: its claim reply was lost, its <see cref="Start"/> threw or was never called, or
    /// Execution could not store its end. If its tool never started here, returns it to the queue
    /// (once; a failed requeue is logged and a later call asks again). If its tool started here and
    /// its end was not stored, starts the owner move to failed /
    /// <see cref="TaskTerminalReason.ToolError"/> with no result, retried, counted and followed by
    /// the terminal callback like any other final move; if it does not succeed, a later call starts
    /// it again. Returns without waiting; it never blocks and does no I/O on the calling thread. Does
    /// nothing for a task this instance runs.
    /// </summary>
    /// <param name="taskId">The task.</param>
    /// <param name="instanceId">
    /// The registration under which the database showed the task, the owner the move is fenced by.
    /// </param>
    /// <returns>
    /// <see langword="true"/> if this call started the move or requeue, which can still find the task
    /// already ended or moved. <see langword="false"/> if the task is running here, such a move of it is under way,
    /// the instance is fenced or <paramref name="instanceId"/> is not its current one, or
    /// <see cref="CancelAndFailAllAsync"/> has been called.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The caller must have called <see cref="Start"/> for every task of every claim it has received
    /// before the database read that showed <paramref name="taskId"/> began. A task that finished
    /// during that read is no longer running here; the caller avoids a needless move for it by taking
    /// the registry snapshot before the read and calling only for tasks absent from that snapshot.
    /// </para>
    /// <para>EXE-005, EXE-007, EXE-039, EXE-040, EXE-041</para>
    /// </remarks>
    public bool TryFailAbandoned(Guid taskId, Guid instanceId);

    /// <summary>
    /// Tells a held wait that one of its requests is answered. When every request of the wait is
    /// answered, delivers them if a running slot is free; otherwise the task waits for a slot, which
    /// a later call takes. Never blocks and does no I/O on the calling thread: the delivery claims run
    /// afterwards. Calling again for the same request is safe, and retries a delivery that failed
    /// before it released the answers.
    /// </summary>
    /// <param name="taskId">The task that asked.</param>
    /// <param name="requestId">The answered input request.</param>
    /// <returns>
    /// <see langword="true"/> if this call took a running slot and started the delivery, which can
    /// still lose the delivery claim. <see langword="false"/> if another request of the wait is still
    /// unanswered, the task waits for a slot, its delivery has already started, or this instance holds
    /// no such wait.
    /// </returns>
    /// <remarks>EXE-021, EXE-022, EXE-024, EXE-027</remarks>
    public bool TryDeliverAnswer(Guid taskId, Guid requestId);

    /// <summary>
    /// Cancels every remaining task, running or held, and moves each to failed with
    /// <paramref name="reason"/>, fenced by this instance. A tool that returned before its token was
    /// cancelled keeps its result.
    /// </summary>
    /// <param name="reason">Why the tasks fail: <see cref="TaskTerminalReason.Drained"/> at the drain deadline.</param>
    /// <param name="cancellationToken">
    /// Stops the moves. A task not moved by then stays active for the reaper.
    /// </param>
    /// <remarks>EXE-004, EXE-005, EXE-034</remarks>
    public Task CancelAndFailAllAsync(TaskTerminalReason reason, CancellationToken cancellationToken);
}
