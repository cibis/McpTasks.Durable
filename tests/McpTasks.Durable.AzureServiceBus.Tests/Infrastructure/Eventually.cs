namespace McpTasks.Durable.AzureServiceBus.Tests.Infrastructure;

internal static class Eventually
{
    /// <summary>Waits (bounded, no timing assertion) until the condition holds; a timer callback may run on a pool thread.</summary>
    public static async Task WaitAsync(Func<bool> condition, string what)
    {
        var deadline = Environment.TickCount64 + 20_000;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Not reached: " + what);
            }

            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }
}
