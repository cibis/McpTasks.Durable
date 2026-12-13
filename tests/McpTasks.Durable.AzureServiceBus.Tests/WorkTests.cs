using System.Diagnostics;
using Azure.Messaging.ServiceBus;
using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.AzureServiceBus.Tests;

/// <summary>
/// Work wake-ups on the queue <c>work</c> (SBR-002, SBR-003, SBR-006, SBR-007, HST-045). The classes of
/// <see cref="WorkQueueGroup"/> run one test at a time, since they drain the shared queue.
/// </summary>
[Trait("Category", "Azure")]
[Collection(nameof(WorkQueueGroup))]
public sealed class WorkTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SBR-002")]
    [Trait("Req", "SBR-006")]
    public async Task Announce_SendsOneBodilessMessageWithTheToolAsSubjectAndATenMinuteTtl()
    {
        await using var harness = new BrokerHarness();
        var tool = BrokerHarness.NewTool();

        await harness.Broker.AnnounceWorkAsync(new McpTaskWork(tool), Token);

        var message = await harness.ReceiveRawWorkAsync(tool);
        Assert.NotNull(message);
        Assert.Null(message.SessionId);
        Assert.Empty(message.Body.ToArray());
        Assert.Equal(TimeSpan.FromMinutes(10), message.TimeToLive);
    }

    [Fact]
    [Trait("Req", "SBR-002")]
    public async Task Announce_OfAnEmptyToolName_ThrowsArgumentException()
    {
        await using var harness = new BrokerHarness();

        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => harness.Broker.AnnounceWorkAsync(new McpTaskWork(string.Empty), Token));
    }

    [Fact]
    [Trait("Req", "SBR-003")]
    [Trait("Req", "HST-045")]
    public async Task ReceiveWork_AfterAnAnnounce_GivesTheWakeUpForTheTool()
    {
        await using var harness = new BrokerHarness();
        var tool = BrokerHarness.NewTool();

        await harness.Broker.AnnounceWorkAsync(new McpTaskWork(tool), Token);

        Assert.Equal(new McpTaskWork(tool), await harness.ReceiveWorkForAsync(tool));
    }

    [Fact]
    [Trait("Req", "SBR-003")]
    public async Task ReceiveWork_TakesTheWakeUpAway()
    {
        await using var harness = new BrokerHarness();
        var tool = BrokerHarness.NewTool();
        await harness.Broker.AnnounceWorkAsync(new McpTaskWork(tool), Token);
        Assert.NotNull(await harness.ReceiveWorkForAsync(tool));

        await using var receiver = harness.Client.CreateReceiver(BrokerHarness.WorkQueue);
        var left = await receiver.PeekMessagesAsync(250, cancellationToken: Token);

        Assert.DoesNotContain(left, message => message.Subject == tool);
    }

    [Fact]
    [Trait("Req", "SBR-003")]
    [Trait("Req", "HST-045")]
    public async Task ReceiveWork_OnAnEmptyQueue_ReturnsNullAfterTheWait()
    {
        await using var harness = new BrokerHarness();
        await harness.DrainWorkAsync();
        var clock = Stopwatch.StartNew();

        var work = await harness.Broker.ReceiveWorkAsync(TimeSpan.FromSeconds(2), Token);

        Assert.Null(work);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"took {clock.Elapsed}");
    }

    [Fact]
    [Trait("Req", "SBR-003")]
    public async Task ReceiveWork_OfAMessageWithoutToolName_ReturnsNullAndTakesIt()
    {
        await using var harness = new BrokerHarness();
        await harness.DrainWorkAsync();
        await using (var sender = harness.Client.CreateSender(BrokerHarness.WorkQueue))
        {
            await sender.SendMessageAsync(new ServiceBusMessage(), Token);
        }

        Assert.Null(await harness.Broker.ReceiveWorkAsync(TimeSpan.FromSeconds(10), Token));

        await using var receiver = harness.Client.CreateReceiver(BrokerHarness.WorkQueue);
        Assert.Empty(await receiver.PeekMessagesAsync(10, cancellationToken: Token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1000)]
    [Trait("Req", "SBR-003")]
    public async Task ReceiveWork_WithAWaitThatIsNotPositive_ThrowsArgumentOutOfRange(int milliseconds)
    {
        await using var harness = new BrokerHarness();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => harness.Broker.ReceiveWorkAsync(TimeSpan.FromMilliseconds(milliseconds), Token));
    }

    [Fact]
    [Trait("Req", "SBR-007")]
    public async Task Work_OnAMissingQueue_ThrowsInvalidOperationNamingTheQueue()
    {
        var queue = $"missing-{Guid.NewGuid():N}";
        await using var harness = new BrokerHarness(options => options.WorkQueueName = queue);

        var announce = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Broker.AnnounceWorkAsync(new McpTaskWork(BrokerHarness.NewTool()), Token));
        var receive = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Broker.ReceiveWorkAsync(TimeSpan.FromSeconds(1), Token));

        Assert.Contains(queue, announce.Message, StringComparison.Ordinal);
        Assert.Contains(queue, receive.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "SBR-007")]
    [Trait("Req", "SBR-005")]
    public async Task Subscribe_OnAQueueWithoutSessions_ThrowsInvalidOperationNamingTheQueue()
    {
        // The work queue has sessions off (SBR-008): used here as the signal queue.
        await using var harness = new BrokerHarness(options =>
        {
            options.SignalQueueName = BrokerHarness.WorkQueue;
            options.WorkQueueName = $"missing-{Guid.NewGuid():N}";
        });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Broker.SubscribeAsync(Guid.NewGuid(), (_, _) => Task.CompletedTask, Token));

        Assert.Contains(BrokerHarness.WorkQueue, failure.Message, StringComparison.Ordinal);
    }
}
