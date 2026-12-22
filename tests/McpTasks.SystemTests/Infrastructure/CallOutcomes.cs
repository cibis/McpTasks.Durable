using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace McpTasks.SystemTests.Infrastructure;

/// <summary>What the calls of a load test were answered with, and how long the answers took.</summary>
public sealed class CallOutcomes
{
    public const string Accepted = "accepted";

    private readonly ConcurrentDictionary<string, ConcurrentBag<double>> _seconds = new();

    /// <summary>Calls that got neither a result nor a refusal.</summary>
    public int Failures => _seconds
        .Where(o => o.Key != Accepted && !o.Key.StartsWith("refused ", StringComparison.Ordinal))
        .Sum(o => o.Value.Count);

    public int Total => _seconds.Sum(o => o.Value.Count);

    public int Count(string outcome) => _seconds.TryGetValue(outcome, out var times) ? times.Count : 0;

    public int Refused(string reason) => Count($"refused {reason}");

    /// <summary>Sends one call, records its outcome and returns the reply, or null when there was none.</summary>
    public async Task<McpReply?> SendAsync(Func<Task<McpReply>> call, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        McpReply? reply = null;
        string outcome;
        try
        {
            reply = await call();
            outcome = reply.Error switch
            {
                null => Accepted,
                // A refusal is recognised by retryAfterSeconds (Protocol/Contracts/README.md).
                { RetryAfterSeconds: not null } refusal => $"refused {refusal.Reason}",
                var error => $"error {error.Code} {error.Message}",
            };
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            outcome = "no reply (client timeout)";
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or JsonException)
        {
            outcome = $"no reply ({exception.GetType().Name})";
        }

        _seconds.GetOrAdd(outcome, _ => []).Add(watch.Elapsed.TotalSeconds);
        if (outcome != Accepted && !outcome.StartsWith("refused ", StringComparison.Ordinal) && _firstFailures.Count < FirstFailuresKept)
        {
            _firstFailures.Enqueue(FormattableString.Invariant($"{outcome} after {watch.Elapsed.TotalSeconds:F3} s"));
        }

        return reply;
    }

    private const int FirstFailuresKept = 5;

    private readonly ConcurrentQueue<string> _firstFailures = new();

    /// <summary>The first few calls that got neither a result nor a refusal: the outcome (status or exception type, message) and its duration.</summary>
    public IReadOnlyCollection<string> FirstFailures => [.. _firstFailures];

    /// <summary>Calls without a reply or with an error, by outcome, for the outcomes whose key satisfies <paramref name="match"/>.</summary>
    public int FailuresMatching(Func<string, bool> match) => _seconds
        .Where(o => o.Key != Accepted && !o.Key.StartsWith("refused ", StringComparison.Ordinal) && match(o.Key))
        .Sum(o => o.Value.Count);

    /// <summary>"outcome: count (median, p99, max seconds)" for every outcome, most frequent first.</summary>
    public IEnumerable<string> Describe() => _seconds
        .OrderByDescending(o => o.Value.Count)
        .Select(o =>
        {
            var times = o.Value.Order().ToArray();
            return FormattableString.Invariant(
                $"{o.Key}: {times.Length} (median {times[times.Length / 2]:F3} s, p99 {times[(int)(0.99 * (times.Length - 1))]:F3} s, max {times[^1]:F3} s)");
        });
}
