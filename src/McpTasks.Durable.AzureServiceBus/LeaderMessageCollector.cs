using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.AzureServiceBus;

/// <summary>
/// Collects the leader signals of a 500 ms window (it starts at the first signal after an empty collector)
/// and hands them to one send. Every caller completes when the send that carries its signal completes and
/// gets that send's result.
/// </summary>
/// <remarks>SBR-015, SBR-016, SBR-009</remarks>
internal sealed class LeaderMessageCollector : IAsyncDisposable
{
    /// <summary>The length of the collecting window.</summary>
    /// <remarks>SBR-015</remarks>
    internal static readonly TimeSpan Window = TimeSpan.FromMilliseconds(500);

    /// <summary>The most signals one send carries; a full window is sent at once.</summary>
    /// <remarks>SBR-015</remarks>
    internal const int MaxSignals = 100;

    /// <summary>How long dispose waits for sends under way.</summary>
    /// <remarks>SBR-016</remarks>
    internal static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time;
    private readonly Func<IReadOnlyList<McpTaskSignal>, CancellationToken, Task> _send;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _stopToken;
    private readonly object _gate = new();
    private readonly HashSet<Batch> _inflight = [];
    private Batch? _current;
    private ITimer? _timer;
    private bool _disposed;

    internal LeaderMessageCollector(
        TimeProvider time,
        Func<IReadOnlyList<McpTaskSignal>, CancellationToken, Task> send)
    {
        _time = time;
        _send = send;
        _stopToken = _stop.Token;
    }

    /// <summary>Adds a signal; completes when the send that carries it completed, throws when it failed.</summary>
    /// <remarks>SBR-015</remarks>
    internal Task AddAsync(McpTaskSignal signal, CancellationToken cancellationToken)
    {
        Batch batch;
        var sendNow = false;
        lock (_gate)
        {
            if (_current is null)
            {
                _current = new Batch();
                if (!_disposed)
                {
                    _timer = _time.CreateTimer(OnTimer, null, Window, Timeout.InfiniteTimeSpan);
                }
            }

            batch = _current;
            batch.Signals.Add(signal);
            if (_disposed || batch.Signals.Count >= MaxSignals)
            {
                Detach();
                sendNow = true;
            }
        }

        if (sendNow)
        {
            _ = SendAsync(batch);
        }

        return batch.Done.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Sends the collected signals, waits for sends under way (at most <see cref="FlushTimeout"/>) and stops.</summary>
    /// <remarks>SBR-016, SBR-009</remarks>
    public async ValueTask DisposeAsync()
    {
        Batch? last;
        Task[] pending;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            last = Detach();
            pending = [.. _inflight.Select(b => b.Done.Task)];
        }

        if (last is not null)
        {
            _ = SendAsync(last);
            pending = [.. pending, last.Done.Task];
        }

        try
        {
            await Task.WhenAll(pending).WaitAsync(FlushTimeout, _time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
#pragma warning disable CA1031 // The callers got the failures; dispose only waits.
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        _stop.Dispose();
    }

    // Takes the collecting batch out; the caller holds the lock and sends it.
    private Batch? Detach()
    {
        var batch = _current;
        _current = null;
        _timer?.Dispose();
        _timer = null;
        if (batch is not null)
        {
            _inflight.Add(batch);
        }

        return batch;
    }

    private void OnTimer(object? state)
    {
        Batch? batch;
        lock (_gate)
        {
            batch = Detach();
        }

        if (batch is not null)
        {
            _ = SendAsync(batch);
        }
    }

    private async Task SendAsync(Batch batch)
    {
        try
        {
            await _send(batch.Signals, _stopToken).ConfigureAwait(false);
            batch.Done.SetResult();
        }
#pragma warning disable CA1031 // Every caller of the batch gets the exception.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            batch.Done.SetException(ex);
        }
        finally
        {
            lock (_gate)
            {
                _inflight.Remove(batch);
            }
        }
    }

    private sealed class Batch
    {
        internal List<McpTaskSignal> Signals { get; } = [];

        internal TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
