using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.AzureServiceBus.Tests;

/// <summary>
/// The leader channel: the session <c>leader</c> of the signal queue (SBR-006, SBR-010, SBR-011, HST-049,
/// HST-050). It is one for the whole namespace, so these tests run alone and drain it first; nothing else
/// may subscribe to the leader channel of the namespace while they run (a running server would). Bounds
/// are generous: a subscriber retries the lock every 5 s, and a lock that is not released expires after 30 s.
/// </summary>
[Trait("Category", "Azure")]
[Collection(nameof(LeaderChannelGroup))]
public sealed class LeaderChannelTests
{
    private const int TakeOverSeconds = 90;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SBR-010")]
    [Trait("Req", "SBR-006")]
    [Trait("Req", "HST-049")]
    public async Task SendToLeader_WritesABodilessLeaderSessionMessageWithIdsToolAndTime()
    {
        await using var harness = new BrokerHarness();
        await harness.DrainLeaderAsync();
        var expires = new DateTimeOffset(2030, 1, 2, 3, 4, 5, 678, TimeSpan.FromHours(2));
        var signal = new McpTaskSignal(
            McpTaskSignalKind.TaskQueued, Guid.NewGuid(), ToolName: BrokerHarness.NewTool(), ExpiresAt: expires);

        await harness.Broker.SendToLeaderAsync(signal, Token);

        var message = await harness.ReceiveRawLeaderAsync();
        Assert.NotNull(message);
        Assert.Equal(BrokerHarness.LeaderSession, message.SessionId);
        Assert.Equal(TimeSpan.FromMinutes(10), message.TimeToLive);
        Assert.Empty(message.Body.ToArray());
        Assert.Equal("TaskQueued", message.Subject);
        Assert.Equal("TaskQueued", message.ApplicationProperties["mcptasks.kind"]);
        Assert.Equal(signal.TaskId.ToString("D"), message.ApplicationProperties["mcptasks.taskId"]);
        Assert.Equal(signal.ToolName, message.ApplicationProperties["mcptasks.toolName"]);
        Assert.Equal(expires.ToString("O"), message.ApplicationProperties["mcptasks.expiresAt"]);
        Assert.False(message.ApplicationProperties.ContainsKey("mcptasks.requestId"));
    }

    [Fact]
    [Trait("Req", "SBR-006")]
    [Trait("Req", "HST-049")]
    public async Task SendToLeader_InstanceRegistered_CarriesTheInstanceAsTaskIdAndNoToolOrTime()
    {
        await using var harness = new BrokerHarness();
        await harness.DrainLeaderAsync();
        var instance = Guid.NewGuid();

        await harness.Broker.SendToLeaderAsync(new McpTaskSignal(McpTaskSignalKind.InstanceRegistered, instance), Token);

        var message = await harness.ReceiveRawLeaderAsync();
        Assert.NotNull(message);
        Assert.Equal("InstanceRegistered", message.Subject);
        Assert.Equal(instance.ToString("D"), message.ApplicationProperties["mcptasks.taskId"]);
        Assert.False(message.ApplicationProperties.ContainsKey("mcptasks.toolName"));
        Assert.False(message.ApplicationProperties.ContainsKey("mcptasks.expiresAt"));
    }

    [Fact]
    [Trait("Req", "HST-049")]
    [Trait("Req", "SBR-010")]
    [Trait("Req", "SBR-011")]
    public async Task LeaderSignals_SentWhileNoLeaderSubscribed_AreKeptAndReachTheNextLeaderUnchanged()
    {
        await using var harness = new BrokerHarness();
        await harness.DrainLeaderAsync();
        var queued = new McpTaskSignal(
            McpTaskSignalKind.TaskQueued, Guid.NewGuid(), ToolName: BrokerHarness.NewTool(),
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(5));
        var registered = new McpTaskSignal(McpTaskSignalKind.InstanceRegistered, Guid.NewGuid());
        await harness.Broker.SendToLeaderAsync(queued, Token);
        await harness.Broker.SendToLeaderAsync(registered, Token);
        var leader = new SignalRecorder();

        await using var subscription = await harness.Broker.SubscribeLeaderAsync(leader.OnSignal, Token);

        await BrokerHarness.EventuallyAsync(
            () => leader.Has(queued.TaskId) && leader.Has(registered.TaskId), "the kept leader signals", TakeOverSeconds);
        Assert.Equal(queued, leader.Signals.First(signal => signal.TaskId == queued.TaskId));
        Assert.Equal(registered, leader.Signals.First(signal => signal.TaskId == registered.TaskId));
    }

