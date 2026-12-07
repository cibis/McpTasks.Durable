namespace McpTasks.Durable.Tests.Fakes;

/// <summary>
/// Holds a synchronous call of a fake until the test releases it. A forgotten gate gives up after a
/// bounded real time, so that no test can hang on it.
/// </summary>
internal sealed class Gate
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(60);

    private readonly TaskCompletionSource _released =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Wait()
    {
        if (!_released.Task.Wait(_limit))
        {
            throw new TimeoutException("The test never released this gate.");
        }
    }

    public void Release() => _released.TrySetResult();
}
