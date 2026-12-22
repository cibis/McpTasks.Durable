using System.Collections.Concurrent;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Execution.Registry;
using McpTasks.Durable.Execution.Results;
using McpTasks.Durable.Execution.Slots;
using McpTasks.Durable.Execution.Waits;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Execution.Executor;

/// <summary>Runs claimed tools in-process and ends their tasks.</summary>
/// <remarks>
/// EXE-001, EXE-002, EXE-005, EXE-006, EXE-007, EXE-020…027, EXE-030…035, EXE-037, EXE-038, EXE-039, EXE-040, EXE-041, TEL-014
/// </remarks>
internal sealed partial class TaskExecutor : ITaskExecutor
{
    private const int MaxStoredResultBytes = 1024 * 1024;
    private const string ToolFailedMessage = "The tool failed.";
    private const string DrainedMessage = "The server shut down before the task finished.";
    private const string InputTimeoutMessage = "The task waited too long for input.";
    private const string NotStoredMessage = "The outcome of the task could not be stored.";
    private const string AbandonedMessage = "The server stopped running the task before it finished.";

    private readonly IMcpTasksTracing _tracing;
    private readonly ITaskToolInvoker _invoker;
    private readonly IInstanceState _instance;
    private readonly CancellationRegistry _registry;
    private readonly SlotAccounting _slots;
    private readonly FinalMove _finalMove;
    private readonly TerminalNotifier _notifier;
    private readonly ITaskStorageProvider _storage;
    private readonly ITaskStatements _statements;
    private readonly TimeProvider _timeProvider;
    private readonly DurableTasksOptions _options;
    private readonly ILogger<TaskExecutor> _logger;

    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<Guid, TaskExecution> _executions = new();
    private readonly HashSet<Guid> _abandoned = [];

    // Tasks whose tool was started here, with the registration, until a final move for them is stored
    // (EXE-040). Guarded by the lock.
    private readonly Dictionary<Guid, Guid> _started = [];
    private Guid _startedInstance;
    private bool _ending;

    public TaskExecutor(
        ITaskToolInvoker invoker,
        IInstanceState instance,
        CancellationRegistry registry,
        SlotAccounting slots,
        FinalMove finalMove,
        TerminalNotifier notifier,
        ITaskStorageProvider storage,
        ITaskStatements statements,
        TimeProvider timeProvider,
        IMcpTasksMetrics metrics,
        IMcpTasksTracing tracing,
        IOptions<DurableTasksOptions> options,
        ILogger<TaskExecutor> logger)
    {
        _tracing = tracing;
        _invoker = invoker;
        _instance = instance;
        _registry = registry;
        _slots = slots;
        _finalMove = finalMove;
        _notifier = notifier;
        _storage = storage;
        _statements = statements;
        _timeProvider = timeProvider;
        _options = options.Value;
        _logger = logger;

        metrics.ObserveActiveTasks(
            () => new ActiveTaskCounts(_instance.InstanceId, _slots.RunningCount, _slots.WaitingCount));
        metrics.ObserveAnswersWaitingForSlot(() => _slots.AnswersWaitingForSlot);
    }

