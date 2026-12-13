using Azure.Messaging.ServiceBus;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.AzureServiceBus.Tests;

/// <summary>
/// Signals for one instance on the session queue <c>signals</c> (SBR-004…SBR-007, HST-045). Each test
/// uses instance ids of its own, so its sessions are its own.
/// </summary>
[Trait("Category", "Azure")]
public sealed class SignalTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(nameof(McpTaskSignalKind.Cancelled))]
    [InlineData(nameof(McpTaskSignalKind.Answered))]
    [InlineData(nameof(McpTaskSignalKind.Ended))]
    [Trait("Req", "HST-045")]
    [Trait("Req", "SBR-004")]
    [Trait("Req", "SBR-005")]
    public async Task Signal_SentWhileSubscribed_ReachesTheHandlerUnchanged(string kind)
    {
        await using var harness = new BrokerHarness();
        var instance = Guid.NewGuid();
        var recorder = new SignalRecorder();
        var signal = new McpTaskSignal(
            Enum.Parse<McpTaskSignalKind>(kind),
            Guid.NewGuid(),
            kind == nameof(McpTaskSignalKind.Answered) ? Guid.NewGuid() : null);
        await using var subscription = await harness.Broker.SubscribeAsync(instance, recorder.OnSignal, Token);

        await harness.Broker.SendAsync(instance, signal, Token);

        await BrokerHarness.EventuallyAsync(() => recorder.Has(signal.TaskId), "the signal");
        Assert.Equal(signal, recorder.Signals.First(received => received.TaskId == signal.TaskId));
    }

    [Fact]
    [Trait("Req", "HST-045")]
    [Trait("Req", "SBR-005")]
    public async Task Signal_SentWhileTheInstanceWasAway_IsDeliveredWhenItSubscribes()
    {
        await using var harness = new BrokerHarness();
        var instance = Guid.NewGuid();
        var signal = new McpTaskSignal(McpTaskSignalKind.Cancelled, Guid.NewGuid());
        await harness.Broker.SendAsync(instance, signal, Token);
        var recorder = new SignalRecorder();

        await using var subscription = await harness.Broker.SubscribeAsync(instance, recorder.OnSignal, Token);

        await BrokerHarness.EventuallyAsync(() => recorder.Has(signal.TaskId), "the waiting signal");
    }

    [Fact]
    [Trait("Req", "HST-045")]
    [Trait("Req", "SBR-005")]
    public async Task Signal_WhoseHandlerFails_IsDeliveredAgain()
    {
        await using var harness = new BrokerHarness();
        var instance = Guid.NewGuid();
        var recorder = new SignalRecorder(failures: 1);
        var signal = new McpTaskSignal(McpTaskSignalKind.Answered, Guid.NewGuid(), Guid.NewGuid());
        await using var subscription = await harness.Broker.SubscribeAsync(instance, recorder.OnSignal, Token);

        await harness.Broker.SendAsync(instance, signal, Token);

        await BrokerHarness.EventuallyAsync(() => recorder.Count(signal.TaskId) >= 2, "the signal to come again");
        Assert.All(recorder.Signals, received => Assert.Equal(signal, received));
    }

    [Fact]
    [Trait("Req", "SBR-005")]
    public async Task Signal_WhoseHandlerAlwaysFails_EndsInTheDeadLetterQueue()
    {
        await using var harness = new BrokerHarness();
        var instance = Guid.NewGuid();
        var recorder = new SignalRecorder(failures: int.MaxValue);
        var signal = new McpTaskSignal(McpTaskSignalKind.Ended, Guid.NewGuid());
        await using (await harness.Broker.SubscribeAsync(instance, recorder.OnSignal, Token))
        {
            await harness.Broker.SendAsync(instance, signal, Token);
            await BrokerHarness.EventuallyAsync(() => recorder.Count(signal.TaskId) >= 10, "the max delivery count");
        }

        await using var deadLetters = harness.Client.CreateReceiver(
            BrokerHarness.SignalQueue, new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter });
        ServiceBusReceivedMessage? found = null;
        await BrokerHarness.EventuallyAsync(
            async () =>
            {
                foreach (var message in await deadLetters.ReceiveMessagesAsync(100, TimeSpan.FromSeconds(2), Token))
                {
                    if (message.SessionId == instance.ToString("D"))
                    {
                        found = message;
                        await deadLetters.CompleteMessageAsync(message, Token);
                    }
                    else
                    {
                        // Another test's dead letter: leave it.
                        await deadLetters.AbandonMessageAsync(message, cancellationToken: Token);
                    }
                }

                return found is not null;
            },
            "the dead letter");
        Assert.Equal(signal.TaskId.ToString("D"), found!.ApplicationProperties["mcptasks.taskId"]);
    }

    [Fact]
    [Trait("Req", "HST-045")]
    [Trait("Req", "SBR-005")]
    public async Task Signal_ForOneInstance_NeverReachesAnother()
    {
        await using var harness = new BrokerHarness();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var atA = new SignalRecorder();
        var atB = new SignalRecorder();
        await using var subscriptionA = await harness.Broker.SubscribeAsync(a, atA.OnSignal, Token);
        await using var subscriptionB = await harness.Broker.SubscribeAsync(b, atB.OnSignal, Token);
        var forA = new McpTaskSignal(McpTaskSignalKind.Cancelled, Guid.NewGuid());
        var forB = new McpTaskSignal(McpTaskSignalKind.Cancelled, Guid.NewGuid());

        await harness.Broker.SendAsync(a, forA, Token);
        await harness.Broker.SendAsync(b, forB, Token);

        await BrokerHarness.EventuallyAsync(() => atA.Has(forA.TaskId) && atB.Has(forB.TaskId), "both signals");
        Assert.False(atA.Has(forB.TaskId));
        Assert.False(atB.Has(forA.TaskId));
    }

    [Fact]
    [Trait("Req", "SBR-005")]
    public async Task Subscription_Disposed_StopsReceivingAndLeavesTheSignalForTheNext()
    {
        await using var harness = new BrokerHarness();
        var instance = Guid.NewGuid();
        var first = new SignalRecorder();
        var subscription = await harness.Broker.SubscribeAsync(instance, first.OnSignal, Token);
        await subscription.DisposeAsync();
        await subscription.DisposeAsync();
        var signal = new McpTaskSignal(McpTaskSignalKind.Ended, Guid.NewGuid());

        await harness.Broker.SendAsync(instance, signal, Token);
        var second = new SignalRecorder();
        await using var next = await harness.Broker.SubscribeAsync(instance, second.OnSignal, Token);

        await BrokerHarness.EventuallyAsync(() => second.Has(signal.TaskId), "the signal at the next subscription");
        Assert.False(first.Has(signal.TaskId));
    }

    [Fact]
    [Trait("Req", "SBR-005")]
    public async Task Subscription_GivenAMessageThisBrokerDidNotWrite_CompletesItWithoutCallingTheHandler()
    {
        await using var harness = new BrokerHarness();
        var instance = Guid.NewGuid();
        await using (var sender = harness.Client.CreateSender(BrokerHarness.SignalQueue))
        {
            await sender.SendMessageAsync(new ServiceBusMessage("foreign") { SessionId = instance.ToString("D") }, Token);
        }

        var signal = new McpTaskSignal(McpTaskSignalKind.Cancelled, Guid.NewGuid());
        await harness.Broker.SendAsync(instance, signal, Token);
        var recorder = new SignalRecorder();

        await using (await harness.Broker.SubscribeAsync(instance, recorder.OnSignal, Token))
        {
            await BrokerHarness.EventuallyAsync(() => recorder.Has(signal.TaskId), "the broker's signal");
        }

        Assert.Equal(1, recorder.Calls);
        Assert.Null(await harness.ReceiveRawSignalAsync(instance));
    }

    [Fact]
    [Trait("Req", "SBR-004")]
    [Trait("Req", "SBR-006")]
    [Trait("Req", "HST-045")]
    public async Task Send_WritesABodilessSessionMessageWithIdsOnlyAndTheLeaseAsTtl()
    {
        await using var harness = new BrokerHarness();
        var instance = Guid.NewGuid();
        var signal = new McpTaskSignal(McpTaskSignalKind.Answered, Guid.NewGuid(), Guid.NewGuid());

        await harness.Broker.SendAsync(instance, signal, Token);

        var message = await harness.ReceiveRawSignalAsync(instance);
        Assert.NotNull(message);
        Assert.Equal(instance.ToString("D"), message.SessionId);
        Assert.Empty(message.Body.ToArray());
        Assert.Equal("Answered", message.Subject);
        Assert.Equal("Answered", message.ApplicationProperties["mcptasks.kind"]);
        Assert.Equal(signal.TaskId.ToString("D"), message.ApplicationProperties["mcptasks.taskId"]);
        Assert.Equal(signal.RequestId!.Value.ToString("D"), message.ApplicationProperties["mcptasks.requestId"]);
        Assert.Equal(TimeSpan.FromSeconds(90), message.TimeToLive);
    }

    [Fact]
    [Trait("Req", "SBR-006")]
    public async Task Send_WithoutARequest_WritesNoRequestProperty()
    {
        await using var harness = new BrokerHarness();
        var instance = Guid.NewGuid();

        await harness.Broker.SendAsync(instance, new McpTaskSignal(McpTaskSignalKind.Cancelled, Guid.NewGuid()), Token);

        var message = await harness.ReceiveRawSignalAsync(instance);
        Assert.NotNull(message);
        Assert.Equal("Cancelled", message.Subject);
        Assert.False(message.ApplicationProperties.ContainsKey("mcptasks.requestId"));
    }

    [Fact]
    [Trait("Req", "SBR-004")]
    public async Task Send_WithAConfiguredLease_UsesItAsTtl()
    {
        await using var harness = new BrokerHarness(
            services: services => services.Configure<DurableTasksOptions>(options => options.LeaseSeconds = 30));
        var instance = Guid.NewGuid();

        await harness.Broker.SendAsync(instance, new McpTaskSignal(McpTaskSignalKind.Ended, Guid.NewGuid()), Token);

        var message = await harness.ReceiveRawSignalAsync(instance);
        Assert.NotNull(message);
        Assert.Equal(TimeSpan.FromSeconds(30), message.TimeToLive);
    }

    [Fact]
    [Trait("Req", "SBR-007")]
    [Trait("Req", "HST-045")]
    public async Task Send_ToAMissingQueue_ThrowsInvalidOperationNamingTheQueue()
    {
        var queue = $"missing-{Guid.NewGuid():N}";
        await using var harness = new BrokerHarness(options => options.SignalQueueName = queue);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Broker.SendAsync(
            Guid.NewGuid(), new McpTaskSignal(McpTaskSignalKind.Cancelled, Guid.NewGuid()), Token));

        Assert.Contains(queue, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "SBR-007")]
    [Trait("Req", "SBR-005")]
    public async Task Subscribe_ToAMissingQueue_ThrowsInvalidOperationNamingTheQueue()
    {
        var queue = $"missing-{Guid.NewGuid():N}";
        await using var harness = new BrokerHarness(options => options.SignalQueueName = queue);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Broker.SubscribeAsync(Guid.NewGuid(), (_, _) => Task.CompletedTask, Token));

        Assert.Contains(queue, failure.Message, StringComparison.Ordinal);
    }
}
