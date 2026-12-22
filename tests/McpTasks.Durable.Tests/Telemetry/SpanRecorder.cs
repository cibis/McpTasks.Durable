using System.Collections.Concurrent;
using System.Diagnostics;
using McpTasks.Durable.Telemetry.Contracts;

namespace McpTasks.Durable.Tests.Telemetry;

/// <summary>One finished span, as it was when it stopped.</summary>
internal sealed record RecordedSpan(
    string Name,
    ActivityKind Kind,
    string Id,
    string? ParentId,
    ActivityTraceId TraceId,
    ActivitySpanId ParentSpanId,
    ActivityStatusCode Status,
    string? StatusDescription,
    IReadOnlyDictionary<string, string?> Tags,
    int EventCount,
    int LinkCount)
{
    /// <summary>Whether the span starts a trace of its own.</summary>
    public bool IsRoot => ParentSpanId == default;

    public string? Tag(string key) => Tags.TryGetValue(key, out var value) ? value : null;

    public string? TaskId => Tag(McpTasksTelemetry.SpanAttributes.TaskId);

    public string? Outcome => Tag(McpTasksTelemetry.SpanAttributes.Outcome);

    /// <summary>The attribute keys, sorted.</summary>
    public IReadOnlyList<string> Keys => [.. Tags.Keys.Order(StringComparer.Ordinal)];

    internal static RecordedSpan From(Activity activity) => new(
        activity.OperationName,
        activity.Kind,
        activity.Id ?? string.Empty,
        activity.ParentId,
        activity.TraceId,
        activity.ParentSpanId,
        activity.Status,
        activity.StatusDescription,
        activity.TagObjects.ToDictionary(t => t.Key, t => t.Value?.ToString(), StringComparer.Ordinal),
        activity.Events.Count(),
        activity.Links.Count());
}

/// <summary>
/// An <see cref="ActivityListener"/> on exactly one <see cref="ActivitySource"/> (the one of a
/// container, TEL-001), so that tests running in parallel never see each other's spans. Records every
/// span when it stops.
/// </summary>
internal sealed class SpanRecorder : IDisposable
{
    private readonly ActivityListener _listener;
    private readonly ConcurrentQueue<RecordedSpan> _spans = new();

    /// <param name="source">The source to record.</param>
    /// <param name="alsoSources">Names of further sources to sample, for ambient activities a test makes.</param>
    public SpanRecorder(ActivitySource source, params string[] alsoSources)
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = candidate => ReferenceEquals(candidate, source) || alsoSources.Contains(candidate.Name),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (ReferenceEquals(activity.Source, source))
                {
                    _spans.Enqueue(RecordedSpan.From(activity));
                }
            },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public IReadOnlyList<RecordedSpan> Spans => [.. _spans];

    public IReadOnlyList<RecordedSpan> Named(string name) => [.. _spans.Where(s => s.Name == name)];

    /// <summary>The one span of the name; fails if there is none or several.</summary>
    public RecordedSpan Single(string name) => Assert.Single(Named(name));

    public void Dispose() => _listener.Dispose();
}
