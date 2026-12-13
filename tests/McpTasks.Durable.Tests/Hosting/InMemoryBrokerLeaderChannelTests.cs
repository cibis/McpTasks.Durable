using System.Collections.Concurrent;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Hosting;

/// <summary>
/// The test broker's leader channel behaves as the broker contract says (HST-049, HST-050), so that
/// tests built on it rely on the contract and nothing more.
/// </summary>
public sealed class InMemoryBrokerLeaderChannelTests
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(10);

    private static McpTaskSignal Queued(string tool = "work") =>
        new(McpTaskSignalKind.TaskQueued, Guid.NewGuid(), ToolName: tool, ExpiresAt: DateTimeOffset.UnixEpoch);

    private static async Task UntilAsync(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < _limit, "Timed out.");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    [Trait("Req", "HST-049")]
    public async Task LeaderChannel_SignalSentWhileNoLeaderIsSubscribed_IsKeptForTheNextOne()
    {
        var broker = new InMemorySignalBroker();
        var signal = Queued();
        await broker.SendToLeaderAsync(signal, TestContext.Current.CancellationToken);
        var received = new ConcurrentQueue<McpTaskSignal>();

        await using var leader = await broker.SubscribeLeaderAsync(
            (s, _) => { received.Enqueue(s); return Task.CompletedTask; }, TestContext.Current.CancellationToken);

        await UntilAsync(() => received.Count == 1);
        Assert.Equal(signal, Assert.Single(received));
    }

    [Fact]
    [Trait("Req", "HST-050")]
    public async Task LeaderChannel_SecondSubscriber_ReceivesNothingUntilTheFirstDisposes()
    {
        var broker = new InMemorySignalBroker();
        var first = new ConcurrentQueue<McpTaskSignal>();
        var second = new ConcurrentQueue<McpTaskSignal>();
        var holder = await broker.SubscribeLeaderAsync(
            (s, _) => { first.Enqueue(s); return Task.CompletedTask; }, TestContext.Current.CancellationToken);
        await using var waiting = await broker.SubscribeLeaderAsync(
            (s, _) => { second.Enqueue(s); return Task.CompletedTask; }, TestContext.Current.CancellationToken);

        await broker.SendToLeaderAsync(Queued(), TestContext.Current.CancellationToken);
        await UntilAsync(() => first.Count == 1);
        await holder.DisposeAsync();
        await broker.SendToLeaderAsync(Queued(), TestContext.Current.CancellationToken);

        await UntilAsync(() => second.Count == 1);
        Assert.Single(first);
    }

    [Fact]
    [Trait("Req", "HST-050")]
    public async Task LeaderChannel_SignalNotHandledWhenTheHolderDisposes_IsDeliveredToTheNext()
    {
        var broker = new InMemorySignalBroker();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = await broker.SubscribeLeaderAsync(
            async (_, cancellationToken) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            },
            TestContext.Current.CancellationToken);
        var next = new ConcurrentQueue<McpTaskSignal>();
        await using var waiting = await broker.SubscribeLeaderAsync(
            (s, _) => { next.Enqueue(s); return Task.CompletedTask; }, TestContext.Current.CancellationToken);
        var signal = Queued();

        await broker.SendToLeaderAsync(signal, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(_limit, TestContext.Current.CancellationToken);
        await holder.DisposeAsync();

        await UntilAsync(() => next.Count == 1);
        Assert.Equal(signal, Assert.Single(next));
    }

    [Fact]
    [Trait("Req", "HST-049")]
    public async Task LeaderChannel_Outage_SendAndSubscribeThrow()
    {
        var broker = new InMemorySignalBroker { Outage = true };

        await Assert.ThrowsAsync<BrokerOutageException>(
            () => broker.SendToLeaderAsync(Queued(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<BrokerOutageException>(
            () => broker.SubscribeLeaderAsync((_, _) => Task.CompletedTask, TestContext.Current.CancellationToken));
    }
}
