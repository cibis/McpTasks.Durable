using System.Diagnostics.Metrics;

namespace McpTasks.Sample.Server;

/// <summary>
/// Sums up the library's <c>McpTasks</c> meter in memory since the process started, for the system
/// tests. A real deployment exports the meter with OpenTelemetry instead.
/// </summary>
internal sealed class MetricsSnapshot : IDisposable
{
    private const string MeterName = "McpTasks";

    // Upper bounds in the instruments' unit (seconds).
    private static readonly double[] Bounds =
        [0.005, 0.01, 0.02, 0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10, 30, 60, 300, 1800];

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Series> _series = new(StringComparer.Ordinal);
    private readonly MeterListener _listener = new();

    public MetricsSnapshot()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == MeterName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<int>((i, value, tags, _) => Record(i, value, tags));
        _listener.SetMeasurementEventCallback<long>((i, value, tags, _) => Record(i, value, tags));
        _listener.SetMeasurementEventCallback<double>((i, value, tags, _) => Record(i, value, tags));
        _listener.Start();
    }

    /// <summary>Every series, after reading the observable instruments now.</summary>
    public IReadOnlyList<Series> Read()
    {
        lock (_gate)
        {
            // An observable instrument that reports nothing now must not show an old value.
            foreach (var key in _series.Where(s => s.Value.Kind == "observable").Select(s => s.Key).ToList())
            {
                _series.Remove(key);
            }

            _listener.RecordObservableInstruments();
            return [.. _series.Values.Select(s => s.Copy()).OrderBy(s => s.Name, StringComparer.Ordinal)];
        }
    }

    public void Dispose() => _listener.Dispose();

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var copy = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var tag in tags)
        {
            copy[tag.Key] = tag.Value?.ToString() ?? "";
        }

        var key = instrument.Name + "|" + string.Join(",", copy.Select(t => t.Key + "=" + t.Value));
        var kind = instrument.IsObservable ? "observable"
            : instrument.GetType().Name.StartsWith("Histogram", StringComparison.Ordinal) ? "histogram"
            : "counter";

        // The lock is reentrant: observable measurements arrive while Read holds it.
        lock (_gate)
        {
            if (!_series.TryGetValue(key, out var series))
            {
                series = new Series
                {
                    Name = instrument.Name,
                    Kind = kind,
                    Tags = copy,
                    Buckets = kind == "histogram"
                        ? Bounds.ToDictionary(
                            b => b.ToString(System.Globalization.CultureInfo.InvariantCulture), _ => 0L)
                        : null,
                };
                _series.Add(key, series);
            }

            series.Add(value);
        }
    }

    /// <summary>One instrument with one set of tags.</summary>
    internal sealed class Series
    {
        public required string Name { get; init; }

        /// <summary><c>counter</c>, <c>histogram</c> or <c>observable</c>.</summary>
        public required string Kind { get; init; }

        public required IReadOnlyDictionary<string, string> Tags { get; init; }

        /// <summary>The number of measurements.</summary>
        public long Count { get; private set; }

        /// <summary>Counter: the total. Histogram: the sum. Observable: the current value.</summary>
        public double Value { get; private set; }

        /// <summary>The largest measurement.</summary>
        public double Max { get; private set; }

        /// <summary>Histogram only: for each upper bound, the measurements at or below it.</summary>
        public Dictionary<string, long>? Buckets { get; init; }

        public void Add(double value)
        {
            Max = Count == 0 ? value : Math.Max(Max, value);
            Count++;
            Value = Kind == "observable" ? value : Value + value;
            if (Buckets is null)
            {
                return;
            }

            foreach (var bound in Bounds)
            {
                if (value <= bound)
                {
                    Buckets[bound.ToString(System.Globalization.CultureInfo.InvariantCulture)]++;
                }
            }
        }

        public Series Copy() => new()
        {
            Name = Name,
            Kind = Kind,
            Tags = Tags,
            Count = Count,
            Value = Value,
            Max = Max,
            Buckets = Buckets is null ? null : new Dictionary<string, long>(Buckets),
        };
    }
}
