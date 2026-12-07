using System.Diagnostics;

namespace McpTasks.SystemTests.Infrastructure;

/// <summary>Bounded waiting for a state of the running system.</summary>
public static class Wait
{
    public static async Task UntilAsync(
        Func<Task<bool>> condition,
        TimeSpan limit,
        string what,
        CancellationToken cancellationToken,
        TimeSpan? every = null)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            if (watch.Elapsed > limit)
            {
                throw new TimeoutException($"Not reached within {limit}: {what}");
            }

            await Task.Delay(every ?? TimeSpan.FromSeconds(1), cancellationToken);
        }
    }
}
