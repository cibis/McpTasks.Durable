using System.Globalization;
using System.Threading.Channels;
using McpTasks.Durable.AzureServiceBus;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.SqlServer.Tests.Database;

/// <summary>
/// Broker mode with the real Azure Service Bus broker (HST-045, HST-046), for the Azure parity run.
/// <para>
/// With <c>MCPTASKS_SERVICEBUS_NAMESPACE</c> set, every fixture or test of this project that starts
/// server instances registers <c>AddMcpTasksAzureServiceBus</c> (signed in with <c>az login</c>, one
/// shared <see cref="CachedAzureCliCredential"/>) on a queue pair of its own. One deployment (the
/// instances that share a database) holds one pair while it runs; two at the same time never share one.
/// </para>
/// <para>
/// The pairs come from <c>MCPTASKS_SERVICEBUS_QUEUE_PAIRS</c>: comma-separated numbers, <c>n</c> meaning
/// the queues <c>work-n</c> and <c>signals-n</c>. Unset or empty: the one pair <c>work</c> and
/// <c>signals</c>. A fixture that finds no free pair waits until one is returned, so with fewer pairs
/// than fixtures the fixtures run one after another. A returned pair is drained first (its work queue and
/// its <c>leader</c> session), so the next deployment receives nothing of the one before.
/// </para>
/// Without the namespace nothing is registered and nothing changes (polling mode).
/// </summary>
public static class ServiceBusQueuePairs
{
    public const string NamespaceVariable = "MCPTASKS_SERVICEBUS_NAMESPACE";

    public const string PairsVariable = "MCPTASKS_SERVICEBUS_QUEUE_PAIRS";

    private static readonly Lazy<Channel<ServiceBusQueuePair>> Free = new(CreatePool);

    /// <summary>One credential for every host and drain of the process, so a token is fetched once.</summary>
    private static readonly Lazy<CachedAzureCliCredential> Credential = new(() => new CachedAzureCliCredential());

    /// <summary>The fully qualified Service Bus namespace, or null (polling mode).</summary>
    public static string? Namespace =>
        Environment.GetEnvironmentVariable(NamespaceVariable) is { Length: > 0 } value ? value : null;

    public static bool IsReal => Namespace is not null;

    /// <summary>The pairs a value of <c>MCPTASKS_SERVICEBUS_QUEUE_PAIRS</c> names, in order, each once.</summary>
    public static IReadOnlyList<ServiceBusQueuePair> Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [new ServiceBusQueuePair("work", "signals")];
        }

        var pairs = new List<ServiceBusQueuePair>();
        foreach (var entry in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(entry, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
            {
                throw new InvalidOperationException(
                    $"{PairsVariable} must be comma-separated positive numbers (e.g. \"1,2,3\"); '{entry}' is not one.");
            }

            var pair = new ServiceBusQueuePair($"work-{number}", $"signals-{number}");
            if (!pairs.Contains(pair))
            {
                pairs.Add(pair);
            }
        }

        if (pairs.Count == 0)
        {
            throw new InvalidOperationException($"{PairsVariable} names no queue pair: '{value}'.");
        }

        return pairs;
    }

    /// <summary>Takes a free pair, waiting until one is returned. Call only with the namespace set.</summary>
    public static async Task<ServiceBusQueuePair> TakeAsync(CancellationToken cancellationToken) =>
        await Free.Value.Reader.ReadAsync(cancellationToken);

    /// <summary>
    /// Drains the pair (after the deployment's hosts stopped) and makes it free again, also when the
    /// drain fails. <paramref name="instances"/> are the instances whose signal sessions are drained too.
    /// </summary>
    public static async Task ReturnAsync(
        ServiceBusQueuePair pair, IReadOnlyList<Guid> instances, CancellationToken cancellationToken)
    {
        try
        {
            await DrainAsync(pair, instances, cancellationToken);
        }
        finally
        {
            Free.Value.Writer.TryWrite(pair);
        }
    }

    /// <summary>Registers the Service Bus broker on this pair: the instance runs in broker mode.</summary>
    public static void Register(IServiceCollection services, ServiceBusQueuePair pair)
    {
        var fullyQualifiedNamespace = Namespace
            ?? throw new InvalidOperationException($"{NamespaceVariable} is not set.");
        services.AddMcpTasksAzureServiceBus(fullyQualifiedNamespace, Credential.Value, options =>
        {
            options.WorkQueueName = pair.WorkQueueName;
            options.SignalQueueName = pair.SignalQueueName;
        });
    }

    private static Channel<ServiceBusQueuePair> CreatePool()
    {
        var channel = Channel.CreateUnbounded<ServiceBusQueuePair>();
        foreach (var pair in Parse(Environment.GetEnvironmentVariable(PairsVariable)))
        {
            channel.Writer.TryWrite(pair);
        }

        return channel;
    }

    /// <summary>
    /// Takes what is left on the pair's work queue, on the sessions of the given instances and on the
    /// <c>leader</c> session, so that no later deployment on this pair receives it.
    /// </summary>
    private static async Task DrainAsync(
        ServiceBusQueuePair pair, IReadOnlyList<Guid> instances, CancellationToken cancellationToken)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        Register(services, pair);
        await using var provider = services.BuildServiceProvider();
        var broker = provider.GetRequiredService<IMcpTaskSignalBroker>();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        while (await broker.ReceiveWorkAsync(TimeSpan.FromSeconds(2), deadline.Token) is not null)
        {
            // Taken is gone (receive-and-delete, SBR-003).
        }

        var subscriptions = new List<IAsyncDisposable>();
        try
        {
            foreach (var instance in instances)
            {
                subscriptions.Add(await broker.SubscribeAsync(instance, static (_, _) => Task.CompletedTask, deadline.Token));
            }

            subscriptions.Add(await broker.SubscribeLeaderAsync(static (_, _) => Task.CompletedTask, deadline.Token));

            // The session processors complete what they hold within this time.
            await Task.Delay(TimeSpan.FromSeconds(5), deadline.Token);
        }
        finally
        {
            foreach (var subscription in subscriptions)
            {
                await subscription.DisposeAsync();
            }
        }
    }
}
