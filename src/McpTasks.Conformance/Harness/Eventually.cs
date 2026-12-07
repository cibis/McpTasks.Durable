using System.Diagnostics;
using Xunit;

namespace McpTasks.Conformance.Harness;

/// <summary>Waits for a condition with a deadline (CNF-007). Nothing in the suite waits for a fixed time.</summary>
internal static class Eventually
{
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(25);

    /// <summary>Probes until the value satisfies the condition, and fails the test at the deadline.</summary>
    public static async Task<T> GetAsync<T>(
        Func<Task<T>> probe, Func<T, bool> satisfied, string expectation, TimeSpan? deadline = null)
    {
        var limit = deadline ?? Deadline;
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            var value = await probe();
            if (satisfied(value))
            {
                return value;
            }

            if (elapsed.Elapsed > limit)
            {
                Assert.Fail($"Expected within {limit.TotalSeconds:0} s: {expectation}. Last seen: {value}");
            }

            await Task.Delay(Pause, TestContext.Current.CancellationToken);
        }
    }

    public static Task TrueAsync(Func<bool> condition, string expectation, TimeSpan? deadline = null) =>
        GetAsync(() => Task.FromResult(condition()), met => met, expectation, deadline);
}
