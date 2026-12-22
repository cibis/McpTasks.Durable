using System.Diagnostics;
using System.Text.Json.Nodes;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using McpTasks.Durable.Tests.Fakes;
using McpTasks.Durable.Tests.Telemetry;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.Tests.Protocol;

/// <summary>The spans Protocol records through the tracing helpers (PRO-077, TEL-013, TEL-016, TEL-017).</summary>
public sealed class RequestSpanTests
{
    private const string SecretText = "a payload, a subject or an exception message";

    private static readonly string[] _allowed =
    [
        McpTasksTelemetry.SpanAttributes.TaskId,
        McpTasksTelemetry.SpanAttributes.ToolName,
        McpTasksTelemetry.SpanAttributes.Reason,
        McpTasksTelemetry.SpanAttributes.Outcome,
    ];

    private sealed class Setup : IAsyncDisposable
    {
        private readonly TelemetryHarness _telemetry = new();

        public Setup(bool withPublisher = false)
        {
            Spans = new SpanRecorder(_telemetry.Tracing.ActivitySource);
            FakeSignalPublisher? publisher = null;
            Harness = new ProtocolHarness(services: services =>
            {
                services.AddSingleton(_telemetry.Tracing);
                if (withPublisher)
                {
                    services.AddSingleton<ISignalPublisher>(_ => publisher!);
                }
            });
            if (withPublisher)
            {
                publisher = new FakeSignalPublisher(Harness.Log);
                Publisher = publisher;
            }
        }

        public ProtocolHarness Harness { get; }

        public SpanRecorder Spans { get; }

        public FakeSignalPublisher? Publisher { get; }

        public async Task<RecordedSpan> SpanAsync(string name)
        {
            await ProtocolHarness.UntilAsync(() => Spans.Named(name).Count > 0, $"the {name} span");
            return Spans.Single(name);
        }

        public async ValueTask DisposeAsync()
        {
            await Harness.DisposeAsync();
            Spans.Dispose();
            _telemetry.Dispose();
        }
    }

    private static void AssertClean(RecordedSpan span)
    {
        Assert.All(span.Keys, key => Assert.Contains(key, _allowed));
        Assert.All(span.Tags.Values, value =>
        {
            Assert.DoesNotContain(FakeOwnerResolver.Default.Issuer, value ?? string.Empty);
            Assert.DoesNotContain(FakeOwnerResolver.Default.Subject, value ?? string.Empty);
            Assert.DoesNotContain(SecretText, value ?? string.Empty);
        });
        Assert.Null(span.StatusDescription);
        Assert.Equal(0, span.EventCount);
    }

    [Fact]
    [Trait("Req", "PRO-077")]
    [Trait("Req", "TEL-013")]
    public async Task Call_Admitted_RecordsOneServerSpanWithToolTaskAndOutcomeOk()
    {
        await using var setup = new Setup();
        var harness = setup.Harness;

        var reply = await harness.CallToolAsync(arguments: new JsonObject { ["text"] = SecretText });
        _ = reply.Success;
        var span = await setup.SpanAsync(McpTasksTelemetry.Spans.Call);

        Assert.Single(setup.Spans.Spans);
        Assert.Equal(ActivityKind.Server, span.Kind);
        Assert.Equal(ProtocolHarness.ToolName, span.Tag(McpTasksTelemetry.SpanAttributes.ToolName));
        Assert.Equal(harness.Enqueued[0].TaskId, Guid.Parse(span.TaskId!));
        Assert.Equal("ok", span.Outcome);
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
        Assert.Equal(
            [McpTasksTelemetry.SpanAttributes.Outcome, McpTasksTelemetry.SpanAttributes.TaskId, McpTasksTelemetry.SpanAttributes.ToolName],
            span.Keys);
        AssertClean(span);
    }

    [Fact]
    [Trait("Req", "PRO-077")]
    [Trait("Req", "TEL-016")]
    public async Task Call_RefusedByAdmission_EndsRejectedWithTheReasonAndNoErrorStatus()
    {
        await using var setup = new Setup();
        setup.Harness.Statements.OnCountQueued = (_, _) => 100;

        _ = (await setup.Harness.CallToolAsync()).Failure;
        var span = await setup.SpanAsync(McpTasksTelemetry.Spans.Call);

        Assert.Single(setup.Spans.Spans);
        Assert.Equal(("rejected", "owner_queue_full"), (span.Outcome, span.Tag(McpTasksTelemetry.SpanAttributes.Reason)));
        Assert.Null(span.TaskId);
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
        AssertClean(span);
    }

