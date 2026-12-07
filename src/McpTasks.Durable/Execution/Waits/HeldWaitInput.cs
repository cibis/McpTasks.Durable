using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Execution.Registry;
using McpTasks.Durable.Execution.Results;
using McpTasks.Durable.Execution.Slots;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.Execution.Waits;

/// <summary>
/// The input requests, the held wait and the running slot of one execution. Nothing is awaited while
/// its lock is held. The task's input and status writes take turns through
/// <see cref="StatusMessageWriter.Writes"/>.
/// </summary>
/// <remarks>EXE-007, EXE-020…027</remarks>
#pragma warning disable CA1001 // The source has no timer or wait handle, and late callers still read it.
internal sealed partial class HeldWaitInput : ITaskInput
#pragma warning restore CA1001
{
    private const string ResumingMessage = "Answer received, resuming shortly";

    private readonly Guid _taskId;
    private readonly Guid _instanceId;
    private readonly DurableTasksOptions _options;
    private readonly ITaskStorageProvider _storage;
    private readonly ITaskStatements _statements;
    private readonly IInstanceState _instance;
    private readonly CancellationRegistry _registry;
    private readonly SlotAccounting _slots;
    private readonly StatusMessageWriter _status;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _end = new();
    private readonly CancellationToken _ended;
    private readonly TaskCompletionSource _closedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationToken _taskToken;
    private Action<HeldWait> _expired = static _ => { };
    private HeldWait? _wait;
    private bool _holdsRunningSlot;
    private bool _waitingForSlot;
    private volatile bool _closed;

    public HeldWaitInput(
        Guid taskId,
        Guid instanceId,
        DurableTasksOptions options,
        ITaskStorageProvider storage,
        ITaskStatements statements,
        IInstanceState instance,
        CancellationRegistry registry,
        SlotAccounting slots,
        StatusMessageWriter status,
        TimeProvider timeProvider,
        ILogger logger)
    {
        _taskId = taskId;
        _instanceId = instanceId;
        _options = options;
        _storage = storage;
        _statements = statements;
        _instance = instance;
        _registry = registry;
        _slots = slots;
        _status = status;
        _timeProvider = timeProvider;
        _logger = logger;
        _ended = _end.Token;
    }

    public bool HoldsRunningSlot
    {
        get
        {
            lock (_gate)
            {
                return _holdsRunningSlot;
            }
        }
    }

    // No request is stored and no answer released from now on (EXE-025).
    private bool IsClosed => _closed || _taskToken.IsCancellationRequested;

    // A fenced instance, or one registered anew, does nothing more for its old tasks.
    private bool IsStale => _instance.IsFenced || _instance.InstanceId != _instanceId;

    /// <summary>Connects the run to its registry token and to whoever ends an expired wait.</summary>
    public void Attach(Action<HeldWait> expired, CancellationToken taskToken)
    {
        _taskToken = taskToken;
        _expired = expired;
    }

    /// <summary>Records the running slot the execution waited for.</summary>
    public void RunningSlotAcquired()
    {
        lock (_gate)
        {
            _holdsRunningSlot = true;
        }
    }

    /// <summary>Gives back the running slot, if the task holds one.</summary>
    public void ReleaseRunningSlot()
    {
        lock (_gate)
        {
            ReleaseRunningSlotLocked();
        }
    }

    /// <inheritdoc/>
    /// <remarks>EXE-020, EXE-024, EXE-025, EXE-026</remarks>
    public async Task<ReadOnlyMemory<byte>?> RequestAsync(
        Guid requestId,
        ReadOnlyMemory<byte> request,
        CancellationToken cancellationToken)
    {
        // The token stops this caller's waiting only: the request is stored and held all the same.
        var held = HoldAsync(requestId, request);
        await Task.WhenAny(held, _closedSignal.Task).WaitAsync(cancellationToken).ConfigureAwait(false);
        return held.IsCompleted ? await held.ConfigureAwait(false) : null;
    }

    /// <summary>
    /// Takes one request of the held wait as answered and, once all are and a running slot is free,
    /// starts the delivery. Does no I/O on the calling thread.
    /// </summary>
    /// <remarks>EXE-021, EXE-024, EXE-027</remarks>
    public bool TryDeliver(Guid requestId)
    {
        lock (_gate)
        {
            if (IsClosed || IsStale || _wait is not { IsTimingOut: false } wait || wait.Find(requestId) is not { } request)
            {
                return false;
            }

            request.IsAnswered = true;
            if (wait.IsResuming || !wait.AllAnswered)
            {
                return false;
            }

            _status.HoldBack(true);
            if (!_slots.TryAcquireRunning())
            {
                SetWaitingForSlot(true);
                StartNotice(wait);
                return false;
            }

            _holdsRunningSlot = true;
            wait.IsResuming = true;
            SetWaitingForSlot(false);

            // Queued now, so that a request made from here on is stored after the resume (EXE-024).
            var turn = _status.Writes.WaitAsync(_ended);
            _ = Task.Run(() => DeliverAsync(wait, turn), CancellationToken.None);
            return true;
        }
    }

    /// <summary>
    /// Claims the end of an expired wait for the input timeout move. Once it returns true, it stays
    /// true and no answer of the wait is released.
    /// </summary>
    /// <param name="wait">The expired wait.</param>
    /// <param name="claimMove">Claims the task's final move.</param>
    /// <remarks>EXE-023</remarks>
    public bool TryExpire(HeldWait wait, Func<bool> claimMove)
    {
        lock (_gate)
        {
            if (wait.IsTimingOut)
            {
                return true;
            }

            if (IsClosed || _wait != wait || !claimMove())
            {
                return false;
            }

            wait.IsTimingOut = true;
            SetWaitingForSlot(false);
            return true;
        }
    }

    /// <summary>
    /// Ends the wait without an answer and refuses later requests: the token was cancelled or the tool
    /// has exited. Returns without waiting for anyone.
    /// </summary>
    /// <remarks>EXE-006, EXE-025</remarks>
    public void Close()
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            if (_wait is not null)
            {
                EndWaitLocked();
            }
        }

        // The providers' cancellation callbacks run elsewhere (EXE-006).
        _ = _end.CancelAsync();
        _closedSignal.TrySetResult();
    }

    private async Task<ReadOnlyMemory<byte>?> HoldAsync(Guid requestId, ReadOnlyMemory<byte> request)
    {
        Task<ReadOnlyMemory<byte>?> released;
        try
        {
            await _status.Writes.WaitAsync(_ended).ConfigureAwait(false);
            try
            {
                var stored = await StoreAsync(requestId, request).ConfigureAwait(false);
                if (stored is null)
                {
                    return null;
                }

                released = stored.Released;
            }
            finally
            {
                _status.Writes.Release();
            }
        }
#pragma warning disable CA1031 // Once the wait has ended, how the write failed does not matter (EXE-025).
        catch (Exception) when (IsClosed)
#pragma warning restore CA1031
        {
            return null;
        }

        return await released.ConfigureAwait(false);
    }

    // Stores the request and holds the wait; null means "no answer". Called with the write lock.
    private async Task<HeldRequest?> StoreAsync(Guid requestId, ReadOnlyMemory<byte> request)
    {
        var reserved = false;
        lock (_gate)
        {
            if (IsClosed)
            {
                return null;
            }

            // The task is ending: no write, and no answer when its wait ends (EXE-023).
            if (_wait is { IsTimingOut: true })
            {
                return new HeldRequest(requestId);
            }

            if (_wait is null)
            {
                if (!_slots.TryReserveWaiting())
                {
                    throw new InvalidOperationException(
                        $"The input request was refused: this instance already holds {_options.MaxWaitingTasks} waiting tasks.");
                }

                reserved = true;
            }
        }

        try
        {
            if (IsStale)
            {
                _registry.Cancel(_taskId);
                return null;
            }

            var message = _status.Latest;
            bool matched;
            var connection = await _storage
                .OpenConnectionAsync(ConnectionPlane.Data, _ended)
                .ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                // The instance may have fenced while the connection was awaited (EXE-007).
                if (IsStale)
                {
                    _registry.Cancel(_taskId);
                }

                if (IsClosed)
                {
                    return null;
                }

                matched = await _statements
                    .InsertInputRequestAsync(
                        connection, _taskId, _instanceId, requestId, request, message, _ended)
                    .ConfigureAwait(false);
            }

            if (!matched)
            {
                // The task ended elsewhere (EXE-005).
                _registry.Cancel(_taskId);
                return null;
            }

            lock (_gate)
            {
                if (IsClosed)
                {
                    return null;
                }

                if (_wait is null)
                {
                    BeginWaitLocked();
                    reserved = false;
                }

                var held = _wait!.Add(requestId);
                SetWaitingForSlot(false);
                _status.Written(message);
                _status.HoldBack(false);
                return held;
            }
        }
        finally
        {
            if (reserved)
            {
                _slots.CancelWaitingReservation();
            }
        }
    }

    private void BeginWaitLocked()
    {
        ReleaseRunningSlotLocked();
        _slots.HoldReservedWaiting();

        var wait = new HeldWait();
        _wait = wait;
        wait.Timer = _timeProvider.CreateTimer(
            _ => _expired(wait), state: null, _options.MaxInputWait, Timeout.InfiniteTimeSpan);
    }

    private void EndWaitLocked()
    {
        _wait!.Timer?.Dispose();
        _wait = null;
        SetWaitingForSlot(false);
        _slots.ReleaseWaiting();
    }

    private void ReleaseRunningSlotLocked()
    {
        if (_holdsRunningSlot)
        {
            _holdsRunningSlot = false;
            _slots.ReleaseRunning();
        }
    }

    // A task counts once among those waiting for a slot (EXE-011).
    private void SetWaitingForSlot(bool waiting)
    {
        if (_waitingForSlot != waiting)
        {
            _waitingForSlot = waiting;
            _slots.CountAnswerWaiting(waiting);
        }
    }

    // A failed write is tried again by a later handover, after the interval (EXE-030).
    private void StartNotice(HeldWait wait)
    {
        if (wait.NoticeWritten
            || wait.NoticePending
            || (wait.NoticeAttempt is { } last
                && _timeProvider.GetElapsedTime(last) < _options.StatusMessageInterval))
        {
            return;
        }

        wait.NoticePending = true;
        wait.NoticeAttempt = _timeProvider.GetTimestamp();
        _ = Task.Run(() => WriteNoticeAsync(wait), CancellationToken.None);
    }

    private async Task WriteNoticeAsync(HeldWait wait)
    {
        try
        {
            await _status.Writes.WaitAsync(_ended).ConfigureAwait(false);
            try
            {
                lock (_gate)
                {
                    if (IsClosed || IsStale || _wait != wait || !_waitingForSlot)
                    {
                        wait.NoticeAttempt = null;
                        return;
                    }
                }

                var written = await WriteStatusAsync(status: null, ResumingMessage).ConfigureAwait(false);
                if (written is not true)
                {
                    if (written is false)
                    {
                        _registry.Cancel(_taskId);
                    }

                    return;
                }

                lock (_gate)
                {
                    wait.NoticeWritten = true;
                }
            }
            finally
            {
                _status.Writes.Release();
            }
        }
#pragma warning disable CA1031 // A status message is not worth failing the task for.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            if (!IsClosed)
            {
                LogNoticeFailed(_logger, exception, _taskId);
            }
        }
        finally
        {
            lock (_gate)
            {
                wait.NoticePending = false;
            }
        }
    }

    private async Task DeliverAsync(HeldWait wait, Task turn)
    {
        try
        {
            await turn.ConfigureAwait(false);
            try
            {
                if (!await ResumeAsync(wait).ConfigureAwait(false))
                {
                    GiveBack(wait);
                }
            }
            finally
            {
                _status.Writes.Release();
            }
        }
#pragma warning disable CA1031 // Nobody awaits this task; the next handover retries the delivery (EXE-027).
        catch (Exception exception)
#pragma warning restore CA1031
        {
            if (!IsClosed)
            {
                LogDeliveryFailed(_logger, exception, _taskId);
                GiveBack(wait);
            }
        }
    }

    // Claims, reads, writes "working" and releases (EXE-024). False leaves the wait held.
    private async Task<bool> ResumeAsync(HeldWait wait)
    {
        foreach (var request in wait.Requests)
        {
            if (request.IsClaimed)
            {
                continue;
            }

            // An input write that was ahead of this delivery may have added an unanswered request.
            if (!CanResume(wait) || !await ClaimAsync(request).ConfigureAwait(false))
            {
                return false;
            }
        }

        foreach (var request in wait.Requests)
        {
            if (request.Answer is null && !await ReadAsync(wait, request).ConfigureAwait(false))
            {
                return false;
            }
        }

        if (!CanResume(wait))
        {
            return false;
        }

        var message = _status.Latest;
        try
        {
            var written = await WriteStatusAsync(ActiveTaskStatus.Working, message).ConfigureAwait(false);
            if (written is not true)
            {
                if (written is false)
                {
                    // The task ended elsewhere (EXE-005).
                    _registry.Cancel(_taskId);
                }

                return false;
            }

            _status.Written(message);
        }
#pragma warning disable CA1031 // A failed "working" write does not delay the answers (EXE-024).
        catch (Exception exception) when (!IsClosed)
#pragma warning restore CA1031
        {
            LogWorkingFailed(_logger, exception, _taskId);
        }

        lock (_gate)
        {
            if (!CanResume(wait))
            {
                return false;
            }

            EndWaitLocked();
            _status.HoldBack(false);
            foreach (var request in wait.Requests)
            {
                request.Release();
            }

            return true;
        }
    }

    private bool CanResume(HeldWait wait)
    {
        lock (_gate)
        {
            return !IsClosed && !IsStale && _wait == wait && !wait.IsTimingOut && wait.AllAnswered;
        }
    }

    // The delivery claim is not fenced by the instance (EXE-005, STO-019).
    private async Task<bool> ClaimAsync(HeldRequest request)
    {
        var connection = await _storage
            .OpenConnectionAsync(ConnectionPlane.Data, _ended)
            .ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            // The instance may have fenced while the connection was awaited (EXE-007).
            if (IsClosed || IsStale)
            {
                return false;
            }

            var outcome = await _storage.Dialect
                .ClaimDeliveryAsync(connection, request.RequestId, _ended)
                .ConfigureAwait(false);
            if (outcome != DeliveryClaimOutcome.Claimed)
            {
                // Not ours to release (EXE-022).
                LogClaimNotWon(_logger, _taskId, request.RequestId);
                return false;
            }
        }

        request.IsClaimed = true;
        return true;
    }

    // The claim is won, so only this execution can still release the answer: retry the read (EXE-027).
    private async Task<bool> ReadAsync(HeldWait wait, HeldRequest request)
    {
        var delay = _options.FinalMoveRetryInitialDelay;
        var maxDelay = _options.FinalMoveRetryMaxDelay;

        while (CanResume(wait))
        {
            try
            {
                var connection = await _storage
                    .OpenConnectionAsync(ConnectionPlane.Data, _ended)
                    .ConfigureAwait(false);
                await using (connection.ConfigureAwait(false))
                {
                    var answer = await _statements
                        .ReadAnswerAsync(connection, request.RequestId, _ended)
                        .ConfigureAwait(false);
                    if (answer is null)
                    {
                        // The request is gone with its task.
                        _registry.Cancel(_taskId);
                        return false;
                    }

                    request.Answer = answer;
                    return true;
                }
            }
#pragma warning disable CA1031 // Whatever failed, the claimed answer is still to be read.
            catch (Exception exception) when (!IsClosed)
#pragma warning restore CA1031
            {
                LogReadFailed(_logger, exception, _taskId, request.RequestId);
            }

            await Task.Delay(delay, _timeProvider, _ended).ConfigureAwait(false);
            delay = delay * 2 < maxDelay ? delay * 2 : maxDelay;
        }

        return false;
    }

    // The task stays a held wait, and a later handover starts again (EXE-027).
    private void GiveBack(HeldWait wait)
    {
        lock (_gate)
        {
            // A closed run's slot is given back when its execution ends.
            if (IsClosed)
            {
                return;
            }

            wait.IsResuming = false;
            ReleaseRunningSlotLocked();
        }
    }

    // Null means nothing was written: the wait ended or the instance fenced (EXE-007).
    private async Task<bool?> WriteStatusAsync(ActiveTaskStatus? status, string? message)
    {
        var connection = await _storage
            .OpenConnectionAsync(ConnectionPlane.Data, _ended)
            .ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            if (IsClosed || IsStale)
            {
                return null;
            }

            return await _statements
                .UpdateStatusAsync(connection, _taskId, _instanceId, status, message, _ended)
                .ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The resuming message of task {TaskId} was not written.")]
    private static partial void LogNoticeFailed(ILogger logger, Exception exception, Guid taskId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The answers of task {TaskId} were not delivered; the next handover retries.")]
    private static partial void LogDeliveryFailed(ILogger logger, Exception exception, Guid taskId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The delivery claim of task {TaskId}, request {RequestId}, changed no row; its answer is not released.")]
    private static partial void LogClaimNotWon(ILogger logger, Guid taskId, Guid requestId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The claimed answer of task {TaskId}, request {RequestId}, was not read; retrying.")]
    private static partial void LogReadFailed(ILogger logger, Exception exception, Guid taskId, Guid requestId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Task {TaskId} was not set back to working; its answers are released.")]
    private static partial void LogWorkingFailed(ILogger logger, Exception exception, Guid taskId);
}
