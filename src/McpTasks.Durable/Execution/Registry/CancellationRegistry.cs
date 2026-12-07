using McpTasks.Durable.Execution.Contracts;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.Execution.Registry;

/// <summary>The only place that stops local work.</summary>
/// <remarks>EXE-001, EXE-002, EXE-003, EXE-004, EXE-006</remarks>
internal sealed partial class CancellationRegistry(TimeProvider timeProvider, ILogger<CancellationRegistry> logger)
    : ICancellationRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];

    /// <summary>Creates the entry of a task that is starting and returns its token.</summary>
    /// <param name="taskId">The task.</param>
    /// <param name="onCancel">
    /// Called on the cancelling thread when cancellation is first requested, after the token is marked
    /// cancelled. Unlike a callback on the token, no tool code can hold it up. It must not block.
    /// </param>
    /// <exception cref="InvalidOperationException">The task already has an entry.</exception>
    /// <remarks>EXE-001, EXE-003, EXE-025</remarks>
    public CancellationToken Add(Guid taskId, Action? onCancel = null)
    {
        lock (_gate)
        {
            if (_entries.ContainsKey(taskId))
            {
                throw new InvalidOperationException($"Task {taskId} has already been started.");
            }

            var entry = new Entry(timeProvider.GetTimestamp(), onCancel);
            _entries.Add(taskId, entry);
            return entry.Source.Token;
        }
    }

    /// <summary>Removes and disposes the entry of an ended task. An unknown task is ignored.</summary>
    /// <remarks>EXE-002</remarks>
    public void Remove(Guid taskId)
    {
        Entry? entry;
        lock (_gate)
        {
            if (!_entries.Remove(taskId, out entry))
            {
                return;
            }
        }

        if (entry.Cancellation is { IsCompleted: false } running)
        {
            // Disposing while the cancellation callbacks run is not safe.
            _ = running.ContinueWith(
                static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                entry.Source,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        else
        {
            entry.Source.Dispose();
        }
    }

    public IReadOnlyList<CancellationRegistryEntry> Snapshot()
    {
        lock (_gate)
        {
            return [.. _entries.Select(pair => new CancellationRegistryEntry(pair.Key, pair.Value.CreatedAt))];
        }
    }

    public void Cancel(Guid taskId)
    {
        Action? onCancel = null;
        lock (_gate)
        {
            if (_entries.TryGetValue(taskId, out var entry))
            {
                onCancel = RequestCancellation(taskId, entry);
            }
        }

        onCancel?.Invoke();
    }

    public void CancelAll()
    {
        List<Action?> callbacks;
        lock (_gate)
        {
            callbacks = [.. _entries.Select(pair => RequestCancellation(pair.Key, pair.Value))];
        }

        foreach (var onCancel in callbacks)
        {
            onCancel?.Invoke();
        }
    }

    // CancelAsync marks the token cancelled at once and runs the tool's callbacks elsewhere, so the
    // caller (instance loop, watchdog, drain) never waits for tool code (EXE-006). Returns the
    // entry's own callback, to be called outside the lock.
    private Action? RequestCancellation(Guid taskId, Entry entry)
    {
        if (entry.Cancellation is not null)
        {
            return null;
        }

        entry.Cancellation = entry.Source.CancelAsync();
        _ = entry.Cancellation.ContinueWith(
            failed => LogCallbackFailed(failed.Exception!, taskId),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
        return entry.OnCancel;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A cancellation callback of task {TaskId} threw.")]
    private partial void LogCallbackFailed(Exception exception, Guid taskId);

    private sealed class Entry(long createdAt, Action? onCancel)
    {
        public long CreatedAt { get; } = createdAt;

        public Action? OnCancel { get; } = onCancel;

        public CancellationTokenSource Source { get; } = new();

        public Task? Cancellation { get; set; }
    }
}
