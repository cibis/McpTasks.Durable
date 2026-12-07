using System.Diagnostics.CodeAnalysis;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Storage.Read;

/// <summary>
/// A least-recently-used cache of finished tasks, bounded by <see cref="FinishedTaskCacheLimits"/>.
/// Finished rows never change, so an entry leaves only when its result expires or to make room.
/// </summary>
/// <remarks>STO-020, STO-021</remarks>
internal sealed class FinishedTaskCache(TimeProvider timeProvider)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, LinkedListNode<Entry>> _entries = [];

    // Most recently used first.
    private readonly LinkedList<Entry> _order = new();
    private long _bytes;

    public bool TryGet(Guid taskId, [NotNullWhen(true)] out FinishedTaskSnapshot? snapshot)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(taskId, out var node))
            {
                // Elapsed time on this machine's monotonic clock against a lifetime computed on the
                // database clock: no two clocks are compared (STO-016).
                if (timeProvider.GetElapsedTime(node.Value.ReadStarted) < node.Value.Lifetime)
                {
                    _order.Remove(node);
                    _order.AddFirst(node);
                    snapshot = node.Value.Snapshot;
                    return true;
                }

                Remove(node);
            }
        }

        snapshot = null;
        return false;
    }

    public void Add(FinishedTaskSnapshot snapshot, long readStarted, TimeSpan lifetime)
    {
        var size = (snapshot.Row.Result?.Length ?? 0) + FinishedTaskCacheLimits.EntryOverheadBytes;
        if (lifetime <= TimeSpan.Zero || size > FinishedTaskCacheLimits.MaxBytes)
        {
            return;
        }

        lock (_gate)
        {
            if (_entries.TryGetValue(snapshot.Row.TaskId, out var existing))
            {
                Remove(existing);
            }

            while (_bytes + size > FinishedTaskCacheLimits.MaxBytes && _order.Last is { } oldest)
            {
                Remove(oldest);
            }

            _entries[snapshot.Row.TaskId] =
                _order.AddFirst(new Entry(snapshot, readStarted, lifetime, size));
            _bytes += size;
        }
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        _order.Remove(node);
        _entries.Remove(node.Value.Snapshot.Row.TaskId);
        _bytes -= node.Value.Size;
    }

    private sealed record Entry(
        FinishedTaskSnapshot Snapshot,
        long ReadStarted,
        TimeSpan Lifetime,
        long Size);
}