    [Fact]
    [Trait("Req", "PRO-077")]
    [Trait("Req", "TEL-016")]
    [Trait("Req", "TEL-017")]
    public async Task Call_FencedInstance_EndsRejectedFenced()
    {
        await using var setup = new Setup();
        setup.Harness.State.Fence();

        _ = (await setup.Harness.CallToolAsync()).Failure;
        var span = await setup.SpanAsync(McpTasksTelemetry.Spans.Call);

        Assert.Equal(("rejected", "fenced"), (span.Outcome, span.Tag(McpTasksTelemetry.SpanAttributes.Reason)));
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
    }

    [Fact]
    [Trait("Req", "PRO-077")]
    [Trait("Req", "TEL-016")]
    [Trait("Req", "TEL-017")]
    public async Task Call_EnqueueFails_IsTheInfrastructureErrorOutcomeWithoutTheExceptionText()
    {
        await using var setup = new Setup();
        setup.Harness.Provider.OnEnqueue = _ => throw new FakeDbException(SecretText);

        _ = (await setup.Harness.CallToolAsync()).Failure;
        var span = await setup.SpanAsync(McpTasksTelemetry.Spans.Call);

        Assert.Equal("error", span.Outcome);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        AssertClean(span);
    }

    [Fact]
    [Trait("Req", "PRO-077")]
    [Trait("Req", "TEL-013")]
    public async Task Get_ExistingTask_RecordsOneServerSpanWithTaskAndOutcomeOk()
    {
        await using var setup = new Setup();
        var taskId = Guid.NewGuid();
        Snapshots.Put(setup.Harness, taskId, ActiveTaskStatus.Working);

        _ = (await setup.Harness.GetAsync(taskId)).Success;
        var span = await setup.SpanAsync(McpTasksTelemetry.Spans.Get);

        Assert.Single(setup.Spans.Spans);
        Assert.Equal(ActivityKind.Server, span.Kind);
        Assert.Equal(taskId, Guid.Parse(span.TaskId!));
        Assert.Equal("ok", span.Outcome);
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
        AssertClean(span);
    }

    [Fact]
    [Trait("Req", "PRO-077")]
    [Trait("Req", "TEL-016")]
    public async Task Get_MissingTask_EndsNotFoundWithNoErrorStatus()
    {
        await using var setup = new Setup();

        _ = (await setup.Harness.GetAsync(Guid.NewGuid())).Failure;
        var span = await setup.SpanAsync(McpTasksTelemetry.Spans.Get);

        Assert.Equal("not_found", span.Outcome);
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
    }

    [Fact]
    [Trait("Req", "PRO-077")]
    [Trait("Req", "TEL-016")]
    public async Task Get_TaskOfAnotherOwner_EndsNotFound()
    {
        await using var setup = new Setup();
        var taskId = Guid.NewGuid();
        setup.Harness.Reader.Put(
            taskId,
            "another issuer",
            "another subject",
            new ActiveTaskSnapshot(new ActiveTaskRow(
                taskId, "another issuer", "another subject", ActiveTaskStatus.Working, Guid.NewGuid(),
                ProtocolHarness.ToolName, "1", new byte[] { 1 }, null, Snapshots.Created, Snapshots.Created,
                Snapshots.Created, Snapshots.Created + Snapshots.Ttl)));

        _ = (await setup.Harness.GetAsync(taskId)).Failure;
        var span = await setup.SpanAsync(McpTasksTelemetry.Spans.Get);

        Assert.Equal("not_found", span.Outcome);
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
    }

    [Fact]
    [Trait("Req", "PRO-077")]
    [Trait("Req", "TEL-013")]
    public async Task Cancel_ActiveTask_RecordsOneServerSpanWithOutcomeOk()
    {
        await using var setup = new Setup();
        var taskId = Guid.NewGuid();
        Snapshots.Put(setup.Harness, taskId, ActiveTaskStatus.Working);

        _ = (await setup.Harness.CancelAsync(taskId.ToString("N"))).Success;
        var span = await setup.SpanAsync(McpTasksTelemetry.Spans.Cancel);

        Assert.Single(setup.Spans.Spans);
        Assert.Equal(ActivityKind.Server, span.Kind);
        Assert.Equal(taskId, Guid.Parse(span.TaskId!));
        Assert.Equal("ok", span.Outcome);
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
        AssertClean(span);
    }

    [Fact]
    [Trait("Req", "PRO-077")]
    [Trait("Req", "TEL-016")]
    public async Task Cancel_TaskAlreadyFinished_EndsNoEffectWithNoErrorStatus()
    {
        await using var setup = new Setup();
        var taskId = Guid.NewGuid();
        Snapshots.PutFinished(setup.Harness, taskId, TaskTerminalStatus.Completed, result: """{"content":[]}""");
        setup.Harness.Provider.OnMove = (_, _) => Task.FromResult(MoveOutcome.AlreadyEnded);

        _ = (await setup.Harness.CancelAsync(taskId.ToString("N"))).Success;
        var span = await setup.SpanAsync(McpTasksTelemetry.Spans.Cancel);

        Assert.Equal("no_effect", span.Outcome);
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
    }