    [Fact]
    [Trait("Req", "HST-050")]
    [Trait("Req", "SBR-011")]
    public async Task LeaderChannel_WithTwoSubscribers_OnlyOneReceivesUntilItDisposes()
    {
        await using var harness = new BrokerHarness();
        await harness.DrainLeaderAsync();
        var first = new SignalRecorder();
        var second = new SignalRecorder();
        var firstSubscription = await harness.Broker.SubscribeLeaderAsync(first.OnSignal, Token);
        var probe = Registered();
        await harness.Broker.SendToLeaderAsync(probe, Token);
        await BrokerHarness.EventuallyAsync(() => first.Has(probe.TaskId), "the first subscriber to hold the channel", TakeOverSeconds);

        await using var secondSubscription = await harness.Broker.SubscribeLeaderAsync(second.OnSignal, Token);
        var whileHeld = Registered();
        await harness.Broker.SendToLeaderAsync(whileHeld, Token);
        await BrokerHarness.EventuallyAsync(() => first.Has(whileHeld.TaskId), "the holder to receive", TakeOverSeconds);
        Assert.Empty(second.Signals);

        await firstSubscription.DisposeAsync();
        await firstSubscription.DisposeAsync();
        var afterRelease = Registered();
        await harness.Broker.SendToLeaderAsync(afterRelease, Token);

        await BrokerHarness.EventuallyAsync(() => second.Has(afterRelease.TaskId), "the second subscriber to take over", TakeOverSeconds);
        Assert.False(first.Has(afterRelease.TaskId));
        Assert.False(second.Has(whileHeld.TaskId));
    }

    [Fact]
    [Trait("Req", "HST-050")]
    [Trait("Req", "SBR-011")]
    public async Task LeaderSignal_WhoseHandlerFails_IsDeliveredAgain()
    {
        await using var harness = new BrokerHarness();
        await harness.DrainLeaderAsync();
        var leader = new SignalRecorder(failures: 1);
        await using var subscription = await harness.Broker.SubscribeLeaderAsync(leader.OnSignal, Token);
        var signal = Registered();

        await harness.Broker.SendToLeaderAsync(signal, Token);

        await BrokerHarness.EventuallyAsync(() => leader.Count(signal.TaskId) >= 2, "the leader signal to come again", TakeOverSeconds);
    }

    [Fact]
    [Trait("Req", "HST-050")]
    [Trait("Req", "SBR-011")]
    public async Task LeaderSignal_HandedToASubscriberThatDisposesBeforeHandlingIt_ReachesTheNext()
    {
        await using var harness = new BrokerHarness();
        await harness.DrainLeaderAsync();
        var signal = Registered();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscription = await harness.Broker.SubscribeLeaderAsync(
            async (received, cancellationToken) =>
            {
                if (received.TaskId == signal.TaskId)
                {
                    started.TrySetResult();
                    // Never finishes: ends only when disposing cancels the token.
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
            },
            Token);
        await harness.Broker.SendToLeaderAsync(signal, Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(TakeOverSeconds), Token);

        await subscription.DisposeAsync();
        var next = new SignalRecorder();
        await using var nextSubscription = await harness.Broker.SubscribeLeaderAsync(next.OnSignal, Token);

        await BrokerHarness.EventuallyAsync(() => next.Has(signal.TaskId), "the unhandled signal at the next subscriber", TakeOverSeconds);
    }

    [Fact]
    [Trait("Req", "SBR-010")]
    [Trait("Req", "SBR-011")]
    [Trait("Req", "SBR-007")]
    public async Task LeaderChannel_OnAMissingQueue_ThrowsInvalidOperationNamingTheQueue()
    {
        var queue = $"missing-{Guid.NewGuid():N}";
        await using var harness = new BrokerHarness(options => options.SignalQueueName = queue);

        var send = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Broker.SendToLeaderAsync(Registered(), Token));
        var subscribe = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Broker.SubscribeLeaderAsync((_, _) => Task.CompletedTask, Token));

        Assert.Contains(queue, send.Message, StringComparison.Ordinal);
        Assert.Contains(queue, subscribe.Message, StringComparison.Ordinal);
    }

    private static McpTaskSignal Registered() => new(McpTaskSignalKind.InstanceRegistered, Guid.NewGuid());
}
