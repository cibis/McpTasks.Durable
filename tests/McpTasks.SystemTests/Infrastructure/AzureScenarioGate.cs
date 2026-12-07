namespace McpTasks.SystemTests.Infrastructure;

/// <summary>
/// The Azure scenarios share ONE container app and one database, so only one scenario may hold a deployment at a
/// time. One process-wide semaphore: taken when a deployment is created, released when it is disposed, so that
/// <c>dotnet test</c> without flags never runs two Azure scenario classes in parallel.
/// </summary>
public static class AzureScenarioGate
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>Waits for the gate; dispose the result to release it (once).</summary>
    public static async Task<IDisposable> EnterAsync(CancellationToken cancellationToken) =>
        await EnterAsync(Gate, cancellationToken);

    internal static async Task<IDisposable> EnterAsync(SemaphoreSlim gate, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release();
            }
        }
    }
}