    /// <remarks>EXE-001, EXE-038</remarks>
    public void Start(ClaimedTask task)
    {
        ArgumentNullException.ThrowIfNull(task);

        var instanceId = _instance.InstanceId;
        TaskExecution execution;
        CancellationToken token;
        bool ending;
        lock (_gate)
        {
            var status = new StatusMessageWriter(
                task.TaskId,
                instanceId,
                _options.StatusMessageInterval,
                _storage,
                _statements,
                _instance,
                _registry,
                _timeProvider,
                _logger);
            var input = new HeldWaitInput(
                task.TaskId,
                instanceId,
                _options,
                _storage,
                _statements,
                _instance,
                _registry,
                _slots,
                status,
                _timeProvider,
                _logger);
            execution = new TaskExecution(task, instanceId, status, input);
            token = _registry.Add(task.TaskId, input.Close);
            status.Attach(token);
            input.Attach(
                wait => _ = Task.Run(() => TimeOutAsync(execution, wait), CancellationToken.None),
                token);
            _executions[task.TaskId] = execution;
            RememberStarted(task.TaskId, instanceId);
            ending = _ending;
        }

        try
        {
            // A claim that raced a fence or the drain deadline must not escape their cancel-all.
            if (ending || _instance.IsFenced)
            {
                _registry.Cancel(task.TaskId);
            }

            if (_slots.TryAcquireRunning())
            {
                execution.Input.RunningSlotAcquired();
            }

            _ = Task.Run(() => RunAsync(execution, token), CancellationToken.None);
        }
        catch
        {
            // A start that fails leaves nothing behind, so the task shows as abandoned (EXE-038).
            execution.Input.Close();
            execution.Input.ReleaseRunningSlot();
            execution.Status.Dispose();
            lock (_gate)
            {
                Forget(execution);

                // The tool did not run, so it is not remembered as started (EXE-041).
                _started.Remove(task.TaskId);
            }

            throw;
        }
    }

    /// <remarks>EXE-039, EXE-040, EXE-041</remarks>
    public bool TryFailAbandoned(Guid taskId, Guid instanceId)
    {
        bool ranHere;
        lock (_gate)
        {
            if (_ending
                || _executions.ContainsKey(taskId)
                || _instance.IsFenced
                || _instance.InstanceId != instanceId
                || !_abandoned.Add(taskId))
            {
                return false;
            }

            // Absent from the memory of this registration: the tool never ran here. Whatever the
            // memory cannot tell stays a failure.
            ranHere = _started.TryGetValue(taskId, out var owner) && owner == instanceId;
        }

        _ = Task.Run(() => EndAbandonedAsync(taskId, instanceId, ranHere), CancellationToken.None);
        return true;
    }

    // Called with the lock held. A new registration drops what an older one remembered: its tasks
    // belong to another owner (EXE-040).
    private void RememberStarted(Guid taskId, Guid instanceId)
    {
        if (_startedInstance != instanceId)
        {
            foreach (var key in _started.Where(entry => entry.Value != instanceId).Select(entry => entry.Key).ToList())
            {
                _started.Remove(key);
            }

            _startedInstance = instanceId;
        }

        _started[taskId] = instanceId;
    }

    /// <remarks>EXE-021, EXE-022, EXE-024, EXE-027</remarks>
    public bool TryDeliverAnswer(Guid taskId, Guid requestId) =>
        _executions.TryGetValue(taskId, out var execution) && execution.Input.TryDeliver(requestId);

    public async Task CancelAndFailAllAsync(TaskTerminalReason reason, CancellationToken cancellationToken)
    {
        if (reason == TaskTerminalReason.None)
        {
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "A failed task needs a reason.");
        }

        TaskExecution[] remaining;
        lock (_gate)
        {
            _ending = true;
            remaining = [.. _executions.Values];
            foreach (var execution in remaining)
            {
                execution.IsDrainPending = true;
            }
        }

        _registry.CancelAll();

