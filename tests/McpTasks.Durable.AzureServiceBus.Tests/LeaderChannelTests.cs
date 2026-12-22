using Azure.Messaging.ServiceBus;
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
    [Trait("Req", "SBR-017")]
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
        // The leader message format (SBR-017): one property with the entries, no per-signal properties.
        Assert.Equal("Signals", message.Subject);
        var property = Assert.Single(message.ApplicationProperties);
        Assert.Equal("mcptasks.signals", property.Key);
        Assert.Equal(
            $"TaskQueued|{signal.TaskId:D}||{Uri.EscapeDataString(signal.ToolName!)}|{expires:O}", property.Value);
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
        Assert.Equal("Signals", message.Subject);
        Assert.Equal($"InstanceRegistered|{instance:D}|||", message.ApplicationProperties["mcptasks.signals"]);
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

    [Fact]
    [Trait("Req", "SBR-015")]
    [Trait("Req", "SBR-017")]
    [Trait("Req", "SBR-010")]
    public async Task SendToLeader_SeveralSignalsInOneWindow_AreOneMessageWithTheSignalsInOrder()
    {
        await using var harness = new BrokerHarness();
        // The first send opens the links (it may take longer than the window): do it before the measured batch.
        await harness.Broker.SendToLeaderAsync(Registered(), Token);
        await harness.DrainLeaderAsync();
        var signals = Enumerable.Range(0, 5)
            .Select(_ => Registered())
            .ToArray();

        var sends = new List<Task>();
        foreach (var signal in signals)
        {
            sends.Add(harness.Broker.SendToLeaderAsync(signal, Token));
            await Task.Delay(TimeSpan.FromMilliseconds(20), Token);
        }

        await Task.WhenAll(sends);

        var message = await harness.ReceiveRawLeaderAsync();
        Assert.NotNull(message);
        Assert.Equal("Signals", message.Subject);
        Assert.Equal(BrokerHarness.LeaderSession, message.SessionId);
        var entries = ((string)message.ApplicationProperties["mcptasks.signals"]).Split('\n');
        Assert.Equal(signals.Select(signal => signal.TaskId.ToString("D")), entries.Select(entry => entry.Split('|')[1]));
        Assert.Null(await harness.ReceiveRawLeaderAsync());
    }

    [Fact]
    [Trait("Req", "SBR-015")]
    public async Task SendToLeader_SingleSignal_CompletesOnlyWhenItsWindowEndedAndTheMessageWasAccepted()
    {
        await using var harness = new BrokerHarness();
        await harness.Broker.SendToLeaderAsync(Registered(), Token);
        await harness.DrainLeaderAsync();
        var signal = Registered();
        var clock = System.Diagnostics.Stopwatch.StartNew();

        await harness.Broker.SendToLeaderAsync(signal, Token);

        // The window is 500 ms (a little less is allowed for clock granularity); the signal is in the queue on return.
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(400), $"completed after {clock.Elapsed}");
        var message = await harness.ReceiveRawLeaderAsync();
        Assert.NotNull(message);
        Assert.Contains(signal.TaskId.ToString("D"), (string)message.ApplicationProperties["mcptasks.signals"], StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "SBR-015")]
    [Trait("Req", "SBR-017")]
    [Trait("Req", "SBR-011")]
    public async Task LeaderSubscriber_GetsSignalsOfOneMessageOneAfterTheOtherInOrder()
    {
        await using var harness = new BrokerHarness();
        await harness.DrainLeaderAsync();
        var leader = new SignalRecorder();
        await using var subscription = await harness.Broker.SubscribeLeaderAsync(leader.OnSignal, Token);
        var signals = new[]
        {
            new McpTaskSignal(
                McpTaskSignalKind.TaskQueued, Guid.NewGuid(), ToolName: "tool|with|pipes\nand newline", ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(5)),
            Registered(),
            Registered(),
            Registered(),
        };

        var sends = new List<Task>();
        foreach (var signal in signals)
        {
            sends.Add(harness.Broker.SendToLeaderAsync(signal, Token));
            await Task.Delay(TimeSpan.FromMilliseconds(20), Token);
        }

        await Task.WhenAll(sends);

        await BrokerHarness.EventuallyAsync(() => leader.Signals.Count >= signals.Length, "the signals of the message", TakeOverSeconds);
        Assert.Equal(signals, leader.Signals.ToArray());
    }

    [Fact]
    [Trait("Req", "SBR-017")]
    [Trait("Req", "SBR-015")]
    public async Task LeaderSignals_MoreThanAHundredAtOnce_AreAllReceivedExactlyOnce()
    {
        await using var harness = new BrokerHarness();
        await harness.DrainLeaderAsync();
        var leader = new SignalRecorder();
        await using var subscription = await harness.Broker.SubscribeLeaderAsync(leader.OnSignal, Token);
        var signals = Enumerable.Range(0, 130).Select(_ => Registered()).ToArray();

        await Task.WhenAll(signals.Select(signal => harness.Broker.SendToLeaderAsync(signal, Token)));

        await BrokerHarness.EventuallyAsync(() => leader.Signals.Count >= signals.Length, "all signals", TakeOverSeconds);
        await Task.Delay(TimeSpan.FromSeconds(3), Token);
        Assert.Equal(signals.Length, leader.Signals.Count);
        Assert.Equal(signals.Select(signal => signal.TaskId).Order(), leader.Signals.Select(signal => signal.TaskId).Order());
    }

    [Fact]
    [Trait("Req", "SBR-017")]
    [Trait("Req", "SBR-011")]
    public async Task LeaderSubscriber_GetsAMessageInTheOldSingleSignalFormat()
    {
        await using var harness = new BrokerHarness();
        await harness.DrainLeaderAsync();
        var leader = new SignalRecorder();
        await using var subscription = await harness.Broker.SubscribeLeaderAsync(leader.OnSignal, Token);
        var expires = new DateTimeOffset(2031, 2, 3, 4, 5, 6, 789, TimeSpan.FromHours(-3));
        var signal = new McpTaskSignal(McpTaskSignalKind.TaskQueued, Guid.NewGuid(), null, BrokerHarness.NewTool(), expires);

        await using (var sender = harness.Client.CreateSender(BrokerHarness.SignalQueue))
        {
            await sender.SendMessageAsync(
                new ServiceBusMessage
                {
                    SessionId = BrokerHarness.LeaderSession,
                    Subject = "TaskQueued",
                    TimeToLive = TimeSpan.FromMinutes(10),
                    ApplicationProperties =
                    {
                        ["mcptasks.kind"] = "TaskQueued",
                        ["mcptasks.taskId"] = signal.TaskId.ToString("D"),
                        ["mcptasks.toolName"] = signal.ToolName!,
                        ["mcptasks.expiresAt"] = expires.ToString("O"),
                    },
                },
                Token);
        }

        await BrokerHarness.EventuallyAsync(() => leader.Has(signal.TaskId), "the old-format signal", TakeOverSeconds);
        Assert.Equal(signal, leader.Signals.First(received => received.TaskId == signal.TaskId));
    }

    [Fact]
    [Trait("Req", "SBR-017")]
    [Trait("Req", "SBR-011")]
    public async Task LeaderSubscriber_GivenAMalformedMessage_CompletesItWithoutCallingTheHandlerAndGoesOn()
    {
        await using var harness = new BrokerHarness();
        await harness.DrainLeaderAsync();
        var leader = new SignalRecorder();
        var good = Registered();
        await using var subscription = await harness.Broker.SubscribeLeaderAsync(leader.OnSignal, Token);

        await using (var sender = harness.Client.CreateSender(BrokerHarness.SignalQueue))
        {
            // One entry parses, the other does not: malformed as a whole, so the good entry is not delivered either.
            var goodEntry = $"InstanceRegistered|{Guid.NewGuid():D}|||";
            await sender.SendMessageAsync(
                new ServiceBusMessage
                {
                    SessionId = BrokerHarness.LeaderSession,
                    Subject = "Signals",
                    TimeToLive = TimeSpan.FromMinutes(10),
                    ApplicationProperties = { ["mcptasks.signals"] = goodEntry + "\nTaskQueued|not-a-guid|||" },
                },
                Token);
        }

        await harness.Broker.SendToLeaderAsync(good, Token);

        await BrokerHarness.EventuallyAsync(() => leader.Has(good.TaskId), "the signal after the malformed message", TakeOverSeconds);
        // Nothing of the malformed message was handled (the subscriber holds the session: no raw look at the queue).
        Assert.Single(leader.Signals);
    }

    [Fact]
    [Trait("Req", "SBR-011")]
    [Trait("Req", "SBR-017")]
    public async Task LeaderMessage_WhoseHandlerFailsOnTheFirstSignal_IsDeliveredAgainWithAllItsSignals()
    {
        await using var harness = new BrokerHarness();
        await harness.DrainLeaderAsync();
        var leader = new SignalRecorder(failures: 1);
        await using var subscription = await harness.Broker.SubscribeLeaderAsync(leader.OnSignal, Token);
        var first = Registered();
        var second = Registered();

        var sends = new List<Task> { harness.Broker.SendToLeaderAsync(first, Token) };
        await Task.Delay(TimeSpan.FromMilliseconds(20), Token);
        sends.Add(harness.Broker.SendToLeaderAsync(second, Token));
        await Task.WhenAll(sends);

        // The failing call abandons the message; it comes again and both signals are handled (handlers are idempotent).
        await BrokerHarness.EventuallyAsync(
            () => leader.Count(first.TaskId) >= 2 && leader.Has(second.TaskId), "the message to come again", TakeOverSeconds);
    }

    private static McpTaskSignal Registered() => new(McpTaskSignalKind.InstanceRegistered, Guid.NewGuid());
}
