using System.Diagnostics;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using McpTasks.Durable.Tests.Fakes;
using McpTasks.Durable.Tests.Telemetry;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

/// <summary>The claim, signal send and signal receive spans (TEL-013, TEL-015, TEL-016, TEL-017).</summary>
public sealed class ControlPlaneSpanTests
{
    private const int _timeout = 90_000;
    private const string SecretText = "an exception message that must stay out of spans";

    private static readonly string[] _allowed =
    [
        McpTasksTelemetry.SpanAttributes.TaskId,
        McpTasksTelemetry.SpanAttributes.InstanceId,
        McpTasksTelemetry.SpanAttributes.Outcome,
    ];

    private static ClaimResult OneTask() =>
        new(true, [new ClaimedTask(Guid.NewGuid(), new byte[] { 1 }, "echo", "1")]);

    private static void AssertClean(RecordedSpan span)
    {
        Assert.All(span.Keys, key => Assert.Contains(key, _allowed));
        Assert.All(span.Tags.Values, value => Assert.DoesNotContain(SecretText, value ?? string.Empty));
        Assert.Null(span.StatusDescription);
        Assert.Equal(0, span.EventCount);
    }

    private static ControlPlaneHarness PollingPlane(TelemetryHarness telemetry, Action<DurableTasksOptions>? configure = null) =>
        new(configure, tracing: telemetry.Tracing);

    private static ControlPlaneHarness BrokerPlane(TelemetryHarness telemetry) =>
        new(null, broker: time => new InMemorySignalBroker(time), tracing: telemetry.Tracing);

    /// <summary>Starts a broker-mode instance that is never the leader and waits for its first poll.</summary>
    private static async Task<ControlPlaneHarness> StartFollowerAsync(TelemetryHarness telemetry)
    {
        var plane = BrokerPlane(telemetry);
        plane.Control.OnIsLeader = static () => false;
        plane.Control.OnReadLiveInstances = static () => new LiveInstances([], null, DateTimeOffset.UnixEpoch);
        await plane.StartActiveAsync();
        await plane.RunUntilAsync(
            () => plane.InMemoryBroker.IsSubscribed(plane.State.InstanceId) && plane.Log.Count(Calls.Poll) >= 1,
            TimeSpan.FromSeconds(10),
            "the subscription and the poll");
        await plane.AdvanceAsync(ControlPlaneHarness.Step);
        return plane;
    }

    // Claim spans

    [Fact(Timeout = _timeout)]
    [Trait("Req", "TEL-013")]
    [Trait("Req", "TEL-010")]
    public async Task Claim_WithTasksAndWithout_RecordsOneInternalRootSpanPerStatement()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        await using var plane = PollingPlane(telemetry);
        var claims = 0;
        plane.Provider.OnClaim = _ => Interlocked.Increment(ref claims) == 1 ? OneTask() : new ClaimResult(true, []);
        await plane.StartActiveAsync();

        await plane.RunUntilMoreAsync(Calls.Claim, 3);
        await plane.SettleAsync();