    [Fact]
    [Trait("Req", "PRO-077")]
    [Trait("Req", "TEL-016")]
    public async Task Cancel_MissingTask_EndsNotFound()
    {
        await using var setup = new Setup();

        _ = (await setup.Harness.CancelAsync(Guid.NewGuid().ToString("N"))).Failure;
        var span = await setup.SpanAsync(McpTasksTelemetry.Spans.Cancel);

        Assert.Equal("not_found", span.Outcome);
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
    }

    [Fact]
    [Trait("Req", "PRO-077")]
    [Trait("Req", "TEL-016")]
    [Trait("Req", "TEL-017")]
    public async Task Cancel_SignalFailsBecauseTheBrokerDoes_IsTheInfrastructureErrorOutcome()
    {
        await using var setup = new Setup(withPublisher: true);
        var taskId = Guid.NewGuid();
        // Running on another instance, so a signal has to be sent.
        Snapshots.Put(setup.Harness, taskId, ActiveTaskStatus.Working);
        setup.Publisher!.OnNotify = (_, _, _) => throw new InvalidOperationException(SecretText);

        var reply = await setup.Harness.CancelAsync(taskId.ToString("N"));
        var span = await setup.SpanAsync(McpTasksTelemetry.Spans.Cancel);

        Assert.Equal("signal_failed", reply.Data!["reason"]!.GetValue<string>());
        Assert.Equal("error", span.Outcome);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        AssertClean(span);
    }

    [Fact]
    [Trait("Req", "PRO-077")]
    [Trait("Req", "TEL-013")]
    public async Task Update_AnswerWritten_RecordsOneServerSpanWithOutcomeOk()
    {
        await using var setup = new Setup();
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        Snapshots.PutWaiting(setup.Harness, taskId, requestId);

        _ = (await setup.Harness.UpdateAsync(
            taskId.ToString("N"),
            new JsonObject
            {
                [requestId.ToString("N")] = new JsonObject
                {
                    ["action"] = "accept",
                    ["content"] = new JsonObject { ["name"] = SecretText },
                },
            })).Success;
        var span = await setup.SpanAsync(McpTasksTelemetry.Spans.Update);

        Assert.Single(setup.Spans.Spans);
        Assert.Equal(ActivityKind.Server, span.Kind);
        Assert.Equal(taskId, Guid.Parse(span.TaskId!));
        Assert.Equal("ok", span.Outcome);
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
        AssertClean(span);
    }

    [Fact]
    [Trait("Req", "PRO-077")]
    [Trait("Req", "TEL-016")]
    public async Task Update_NothingChanges_EndsNoEffectWithNoErrorStatus()
    {
        await using var setup = new Setup();
        var taskId = Guid.NewGuid();
        Snapshots.PutFinished(setup.Harness, taskId, TaskTerminalStatus.Cancelled);
        setup.Harness.Provider.OnWriteAnswer = _ => AnswerWriteOutcome.TaskNotActive;

        _ = (await setup.Harness.UpdateAsync(
            taskId.ToString("N"),
            new JsonObject { [Guid.NewGuid().ToString("N")] = new JsonObject { ["action"] = "decline" } })).Success;
        var span = await setup.SpanAsync(McpTasksTelemetry.Spans.Update);

        Assert.Equal("no_effect", span.Outcome);
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
    }

    [Fact]
    [Trait("Req", "PRO-077")]
    [Trait("Req", "TEL-016")]
    public async Task Update_MissingTask_EndsNotFound()
    {
        await using var setup = new Setup();

        _ = (await setup.Harness.UpdateAsync(
            Guid.NewGuid().ToString("N"),
            new JsonObject { [Guid.NewGuid().ToString("N")] = new JsonObject { ["action"] = "decline" } })).Failure;
        var span = await setup.SpanAsync(McpTasksTelemetry.Spans.Update);

        Assert.Equal("not_found", span.Outcome);
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
    }

    [Fact]
    [Trait("Req", "PRO-077")]
    [Trait("Req", "TEL-015")]
    public async Task Cancel_SignalSent_ProtocolRecordsNoSendSpanItself()
    {
        await using var setup = new Setup(withPublisher: true);
        var taskId = Guid.NewGuid();
        Snapshots.Put(setup.Harness, taskId, ActiveTaskStatus.Working);

        _ = (await setup.Harness.CancelAsync(taskId.ToString("N"))).Success;
        await setup.SpanAsync(McpTasksTelemetry.Spans.Cancel);

        // The fake publisher stands for the real one, which records mcptasks.signal.send (TEL-015).
        Assert.Single(setup.Publisher!.Notified);
        Assert.Empty(setup.Spans.Named(McpTasksTelemetry.Spans.SignalSend));
        Assert.Single(setup.Spans.Spans);
    }
}
