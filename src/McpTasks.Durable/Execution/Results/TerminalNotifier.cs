using System.Collections.Concurrent;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.Execution.Results;

/// <summary>Runs the user's terminal callback after a move this instance won.</summary>
/// <remarks>EXE-035, EXE-036, HST-031</remarks>
#pragma warning disable CA1001 // The semaphore has no wait handle, and late callbacks still release it.
internal sealed partial class TerminalNotifier(
#pragma warning restore CA1001
    IServiceScopeFactory scopes,
    ITaskStorageProvider storage,
    ITaskStatements statements,
    ILogger<TerminalNotifier> logger) : ITerminalNotifier
{
    // One reaper batch can hand over 500 tasks at once (EXE-036).
    private const int MaxHandedOverCallbacks = 16;

    private readonly SemaphoreSlim _handedOver = new(MaxHandedOverCallbacks, MaxHandedOverCallbacks);
    private readonly ConcurrentDictionary<Task, bool> _pending = new();

    /// <summary>
    /// Starts the callback, if one is registered, for a move of Execution's own, reading the task's
    /// data first, and returns without waiting for it.
    /// </summary>
    /// <remarks>EXE-035</remarks>
    public void Notify(Guid taskId, Guid instanceId, TaskTerminalStatus status, TaskTerminalReason reason) =>
        Track(Task.Run(
            () => RunCallbackAsync(taskId, () => ReadContextAsync(taskId, instanceId, status, reason)),
            CancellationToken.None));

    /// <remarks>EXE-036</remarks>
    public void Notify(ReapedTask task, Guid instanceId)
    {
        ArgumentNullException.ThrowIfNull(task);

        Track(Task.Run(() => RunInTurnAsync(task, instanceId), CancellationToken.None));
    }

    /// <summary>Waits for the callbacks started or handed over so far.</summary>
    /// <remarks>EXE-035</remarks>
    public Task WaitForPendingAsync(CancellationToken cancellationToken) =>
        Task.WhenAll(_pending.Keys).WaitAsync(cancellationToken);

    private void Track(Task notification)
    {
        _pending.TryAdd(notification, true);
        _ = notification.ContinueWith(
            done => _pending.TryRemove(done, out _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task RunInTurnAsync(ReapedTask task, Guid instanceId)
    {
        await _handedOver.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await RunCallbackAsync(
                    task.TaskId,
                    () => Task.FromResult<TerminalTaskContext?>(CreateContext(
                        task.TaskId, instanceId, TaskTerminalStatus.Failed, task.Reason, task.Ended)))
                .ConfigureAwait(false);
        }
        finally
        {
            _handedOver.Release();
        }
    }

    // The context is asked for only when a callback is registered.
    private async Task RunCallbackAsync(Guid taskId, Func<Task<TerminalTaskContext?>> getContext)
    {
        try
        {
            // A scope per call, so the callback may be registered with any lifetime.
            var scope = scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var callback = scope.ServiceProvider.GetService<IMcpTaskTerminalCallback>();
                if (callback is null)
                {
                    return;
                }

                var context = await getContext().ConfigureAwait(false);
                if (context is null)
                {
                    LogNoEndedTask(taskId);
                    return;
                }

                await callback.OnTaskEndedAsync(context, CancellationToken.None).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // The callback cannot change the outcome (HST-031).
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogCallbackFailed(exception, taskId);
        }
    }

    // Null when the task has no finished row (STO-019).
    private async Task<TerminalTaskContext?> ReadContextAsync(
        Guid taskId,
        Guid instanceId,
        TaskTerminalStatus status,
        TaskTerminalReason reason)
    {
        EndedTaskSummary? ended;
        var connection = await storage
            .OpenConnectionAsync(ConnectionPlane.Data, CancellationToken.None)
            .ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            ended = await statements
                .ReadEndedTaskAsync(connection, taskId, CancellationToken.None)
                .ConfigureAwait(false);
        }

        return ended is null ? null : CreateContext(taskId, instanceId, status, reason, ended);
    }

    private static TerminalTaskContext CreateContext(
        Guid taskId,
        Guid instanceId,
        TaskTerminalStatus status,
        TaskTerminalReason reason,
        EndedTaskSummary ended) =>
        new()
        {
            TaskId = taskId,
            Owner = new McpTaskOwner(ended.OwnerIssuer, ended.OwnerSubject),
            ToolName = ended.ToolName,
            Status = status,
            Reason = reason,
            QueuedDuration = ended.QueuedDuration,
            RunDuration = ended.RunDuration,
            EndedAt = ended.EndedAt,
            InstanceId = instanceId,
        };

    [LoggerMessage(Level = LogLevel.Warning, Message = "The terminal callback of task {TaskId} failed.")]
    private partial void LogCallbackFailed(Exception exception, Guid taskId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Task {TaskId} has no finished row; its terminal callback did not run.")]
    private partial void LogNoEndedTask(Guid taskId);
}
