using System.Diagnostics.Metrics;
using Azure.Storage.Queues;

namespace McpTasks.Sample.Server;

/// <summary>
/// While the instance is busy, puts a short-lived message in a Storage queue so that the platform's
/// queue scale rule does not scale it in. The decision reads the library's metrics in process; nothing
/// touches the database.
/// </summary>
/// <remarks>REF-049, REF-050, REF-051</remarks>
internal sealed class BusyMarkerService : BackgroundService
{
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Cycle = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MessageTimeToLive = TimeSpan.FromSeconds(90);

    private readonly QueueClient _queue;
    private readonly SampleInstance _instance;
    private readonly TimeProvider _time;
    private readonly ILogger<BusyMarkerService> _logger;

    private readonly object _gate = new();
    private long _running;
    private long _waiting;
    private long _depth;

    public BusyMarkerService(
        QueueClient queue,
        SampleInstance instance,
        TimeProvider time,
        ILogger<BusyMarkerService> logger)
    {
        _queue = queue;
        _instance = instance;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var listener = CreateListener();
            _logger.BusyMarkerStarted(_queue.AccountName, _queue.Name);

            await Task.Delay(FirstDelay, _time, stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(Cycle, _time);
            do
            {
                await CheckAsync(listener, stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task CheckAsync(MeterListener listener, CancellationToken ct)
    {
        try
        {
            bool busy;
            lock (_gate)
            {
                _running = 0;
                _waiting = 0;
                _depth = 0;
                listener.RecordObservableInstruments();
                busy = BusyMarker.IsBusy(_running, _waiting, _depth);
            }

            if (busy)
            {
                await _queue.SendMessageAsync(_instance.Name, visibilityTimeout: null, timeToLive: MessageTimeToLive, ct)
                    .ConfigureAwait(false);
                _logger.BusyMarkerSent();
            }
            else
            {
                // The scaler counts expired messages that Storage has not deleted yet: clear, so the count is 0.
                try
                {
                    await _queue.ClearMessagesAsync(ct).ConfigureAwait(false);
                    _logger.BusyMarkerCleared();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.BusyMarkerClearFailed(ex.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.BusyMarkerSendFailed(ex.GetType().Name);
        }
    }

    private MeterListener CreateListener()
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == "McpTasks"
                && instrument.Name is "mcptasks.tasks.active" or "mcptasks.queue.depth")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<int>((i, v, t, _) => Add(i, v, t));
        listener.SetMeasurementEventCallback<long>((i, v, t, _) => Add(i, v, t));
        listener.SetMeasurementEventCallback<double>((i, v, t, _) => Add(i, (long)v, t));
        listener.Start();
        return listener;
    }

    // Called inside RecordObservableInstruments, which runs under _gate.
    private void Add(Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (instrument.Name == "mcptasks.queue.depth")
        {
            _depth += value;
            return;
        }

        foreach (var tag in tags)
        {
            if (tag.Key == "state")
            {
                switch (tag.Value?.ToString())
                {
                    case "running":
                        _running += value;
                        break;
                    case "waiting":
                        _waiting += value;
                        break;
                }

                return;
            }
        }
    }
}
