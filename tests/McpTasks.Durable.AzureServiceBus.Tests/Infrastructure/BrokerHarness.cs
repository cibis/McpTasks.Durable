using System.Collections.Concurrent;
using System.Diagnostics;
using Azure.Messaging.ServiceBus;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.AzureServiceBus.Tests.Infrastructure;

/// <summary>
/// A broker registered as a host would register it, plus the tests' own Service Bus client to look at
/// the queues. The queues are shared by every test of a run: signal tests use instance ids of their own
/// (one session each); work tests run one at a time (<see cref="WorkQueueGroup"/>) and drain the queue.
/// </summary>
internal sealed class BrokerHarness : IAsyncDisposable
{
    public const string WorkQueue = "work";
    public const string SignalQueue = "signals";

    /// <summary>The leader channel's session on the signal queue (SBR-010).</summary>
    public const string LeaderSession = "leader";

    private readonly ServiceProvider _services;

    public BrokerHarness(Action<AzureServiceBusBrokerOptions>? configure = null, Action<IServiceCollection>? services = null)
    {
        var fullyQualifiedNamespace = ServiceBusEnvironment.RequireNamespace();
        var collection = new ServiceCollection();
        collection.AddLogging();
        services?.Invoke(collection);
        collection.AddMcpTasksAzureServiceBus(
            fullyQualifiedNamespace, ServiceBusEnvironment.Credential, configure ?? (_ => { }));
        _services = collection.BuildServiceProvider();
        Client = new ServiceBusClient(fullyQualifiedNamespace, ServiceBusEnvironment.Credential);
    }

    public IMcpTaskSignalBroker Broker => _services.GetRequiredService<IMcpTaskSignalBroker>();

    /// <summary>The tests' own client.</summary>
    public ServiceBusClient Client { get; }

    public static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A tool name no other test uses.</summary>
    public static string NewTool() => $"tool-{Guid.NewGuid():N}";

