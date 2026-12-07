using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.Tests.Telemetry;

/// <summary>One measurement, with its attributes as text.</summary>
internal sealed record Measurement(
    Instrument Instrument,
    double Value,
    IReadOnlyDictionary<string, string?> Tags)
{
    public string Name => Instrument.Name;
}

/// <summary>
/// Listens to the instruments one container creates. Meters made through the container's
/// <see cref="IMeterFactory"/> carry that factory as their scope, which keeps tests that run in
/// parallel apart.
/// </summary>
internal sealed class MeterRecorder : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly ConcurrentDictionary<Instrument, byte> _instruments = new();
    private readonly ConcurrentQueue<Measurement> _measurements = new();

    public MeterRecorder(IMeterFactory factory)
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, factory))
            {
                _instruments.TryAdd(instrument, 0);
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<byte>((i, v, t, _) => Add(i, v, t));
        _listener.SetMeasurementEventCallback<short>((i, v, t, _) => Add(i, v, t));
        _listener.SetMeasurementEventCallback<int>((i, v, t, _) => Add(i, v, t));
        _listener.SetMeasurementEventCallback<long>((i, v, t, _) => Add(i, v, t));
        _listener.SetMeasurementEventCallback<float>((i, v, t, _) => Add(i, v, t));
        _listener.SetMeasurementEventCallback<double>((i, v, t, _) => Add(i, v, t));
        _listener.SetMeasurementEventCallback<decimal>((i, v, t, _) => Add(i, (double)v, t));
        _listener.Start();
    }

    public IReadOnlyList<Instrument> Instruments => [.. _instruments.Keys];

    /// <summary>The measurements of the counters and histograms recorded so far.</summary>
    public IReadOnlyList<Measurement> Recorded => [.. _measurements];

    /// <summary>Collects the observable instruments and returns what they report now.</summary>
    public IReadOnlyList<Measurement> Collect()
    {
        lock (_listener)
        {
            var before = _measurements.Count;
            _listener.RecordObservableInstruments();
            return [.. _measurements.Skip(before)];
        }
    }

    public void Dispose() => _listener.Dispose();

    private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var copy = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var tag in tags)
        {
            copy.Add(tag.Key, tag.Value?.ToString());
        }

        _measurements.Enqueue(new Measurement(instrument, value, copy));
    }
}

/// <summary>The telemetry registration alone, with a recorder on its meter.</summary>
internal sealed class TelemetryHarness : IDisposable
{
    private readonly ServiceProvider _services;

    public TelemetryHarness(Action<DurableTasksOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddOptions<DurableTasksOptions>().Configure(o => configure?.Invoke(o));
        services.AddMcpTasksTelemetry();
        _services = services.BuildServiceProvider();
        Recorder = new MeterRecorder(_services.GetRequiredService<IMeterFactory>());
        Metrics = _services.GetRequiredService<IMcpTasksMetrics>();
        Tracing = _services.GetRequiredService<IMcpTasksTracing>();
    }

    public IServiceProvider Services => _services;

    public MeterRecorder Recorder { get; }

    public IMcpTasksMetrics Metrics { get; }

    public IMcpTasksTracing Tracing { get; }

    public void Dispose()
    {
        Recorder.Dispose();
        _services.Dispose();
    }
}
