using System.Text.Json;

namespace McpTasks.SystemTests.Infrastructure;

/// <summary>One series of <c>/sample/metrics</c> (sample server README, "Metrics").</summary>
public sealed record MetricSeries(
    string Name,
    IReadOnlyDictionary<string, string> Tags,
    long Count,
    double Value,
    IReadOnlyDictionary<string, long> Buckets);

/// <summary>A snapshot of one instance's metrics.</summary>
public sealed class Metrics
{
    private Metrics(IReadOnlyList<MetricSeries> series) => Series = series;

    public IReadOnlyList<MetricSeries> Series { get; }

    public static async Task<Metrics> ReadAsync(HttpClient http, Uri app, CancellationToken cancellationToken)
    {
        var text = await http.GetStringAsync(new Uri(app, "/sample/metrics"), cancellationToken);
        using var document = JsonDocument.Parse(text);
        var series = new List<MetricSeries>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var tags = new Dictionary<string, string>();
            if (item.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Object)
            {
                foreach (var tag in t.EnumerateObject())
                {
                    tags[tag.Name] = tag.Value.ToString();
                }
            }

            var buckets = new Dictionary<string, long>();
            if (item.TryGetProperty("buckets", out var b) && b.ValueKind == JsonValueKind.Object)
            {
                foreach (var bucket in b.EnumerateObject())
                {
                    buckets[bucket.Name] = bucket.Value.GetInt64();
                }
            }

            series.Add(new MetricSeries(
                item.GetProperty("name").GetString()!,
                tags,
                Number(item, "count") is { } count ? (long)count : 0,
                Number(item, "value") ?? 0,
                buckets));
        }

        return new Metrics(series);
    }

    /// <summary>The sum of the values of every series of a counter, optionally with one tag value.</summary>
    public double Total(string name, string? tag = null, string? tagValue = null) =>
        Of(name, tag, tagValue).Sum(s => s.Value);

    /// <summary>Observations of a histogram.</summary>
    public long Observations(string name, string? tag = null, string? tagValue = null) =>
        Of(name, tag, tagValue).Sum(s => s.Count);

    /// <summary>Observations of a histogram at or below an upper bound.</summary>
    public long AtMost(string name, string bound, string? tag = null, string? tagValue = null) =>
        Of(name, tag, tagValue).Sum(s => s.Buckets.TryGetValue(bound, out var n)
            ? n
            : throw new InvalidOperationException($"{name} has no bucket {bound}: {string.Join(' ', s.Buckets.Keys)}"));

    public IEnumerable<MetricSeries> Of(string name, string? tag = null, string? tagValue = null) =>
        Series.Where(s => s.Name == name
            && (tag is null || (s.Tags.TryGetValue(tag, out var v) && v == tagValue)));

    private static double? Number(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
}