    /// <summary>Waits, with a deadline, until the condition holds.</summary>
    public static async Task EventuallyAsync(Func<bool> condition, string what, int seconds = 60)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(seconds))
            {
                Assert.Fail($"Timed out waiting for {what}.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), Token);
        }
    }

    /// <summary>Waits, with a deadline, until the asynchronous condition holds.</summary>
    public static async Task EventuallyAsync(Func<Task<bool>> condition, string what, int seconds = 60)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(seconds))
            {
                Assert.Fail($"Timed out waiting for {what}.");
            }
        }
    }

    /// <summary>Removes every message from the work queue.</summary>
    public async Task DrainWorkAsync()
    {
        await using var receiver = Client.CreateReceiver(
            WorkQueue, new ServiceBusReceiverOptions { ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete });
        while ((await receiver.ReceiveMessagesAsync(100, TimeSpan.FromSeconds(2), Token)).Count > 0)
        {
        }
    }

    /// <summary>Takes work-queue messages with the tests' client until one has this subject; null when none came.</summary>
    public async Task<ServiceBusReceivedMessage?> ReceiveRawWorkAsync(string subject)
    {
        await using var receiver = Client.CreateReceiver(
            WorkQueue, new ServiceBusReceiverOptions { ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete });
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            foreach (var message in await receiver.ReceiveMessagesAsync(100, TimeSpan.FromSeconds(2), Token))
            {
                if (message.Subject == subject)
                {
                    return message;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Takes the work-queue messages with this subject with the tests' client until <paramref name="expected"/> came
    /// and one more round (about 5 s) brought no further one, or until the deadline; returns what came.
    /// </summary>
    public Task<List<ServiceBusReceivedMessage>> CollectRawWorkAsync(string subject, int expected, int seconds = 45) =>
        CollectRawWorkAsync([subject], expected, seconds);

    /// <summary>As above for several subjects together (what is taken from the queue and does not match is lost).</summary>
    public async Task<List<ServiceBusReceivedMessage>> CollectRawWorkAsync(IReadOnlyCollection<string> subjects, int expected, int seconds = 45)
    {
        var found = new List<ServiceBusReceivedMessage>();
        await using var receiver = Client.CreateReceiver(
            WorkQueue, new ServiceBusReceiverOptions { ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete });
        var clock = Stopwatch.StartNew();
        var quietRounds = 0;
        while (clock.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            var before = found.Count;
            foreach (var message in await receiver.ReceiveMessagesAsync(100, TimeSpan.FromSeconds(2), Token))
            {
                if (message.Subject is { } subject && subjects.Contains(subject))
                {
                    found.Add(message);
                }
            }

            quietRounds = found.Count == before ? quietRounds + 1 : 0;
            if (found.Count >= expected && quietRounds >= 2)
            {
                break;
            }
        }

        return found;
    }

    /// <summary>Takes wake-ups through the broker until one names this tool; null when none came.</summary>
    public async Task<McpTaskWork?> ReceiveWorkForAsync(string tool)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (await Broker.ReceiveWorkAsync(TimeSpan.FromSeconds(2), Token) is { } work && work.ToolName == tool)
            {
                return work;
            }
        }

        return null;
    }

    /// <summary>The next message of the instance's session, taken with the tests' client; null when none came.</summary>
    public async Task<ServiceBusReceivedMessage?> ReceiveRawSignalAsync(Guid instanceId)
    {
        await using var session = await Client.AcceptSessionAsync(
            SignalQueue, instanceId.ToString("D"), cancellationToken: Token);
        var message = await session.ReceiveMessageAsync(TimeSpan.FromSeconds(10), Token);
        if (message is not null)
        {
            await session.CompleteMessageAsync(message, Token);
        }

        return message;
    }

    /// <summary>
    /// Removes every message from the leader session. Waits for the session lock, which a subscriber of
    /// an earlier test may hold until its lock expires (lock duration 30 s).
    /// </summary>
    public async Task DrainLeaderAsync()
    {
        ServiceBusSessionReceiver? session = null;
        await EventuallyAsync(
            async () =>
            {
                try
                {
                    session = await Client.AcceptSessionAsync(
                        SignalQueue,
                        LeaderSession,
                        new ServiceBusSessionReceiverOptions { ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete },
                        Token);
                    return true;
                }
                catch (ServiceBusException exception) when (
                    exception.Reason is ServiceBusFailureReason.SessionCannotBeLocked or ServiceBusFailureReason.ServiceTimeout)
                {
                    return false;
                }
            },
            "the leader session lock",
            seconds: 90);
        await using (session!)
        {
            while ((await session!.ReceiveMessagesAsync(100, TimeSpan.FromSeconds(2), Token)).Count > 0)
            {
            }
        }
    }

    /// <summary>The next message of the leader session, taken with the tests' client; null when none came.</summary>
    public async Task<ServiceBusReceivedMessage?> ReceiveRawLeaderAsync()
    {
        await using var session = await Client.AcceptSessionAsync(SignalQueue, LeaderSession, cancellationToken: Token);
        var message = await session.ReceiveMessageAsync(TimeSpan.FromSeconds(10), Token);
        if (message is not null)
        {
            await session.CompleteMessageAsync(message, Token);
        }

        return message;
    }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        await _services.DisposeAsync();
    }
}

/// <summary>Records the signals a subscription receives.</summary>
internal sealed class SignalRecorder
{
    private readonly ConcurrentQueue<McpTaskSignal> _signals = new();
    private int _failuresLeft;

    /// <summary>The handler fails this many times before it accepts signals.</summary>
    public SignalRecorder(int failures = 0) => _failuresLeft = failures;

    public IReadOnlyCollection<McpTaskSignal> Signals => _signals;

    public int Calls => _calls;

    private int _calls;

    public Task OnSignal(McpTaskSignal signal, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        _signals.Enqueue(signal);
        if (Interlocked.Decrement(ref _failuresLeft) >= 0)
        {
            throw new InvalidOperationException("The handler fails on purpose.");
        }

        return Task.CompletedTask;
    }

    public bool Has(Guid taskId) => _signals.Any(signal => signal.TaskId == taskId);

    public int Count(Guid taskId) => _signals.Count(signal => signal.TaskId == taskId);
}

/// <summary>The work-queue tests run one at a time: they drain the queue they share.</summary>
[CollectionDefinition(nameof(WorkQueueGroup))]
public sealed class WorkQueueGroup;

/// <summary>
/// The leader-channel tests run alone: the leader session is one for the whole namespace, and they drain it.
/// </summary>
[CollectionDefinition(nameof(LeaderChannelGroup), DisableParallelization = true)]
public sealed class LeaderChannelGroup;
