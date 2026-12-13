using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.SqlServer.Tests.Database;

/// <summary>
/// A class fixture for test classes that start whole hosts one at a time: with
/// <c>MCPTASKS_SERVICEBUS_NAMESPACE</c> set, the class's hosts run in broker mode on one queue pair
/// (<see cref="ServiceBusQueuePairs"/>), held from the first host to the end of the class. The pair is
/// taken on first use, inside a test, so after <see cref="ExternalClassGate"/>: a class never waits for
/// a pair while it holds the gate another class waits for. Without the namespace it does nothing.
/// </summary>
public sealed class ServiceBusQueuePairLease : IAsyncDisposable
{
    private readonly SemaphoreSlim _taking = new(1, 1);

    private ServiceBusQueuePair? _pair;

    /// <summary>Registers the Service Bus broker on the class's pair, or nothing without the namespace.</summary>
    public async Task RegisterAsync(IServiceCollection services, CancellationToken cancellationToken)
    {
        if (!ServiceBusQueuePairs.IsReal)
        {
            return;
        }

        await _taking.WaitAsync(cancellationToken);
        try
        {
            _pair ??= await ServiceBusQueuePairs.TakeAsync(cancellationToken);
        }
        finally
        {
            _taking.Release();
        }

        ServiceBusQueuePairs.Register(services, _pair);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_pair is { } pair)
            {
                _pair = null;
                await ServiceBusQueuePairs.ReturnAsync(pair, [], CancellationToken.None);
            }
        }
        finally
        {
            _taking.Dispose();
        }
    }
}