        var parallel = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, _options.MainPoolMax),
            CancellationToken = cancellationToken,
        };
        try
        {
            await Parallel.ForEachAsync(
                    remaining,
                    parallel,
                    async (execution, token) =>
                    {
                        try
                        {
                            await FailAsync(execution, reason, token).ConfigureAwait(false);
                        }
                        finally
                        {
                            EndDrain(execution);
                        }
                    })
                .ConfigureAwait(false);
        }
        finally
        {
            // Those the cancellation kept from starting.
            foreach (var execution in remaining)
            {
                EndDrain(execution);
            }
        }

        // So that shutdown does not cut the callbacks off (EXE-035).
        await _notifier.WaitForPendingAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task FailAsync(
        TaskExecution execution,
        TaskTerminalReason reason,
        CancellationToken cancellationToken)
    {
        var request = CreateMove(execution, TaskTerminalStatus.Failed, reason, DrainedMessage, result: null);
        var outcome = await _finalMove
            .RunAsync(request, () => execution.TryClaimMove(MoveOwner.Drain), cancellationToken)
            .ConfigureAwait(false);

        if (outcome == FinalMoveResult.NotClaimed)
        {
            // The tool finished first and keeps its result, or the input timeout was issued first:
            // wait for that move (EXE-023, EXE-034).
            var other = execution.IsTimedOut ? execution.TimeoutSettled : execution.Settled;
            await other.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (outcome is FinalMoveResult.Moved or FinalMoveResult.EndedElsewhere)
        {
            execution.IsMoveStored = true;
            if (outcome == FinalMoveResult.Moved)
            {
                Notify(request);
            }

            // The task is terminal, whether or not its tool has stopped (EXE-002).
            _registry.Remove(execution.Claimed.TaskId);
        }
    }

    // The drain will write no more for this task.
    private void EndDrain(TaskExecution execution)
    {
        lock (_gate)
        {
            if (!execution.IsDrainPending)
            {
                return;
            }

            execution.IsDrainPending = false;
            if (execution.HasToolExited)
            {
                Forget(execution);
            }
        }
    }

    // Removes the task: from now on this instance is not running it (EXE-002, EXE-039). Called with
    // the lock held.
    private void Forget(TaskExecution execution)
    {
        _registry.Remove(execution.Claimed.TaskId);
        _executions.TryRemove(execution.Claimed.TaskId, out _);

        // Until a move is stored, the task stays remembered as one that ran here (EXE-040).
        if (execution.IsMoveStored)
        {
            _started.Remove(execution.Claimed.TaskId);
        }
    }

    // Ends a task that is claimed by this instance and that it is not running (EXE-039).
    private async Task EndAbandonedAsync(Guid taskId, Guid instanceId, bool ranHere)
    {
        try
        {
            if (ranHere)
            {
                await FailAbandonedAsync(taskId, instanceId).ConfigureAwait(false);
            }
            else
            {
                await RequeueAbandonedAsync(taskId, instanceId).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // Nobody awaits this task; a later call tries again.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            if (ranHere)
            {
                LogAbandonedFailed(exception, taskId);
            }
            else
            {
                LogRequeueFailed(exception, taskId);
            }
        }
        finally
        {
            lock (_gate)
            {
                _abandoned.Remove(taskId);
            }
        }
    }

    // The tool ran here and its end was not stored: it fails (EXE-040).
    private async Task FailAbandonedAsync(Guid taskId, Guid instanceId)
    {
        var request = CreateMove(
            taskId,
            instanceId,
            TaskTerminalStatus.Failed,
            TaskTerminalReason.ToolError,
            AbandonedMessage,
            result: null);
        var outcome = await _finalMove.RunAsync(request, static () => true, CancellationToken.None)
            .ConfigureAwait(false);
        if (outcome is FinalMoveResult.Moved or FinalMoveResult.EndedElsewhere)
        {
            lock (_gate)
            {
                _started.Remove(taskId);
            }
        }

        if (outcome == FinalMoveResult.Moved)
        {
            Notify(request);
        }
    }

    // The tool never ran here: the task goes back to the queue, once; the next poll asks again if it
    // fails (EXE-041).
    private async Task RequeueAbandonedAsync(Guid taskId, Guid instanceId)
    {
        var connection = await _storage
            .OpenConnectionAsync(ConnectionPlane.Data, CancellationToken.None)
            .ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            // The same refusals as at the request, checked again once the connection is open (EXE-007).
            lock (_gate)
            {
                if (_ending
                    || _executions.ContainsKey(taskId)
                    || _instance.IsFenced
                    || _instance.InstanceId != instanceId
                    || (_started.TryGetValue(taskId, out var owner) && owner == instanceId))
                {
                    return;
                }
            }

            await _statements.RequeueTaskAsync(connection, taskId, instanceId, CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    // Ends a held wait older than MaxInputWait (EXE-023).
    private async Task TimeOutAsync(TaskExecution execution, HeldWait wait)
    {
        var taskId = execution.Claimed.TaskId;
        var claimed = false;
        bool TryClaim() =>
            claimed = execution.Input.TryExpire(wait, () => execution.TryClaimMove(MoveOwner.InputTimeout));

        try
        {
            var request = CreateMove(
                execution,
                TaskTerminalStatus.Failed,
                TaskTerminalReason.InputTimeout,
                InputTimeoutMessage,
                result: null);
            var outcome = await _finalMove.RunAsync(request, TryClaim, CancellationToken.None).ConfigureAwait(false);

            // Given up before the first attempt: the wait still ends, unless something else ended it.
            var unmoved = outcome is FinalMoveResult.GivenUp or FinalMoveResult.Failed;
            if (outcome == FinalMoveResult.NotClaimed || (unmoved && !TryClaim()))
            {
                return;
            }

            if (outcome is FinalMoveResult.Moved or FinalMoveResult.EndedElsewhere)
            {
                execution.IsMoveStored = true;
            }

            if (outcome == FinalMoveResult.Moved)
            {
                Notify(request);
            }

            // Only now that the move is settled.
            _registry.Cancel(taskId);
            if (!unmoved)
            {
                _registry.Remove(taskId);
            }
        }
#pragma warning disable CA1031 // Nobody awaits this task, so a failure must be logged here.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogExecutionFailed(exception, taskId);
            if (claimed)
            {
                _registry.Cancel(taskId);
            }
        }
        finally
        {
            if (claimed)
            {
                execution.SettleTimeout();
            }
        }
    }

    private async Task RunAsync(TaskExecution execution, CancellationToken token)
    {
        var taskId = execution.Claimed.TaskId;
        try
        {
            // Only when an answer or another start took the last slot after the claim (EXE-010).
            if (!execution.Input.HoldsRunningSlot)
            {
                await _slots.AcquireRunningAsync(token).ConfigureAwait(false);
                execution.Input.RunningSlotAcquired();
            }

            token.ThrowIfCancellationRequested();

            // The whole run, a root started and finished on this thread, so the final move is its
            // child (TEL-014).
            using var span = _tracing.StartExecution(
                taskId.ToString(),
                execution.Claimed.ToolName,
                execution.InstanceId.ToString());

            var request = await InvokeAsync(execution, token).ConfigureAwait(false);
            if (request is null)
            {
                return;
            }

            // Not stopped by the task's token: a tool that returned before it was cancelled keeps its
            // result (EXE-034).
            bool TryClaim() => execution.TryClaimMove(MoveOwner.Tool);
            var outcome = await _finalMove
                .RunAsync(request, TryClaim, CancellationToken.None)
                .ConfigureAwait(false);
            if (outcome == FinalMoveResult.Failed)
            {
                // The outcome cannot be stored: end the task without it (EXE-037).
                request = CreateMove(
                    execution,
                    TaskTerminalStatus.Failed,
                    TaskTerminalReason.ToolError,
                    NotStoredMessage,
                    result: null);
                outcome = await _finalMove
                    .TryOnceAsync(request, TryClaim, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            if (outcome is FinalMoveResult.Moved or FinalMoveResult.EndedElsewhere)
            {
                execution.IsMoveStored = true;
            }

            if (outcome == FinalMoveResult.Moved)
            {
                // The values of the metric (TEL-004, TEL-014).
                var status = StoredValues.From(request.Status);
                _tracing.SetTerminal(
                    span,
                    status,
                    request.Status == TaskTerminalStatus.Failed ? StoredValues.From(request.Reason) ?? status : status);
                Notify(request);
            }
            else if (outcome == FinalMoveResult.EndedElsewhere)
            {
                _tracing.SetOutcome(span, McpTasksTelemetry.Outcomes.NoEffect);
                _registry.Cancel(taskId);
            }
            else if (outcome is FinalMoveResult.GivenUp or FinalMoveResult.Failed)
            {
                _tracing.SetInfrastructureFailure(span);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Cancelled while waiting for a slot. Nothing to write here.
        }
#pragma warning disable CA1031 // Nobody awaits this task, so a failure must be logged here.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogExecutionFailed(exception, taskId);
        }
        finally
        {
            execution.Input.Close();
            execution.Status.Dispose();
            execution.Input.ReleaseRunningSlot();

            // The entry stays while this instance may still write for the task (EXE-002).
            if (execution.IsTimedOut)
            {
                await execution.TimeoutSettled.ConfigureAwait(false);
            }

            lock (_gate)
            {
                execution.HasToolExited = true;
                if (!execution.IsDrainPending)
                {
                    Forget(execution);
                }
            }

            execution.Settle();
        }
    }

    // The move that the tool's outcome asks for, or null if its token was cancelled (EXE-031).
    private async Task<MoveRequest?> InvokeAsync(TaskExecution execution, CancellationToken token)
    {
        ToolOutcome outcome;
        try
        {
            outcome = await _invoker
                .InvokeAsync(execution.Claimed, execution.Status, execution.Input, token)
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Once the token is cancelled, how the call ended does not matter (EXE-031).
        catch (Exception) when (token.IsCancellationRequested)
#pragma warning restore CA1031
        {
            return null;
        }
#pragma warning disable CA1031 // Whatever the invoker throws ends its task as tool_error (EXE-031).
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogToolFailed(exception, execution.Claimed.TaskId, execution.Claimed.ToolName);
            return CreateMove(
                execution, TaskTerminalStatus.Failed, TaskTerminalReason.ToolError, ToolFailedMessage, result: null);
        }
        finally
        {
            // The tool has exited: its waits end and its messages are dropped, before the final move
            // (EXE-025, EXE-030).
            execution.Input.Close();
            execution.Status.Dispose();
        }

        // A stopped tool can still return a result (EXE-031).
        if (token.IsCancellationRequested)
        {
            return null;
        }

        var limit = Math.Min(_options.MaxResultBytes, MaxStoredResultBytes);
        var fits = outcome.Payload.Length <= limit;
        if (outcome.Failed)
        {
            ReadOnlyMemory<byte>? error = null;
            if (fits)
            {
                error = outcome.Payload;
            }

            return CreateMove(
                execution, TaskTerminalStatus.Failed, TaskTerminalReason.ToolError, ToolFailedMessage, error);
        }

        var result = outcome.Payload;
        if (!fits)
        {
            LogResultTooLarge(execution.Claimed.TaskId, execution.Claimed.ToolName, result.Length, limit);
            result = TooLargeResult.Create(limit);
        }

        return CreateMove(
            execution, TaskTerminalStatus.Completed, TaskTerminalReason.None, message: null, result);
    }

    private void Notify(MoveRequest move) =>
        _notifier.Notify(move.TaskId, move.OwnerInstanceId!.Value, move.Status, move.Reason);

    private MoveRequest CreateMove(
        TaskExecution execution,
        TaskTerminalStatus status,
        TaskTerminalReason reason,
        string? message,
        ReadOnlyMemory<byte>? result) =>
        CreateMove(execution.Claimed.TaskId, execution.InstanceId, status, reason, message, result);

    private MoveRequest CreateMove(
        Guid taskId,
        Guid instanceId,
        TaskTerminalStatus status,
        TaskTerminalReason reason,
        string? message,
        ReadOnlyMemory<byte>? result) =>
        new(
            taskId,
            status,
            reason,
            message,
            result,
            instanceId,
            _options.TaskTtl,
            _options.FinishedRetention ?? _options.TaskTtl);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tool {ToolName} of task {TaskId} threw.")]
    private partial void LogToolFailed(Exception exception, Guid taskId, string toolName);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The result of tool {ToolName} of task {TaskId} has {Length} bytes, over the limit of {Limit}; "
            + "it is replaced by a tool error.")]
    private partial void LogResultTooLarge(Guid taskId, string toolName, int length, int limit);

    [LoggerMessage(Level = LogLevel.Error, Message = "The execution of task {TaskId} failed; the task may stay active.")]
    private partial void LogExecutionFailed(Exception exception, Guid taskId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The abandoned task {TaskId} was not returned to the queue.")]
    private partial void LogRequeueFailed(Exception exception, Guid taskId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The abandoned task {TaskId} was not ended.")]
    private partial void LogAbandonedFailed(Exception exception, Guid taskId);
}