        var recorded = spans.Named(McpTasksTelemetry.Spans.Claim);
        Assert.Equal(plane.Log.Count(Calls.Claim), recorded.Count);
        Assert.All(recorded, span =>
        {
            Assert.Equal(ActivityKind.Internal, span.Kind);
            Assert.True(span.IsRoot);
            Assert.Equal(plane.State.InstanceId, Guid.Parse(span.Tag(McpTasksTelemetry.SpanAttributes.InstanceId)!));
            Assert.Equal(ActivityStatusCode.Unset, span.Status);
            Assert.Equal(
                [McpTasksTelemetry.SpanAttributes.InstanceId, McpTasksTelemetry.SpanAttributes.Outcome], span.Keys);
        });
        Assert.Equal("ok", recorded[0].Outcome);
        Assert.Contains(recorded, span => span.Outcome == "no_effect");
        Assert.DoesNotContain(spans.Spans, span => span.Name == "mcptasks.poll");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "TEL-013")]
    [Trait("Req", "TEL-016")]
    [Trait("Req", "TEL-017")]
    public async Task Claim_DatabaseFails_IsTheInfrastructureErrorOutcomeWithoutTheExceptionText()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        await using var plane = PollingPlane(telemetry);
        plane.Provider.OnClaim = _ => throw new FakeDbException(SecretText);
        await plane.StartActiveAsync();

        await plane.RunUntilMoreAsync(Calls.Claim, 2);
        await plane.SettleAsync();

        var recorded = spans.Named(McpTasksTelemetry.Spans.Claim);
        Assert.NotEmpty(recorded);
        Assert.All(recorded, span =>
        {
            Assert.Equal("error", span.Outcome);
            Assert.Equal(ActivityStatusCode.Error, span.Status);
            AssertClean(span);
        });
    }

    // Send spans

    [Fact(Timeout = _timeout)]
    [Trait("Req", "TEL-015")]
    [Trait("Req", "TEL-010")]
    public async Task Publisher_NotifyAndAnnounce_RecordOneProducerSpanEach()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        await using var plane = BrokerPlane(telemetry);
        var taskId = Guid.NewGuid();

        await plane.Publisher.NotifyAsync(
            Guid.NewGuid(),
            new McpTaskSignal(McpTaskSignalKind.Cancelled, taskId),
            TestContext.Current.CancellationToken);
        await plane.Publisher.AnnounceWorkAsync("echo", TestContext.Current.CancellationToken);

        var recorded = spans.Named(McpTasksTelemetry.Spans.SignalSend);
        Assert.Equal(2, recorded.Count);
        Assert.Equal(2, spans.Spans.Count);
        Assert.All(recorded, span =>
        {
            Assert.Equal(ActivityKind.Producer, span.Kind);
            Assert.Equal("ok", span.Outcome);
            Assert.Equal(ActivityStatusCode.Unset, span.Status);
            AssertClean(span);
        });
        var signal = Assert.Single(recorded, span => span.TaskId is not null);
        Assert.Equal(taskId, Guid.Parse(signal.TaskId!));
        var wakeUp = Assert.Single(recorded, span => span.TaskId is null);
        Assert.Equal([McpTasksTelemetry.SpanAttributes.Outcome], wakeUp.Keys);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "TEL-015")]
    public async Task Publisher_SendToLeader_RecordsOneProducerSpanWithTheTask()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        await using var plane = BrokerPlane(telemetry);
        var taskId = Guid.NewGuid();

        await plane.Publisher.SendToLeaderAsync(
            new McpTaskSignal(McpTaskSignalKind.TaskQueued, taskId, ToolName: "echo", ExpiresAt: DateTimeOffset.UnixEpoch),
            TestContext.Current.CancellationToken);

        var span = spans.Single(McpTasksTelemetry.Spans.SignalSend);
        Assert.Equal(ActivityKind.Producer, span.Kind);
        Assert.Equal(taskId, Guid.Parse(span.TaskId!));
        Assert.Equal("ok", span.Outcome);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "TEL-015")]
    [Trait("Req", "TEL-016")]
    [Trait("Req", "TEL-017")]
    public async Task Publisher_BrokerRefuses_IsTheInfrastructureErrorOutcomeWithoutTheExceptionText()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        await using var plane = BrokerPlane(telemetry);
        plane.InMemoryBroker.BeforeSend = (_, _, _) => throw new InvalidOperationException(SecretText);
        plane.InMemoryBroker.BeforeAnnounce = (_, _) => throw new InvalidOperationException(SecretText);

        await Assert.ThrowsAnyAsync<Exception>(() => plane.Publisher.NotifyAsync(
            Guid.NewGuid(),
            new McpTaskSignal(McpTaskSignalKind.Answered, Guid.NewGuid(), Guid.NewGuid()),
            TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<Exception>(
            () => plane.Publisher.AnnounceWorkAsync("echo", TestContext.Current.CancellationToken));

        var recorded = spans.Named(McpTasksTelemetry.Spans.SignalSend);
        Assert.Equal(2, recorded.Count);
        Assert.All(recorded, span =>
        {
            Assert.Equal("error", span.Outcome);
            Assert.Equal(ActivityStatusCode.Error, span.Status);
            AssertClean(span);
        });
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "TEL-015")]
    public async Task Publisher_WithoutBroker_SendsNothingAndRecordsNoSpan()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        await using var plane = PollingPlane(telemetry);

        await plane.Publisher.NotifyAsync(
            Guid.NewGuid(),
            new McpTaskSignal(McpTaskSignalKind.Cancelled, Guid.NewGuid()),
            TestContext.Current.CancellationToken);
        await plane.Publisher.AnnounceWorkAsync("echo", TestContext.Current.CancellationToken);

        Assert.Empty(spans.Spans);
    }

    // Receive spans

    [Fact(Timeout = _timeout)]
    [Trait("Req", "TEL-015")]
    [Trait("Req", "TEL-010")]
    public async Task Signal_Received_RecordsOneConsumerRootSpanWithInstanceAndTask()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        await using var plane = await StartFollowerAsync(telemetry);
        var taskId = Guid.NewGuid();
        plane.Registry.Add(taskId);

        await plane.InMemoryBroker.SendAsync(
            plane.State.InstanceId,
            new McpTaskSignal(McpTaskSignalKind.Cancelled, taskId),
            TestContext.Current.CancellationToken);
        await plane.WaitForAsync(() => plane.Registry.Cancelled.Contains(taskId), "the cancel");
        await plane.WaitForAsync(
            () => spans.Named(McpTasksTelemetry.Spans.SignalReceive).Count == 1, "the receive span");
        await plane.RunForAsync(TimeSpan.FromSeconds(2));

        var span = spans.Single(McpTasksTelemetry.Spans.SignalReceive);
        Assert.Equal(ActivityKind.Consumer, span.Kind);
        Assert.True(span.IsRoot);
        Assert.Equal(plane.State.InstanceId, Guid.Parse(span.Tag(McpTasksTelemetry.SpanAttributes.InstanceId)!));
        Assert.Equal(taskId, Guid.Parse(span.TaskId!));
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
        Assert.NotEqual("error", span.Outcome);
        AssertClean(span);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "TEL-015")]
    public async Task Signals_TwoReceived_RecordTwoReceiveSpans()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        await using var plane = await StartFollowerAsync(telemetry);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        plane.Registry.Add(first);
        plane.Registry.Add(second);

        foreach (var taskId in new[] { first, second })
        {
            await plane.InMemoryBroker.SendAsync(
                plane.State.InstanceId,
                new McpTaskSignal(McpTaskSignalKind.Cancelled, taskId),
                TestContext.Current.CancellationToken);
        }

        await plane.WaitForAsync(
            () => plane.Registry.Cancelled.Contains(first) && plane.Registry.Cancelled.Contains(second),
            "both cancels");
        await plane.WaitForAsync(
            () => spans.Named(McpTasksTelemetry.Spans.SignalReceive).Count == 2, "both receive spans");
        await plane.RunForAsync(TimeSpan.FromSeconds(2));

        var recorded = spans.Named(McpTasksTelemetry.Spans.SignalReceive);
        Assert.Equal(2, recorded.Count);
        Assert.Equal(
            new[] { first, second }.Order(),
            recorded.Select(span => Guid.Parse(span.TaskId!)).Order());
    }
}
