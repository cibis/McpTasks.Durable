using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Execution.Registry;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.Execution.Results;

/// <summary>
/// Writes the status messages one running tool reports: the first at once, later ones at most once
/// per interval, the latest value winning. Dispose it when the task is about to end.
/// </summary>
/// <remarks>EXE-005, EXE-007, EXE-024, EXE-030</remarks>
#pragma warning disable CA1001 // _writes outlives Dispose: a delivery or input write may still release it.
internal sealed partial class StatusMessageWriter : IProgress<string>, IDisposable
#pragma warning restore CA1001
{
    private readonly Guid _taskId;
    private readonly Guid _instanceId;
    private readonly TimeSpan _interval;
    private readonly ITaskStorageProvider _storage;
    private readonly ITaskStatements _statements;
    private readonly IInstanceState _instance;
    private readonly CancellationRegistry _registry;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _stopped;
    private readonly SemaphoreSlim _writes = new(1, 1);
    private string? _latest;
    private bool _pending;
    private bool _writing;
    private bool _heldBack;
    private bool _disposed;
    private long? _lastAttempt;
    private CancellationToken _taskToken;

    public StatusMessageWriter(
        Guid taskId,
        Guid instanceId,
        TimeSpan interval,
        ITaskStorageProvider storage,
        ITaskStatements statements,
        IInstanceState instance,
        CancellationRegistry registry,
        TimeProvider timeProvider,
        ILogger logger)
    {
        _taskId = taskId;
        _instanceId = instanceId;
        _interval = interval;
        _storage = storage;
        _statements = statements;
        _instance = instance;
        _registry = registry;
        _timeProvider = timeProvider;
        _logger = logger;
        _stopped = _stop.Token;
    }

    // No write starts for a cancelled task, or from a fenced instance or one registered anew (EXE-007).
    private bool IsStopped =>
        _taskToken.IsCancellationRequested || _instance.IsFenced || _instance.InstanceId != _instanceId;

    /// <summary>Connects the writer to the task's registry token.</summary>
    /// <remarks>EXE-007</remarks>
    public void Attach(CancellationToken taskToken) => _taskToken = taskToken;

    /// <summary>
    /// Taken for each input and status write of the task, so that they happen one at a time.
    /// </summary>
    /// <remarks>EXE-024</remarks>
    public SemaphoreSlim Writes => _writes;

    /// <summary>The message last reported, for a write that comes with a state change.</summary>
    /// <remarks>EXE-030</remarks>
    public string? Latest
    {
        get
        {
            lock (_gate)
            {
                return _latest;
            }
        }
    }

    /// <summary>Notes that a state change stored this message, so it needs no write of its own.</summary>
    public void Written(string? message)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_latest, message))
            {
                _pending = false;
            }
        }
    }

    /// <summary>
    /// While true, reported messages are kept and not written: the task's message says that it is
    /// about to resume.
    /// </summary>
    /// <remarks>EXE-021</remarks>
    public void HoldBack(bool value)
    {
        lock (_gate)
        {
            _heldBack = value;
            StartWriting();
        }
    }

    /// <summary>Keeps the message in memory and returns; the write happens later.</summary>
    /// <remarks>EXE-030</remarks>
    public void Report(string value)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _latest = value;
            _pending = true;
            StartWriting();
        }
    }

    /// <summary>Drops what is not yet written and ignores later reports.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _stop.Cancel();
        _stop.Dispose();
    }

    // Called with the lock held.
    private void StartWriting()
    {
        if (_disposed || _writing || _heldBack || !_pending)
        {
            return;
        }

        _writing = true;
        _ = Task.Run(WritePendingAsync, CancellationToken.None);
    }

    private async Task WritePendingAsync()
    {
        try
        {
            while (true)
            {
                if (_lastAttempt is { } last)
                {
                    var wait = _interval - _timeProvider.GetElapsedTime(last);
                    if (wait > TimeSpan.Zero)
                    {
                        await Task.Delay(wait, _timeProvider, _stopped).ConfigureAwait(false);
                    }
                }

                await _writes.WaitAsync(_stopped).ConfigureAwait(false);
                try
                {
                    string? message;
                    lock (_gate)
                    {
                        if (_disposed || !_pending || _heldBack || IsStopped)
                        {
                            _writing = false;
                            return;
                        }

                        message = _latest;
                        _pending = false;
                        _lastAttempt = _timeProvider.GetTimestamp();
                    }

                    await WriteAsync(message).ConfigureAwait(false);
                }
                finally
                {
                    _writes.Release();
                }
            }
        }
        catch (OperationCanceledException) when (_stopped.IsCancellationRequested)
        {
            // The task is ending; its move carries the final message.
        }
    }

    private async Task WriteAsync(string? message)
    {
        try
        {
            var connection = await _storage
                .OpenConnectionAsync(ConnectionPlane.Data, _stopped)
                .ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                // The instance may have fenced while the connection was awaited (EXE-007).
                if (IsStopped)
                {
                    return;
                }

                var matched = await _statements
                    .UpdateStatusAsync(connection, _taskId, _instanceId, status: null, message, _stopped)
                    .ConfigureAwait(false);
                if (!matched && !_stopped.IsCancellationRequested)
                {
                    // The task ended elsewhere (EXE-005).
                    _registry.Cancel(_taskId);
                }
            }
        }
#pragma warning disable CA1031 // A status message is not worth failing the task for.
        catch (Exception exception) when (!_stopped.IsCancellationRequested)
#pragma warning restore CA1031
        {
            LogWriteFailed(_logger, exception, _taskId);

            // Try again after the interval, with a newer message if one arrives first.
            lock (_gate)
            {
                _pending = true;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The status message of task {TaskId} was not written.")]
    private static partial void LogWriteFailed(ILogger logger, Exception exception, Guid taskId);
}
