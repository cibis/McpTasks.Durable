using System.Diagnostics;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using McpTasks.Durable.Tests.Fakes;
using McpTasks.Durable.Tests.Telemetry;

namespace McpTasks.Durable.Tests.Execution;

/// <summary>The spans of a run: <c>mcptasks.execute</c> and its child <c>mcptasks.move</c> (TEL-014).</summary>
public sealed class ExecutionSpanTests
{
    private const string SecretText = "connection string with a password and a subject";

    private static readonly string[] _allowed =
    [
        McpTasksTelemetry.SpanAttributes.TaskId,
        McpTasksTelemetry.SpanAttributes.ToolName,
        McpTasksTelemetry.SpanAttributes.Status,
        McpTasksTelemetry.SpanAttributes.Reason,
        McpTasksTelemetry.SpanAttributes.InstanceId,
        McpTasksTelemetry.SpanAttributes.Outcome,
    ];

    private static void AssertNoSecrets(IEnumerable<RecordedSpan> spans)
    {
        Assert.All(spans, span =>
        {
            Assert.All(span.Keys, key => Assert.Contains(key, _allowed));
            Assert.All(span.Tags.Values, value => Assert.DoesNotContain(SecretText, value ?? string.Empty));
            Assert.DoesNotContain(SecretText, span.StatusDescription ?? string.Empty);
            Assert.Equal(0, span.EventCount);
        });
    }

    [Fact]
    [Trait("Req", "TEL-014")]
    [Trait("Req", "TEL-010")]
    public async Task Run_Completed_RecordsOneExecuteSpanWithTheTerminalDataAndTheMoveAsItsChild()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        await using var harness = new ExecutionHarness(tracing: telemetry.Tracing);

        var run = await harness.StartRunningAsync();
        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);
        await harness.WaitForAsync(() => spans.Named(McpTasksTelemetry.Spans.Execute).Count == 1, "the execute span");

        var execute = spans.Single(McpTasksTelemetry.Spans.Execute);
        var move = spans.Single(McpTasksTelemetry.Spans.Move);
        Assert.Equal(2, spans.Spans.Count);
        Assert.Equal(ActivityKind.Internal, execute.Kind);
        Assert.True(execute.IsRoot);
        Assert.Equal(harness.State.InstanceId, Guid.Parse(execute.Tag(McpTasksTelemetry.SpanAttributes.InstanceId)!));
        Assert.Equal(run.Task.TaskId, Guid.Parse(execute.TaskId!));
        Assert.Equal("tool", execute.Tag(McpTasksTelemetry.SpanAttributes.ToolName));
        Assert.Equal(
            ("completed", "completed", "ok"),
            (execute.Tag(McpTasksTelemetry.SpanAttributes.Status),
                execute.Tag(McpTasksTelemetry.SpanAttributes.Reason),
                execute.Outcome));
        Assert.Equal(ActivityStatusCode.Unset, execute.Status);
        Assert.Equal(ActivityKind.Internal, move.Kind);
        Assert.Equal(execute.Id, move.ParentId);
        Assert.Equal(execute.TraceId, move.TraceId);
        Assert.Equal(run.Task.TaskId, Guid.Parse(move.TaskId!));
        Assert.Equal(harness.State.InstanceId, Guid.Parse(move.Tag(McpTasksTelemetry.SpanAttributes.InstanceId)!));
        Assert.Equal("ok", move.Outcome);
        Assert.Equal(ActivityStatusCode.Unset, move.Status);
        AssertNoSecrets(spans.Spans);
    }

    [Fact]
    [Trait("Req", "TEL-014")]
    public async Task Run_StartedUnderAnAmbientActivity_IsStillANewRoot()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource, "McpTasks.Tests.Ambient");
        using var ambientSource = new ActivitySource("McpTasks.Tests.Ambient");
        await using var harness = new ExecutionHarness(tracing: telemetry.Tracing);
        ClaimedTask task;
        using (var ambient = ambientSource.StartActivity("ambient"))
        {
            Assert.NotNull(ambient);
            task = harness.Start();
        }

        var run = await harness.RunOfAsync(task.TaskId);
        run.Return("done"u8.ToArray());
        await harness.EndedAsync(task.TaskId);
        await harness.WaitForAsync(() => spans.Named(McpTasksTelemetry.Spans.Execute).Count == 1, "the execute span");

        Assert.True(spans.Single(McpTasksTelemetry.Spans.Execute).IsRoot);
    }

    [Theory]
    [Trait("Req", "TEL-014")]
    [Trait("Req", "TEL-016")]
    [InlineData("tool throws")]
    [InlineData("json-rpc error")]
    [InlineData("result with isError")]
    public async Task Run_ToolFailsOrReportsAnError_IsATaskResultAndNeverAnErrorSpan(string how)
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        await using var harness = new ExecutionHarness(tracing: telemetry.Tracing);

        var run = await harness.StartRunningAsync();
        switch (how)
        {
            case "tool throws":
                run.Throw(new InvalidOperationException(SecretText));
                break;
            case "json-rpc error":
                run.Return(new ToolOutcome("""{"code":-1}"""u8.ToArray(), Failed: true));
                break;
            default:
                run.Return("""{"isError":true}"""u8.ToArray());
                break;
        }

        await harness.EndedAsync(run.Task.TaskId);
        await harness.WaitForAsync(() => spans.Named(McpTasksTelemetry.Spans.Execute).Count == 1, "the execute span");

        Assert.All(spans.Spans, span =>
        {
            Assert.Equal(ActivityStatusCode.Unset, span.Status);
            Assert.NotEqual("error", span.Outcome);
        });
        var execute = spans.Single(McpTasksTelemetry.Spans.Execute);
        Assert.Equal(
            how == "result with isError" ? "completed" : "failed",
            execute.Tag(McpTasksTelemetry.SpanAttributes.Status));
        Assert.Equal(
            how == "result with isError" ? "completed" : "tool_error",
            execute.Tag(McpTasksTelemetry.SpanAttributes.Reason));
        AssertNoSecrets(spans.Spans);
    }

    [Fact]
    [Trait("Req", "TEL-014")]
    [Trait("Req", "TEL-016")]
    public async Task Move_FindsTheTaskAlreadyEnded_IsNoEffectNotAnError()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        await using var harness = new ExecutionHarness(tracing: telemetry.Tracing);
        harness.Provider.OnMove = static (_, _) => Task.FromResult(MoveOutcome.AlreadyEnded);

        var run = await harness.StartRunningAsync();
        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);
        await harness.WaitForAsync(() => spans.Named(McpTasksTelemetry.Spans.Execute).Count == 1, "the execute span");

        var move = spans.Single(McpTasksTelemetry.Spans.Move);
        Assert.Equal("no_effect", move.Outcome);
        Assert.Equal(ActivityStatusCode.Unset, move.Status);
        Assert.Equal(ActivityStatusCode.Unset, spans.Single(McpTasksTelemetry.Spans.Execute).Status);
    }

    [Fact]
    [Trait("Req", "TEL-014")]
    [Trait("Req", "TEL-016")]
    [Trait("Req", "TEL-017")]
    public async Task Move_FailsAgainstTheDatabase_IsAnErrorSpanWithoutTheExceptionText()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        await using var harness = new ExecutionHarness(tracing: telemetry.Tracing);
        // Not retried: one attempt, one move span.
        harness.Provider.OnMove = static (_, _) =>
            Task.FromException<MoveOutcome>(new NotSupportedException(SecretText));

        var run = await harness.StartRunningAsync();
        run.Return("done"u8.ToArray());
        await harness.EndedAsync(run.Task.TaskId);
        await harness.WaitForAsync(() => spans.Named(McpTasksTelemetry.Spans.Execute).Count == 1, "the execute span");

        var failed = spans.Named(McpTasksTelemetry.Spans.Move);
        Assert.NotEmpty(failed);
        Assert.All(failed, move =>
        {
            Assert.Equal("error", move.Outcome);
            Assert.Equal(ActivityStatusCode.Error, move.Status);
            Assert.Null(move.StatusDescription);
        });
        AssertNoSecrets(spans.Spans);
    }

    [Fact]
    [Trait("Req", "EXE-041")]
    [Trait("Req", "TEL-014")]
    public async Task Requeue_OfATaskNeverStartedHere_RecordsNoSpan()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        await using var harness = new ExecutionHarness(tracing: telemetry.Tracing);

        Assert.True(harness.Executor.TryFailAbandoned(StorageIds.NewTaskId(), harness.State.InstanceId));
        await harness.WaitForAsync(() => harness.Statements.Requeues.Count == 1, "the requeue");
        await harness.RunForAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(spans.Spans);
    }

    [Fact]
    [Trait("Req", "TEL-014")]
    [Trait("Req", "TEL-016")]
    public async Task Run_DrainDeadline_RecordsTheMoveWithNoErrorStatus()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        await using var harness = new ExecutionHarness(tracing: telemetry.Tracing);
        var run = await harness.StartRunningAsync();
        var token = run.Token;

        var drain = harness.DrainAsync(TestContext.Current.CancellationToken);
        await harness.WaitForAsync(() => token.IsCancellationRequested, "the cancellation");
        run.Throw(new OperationCanceledException(token));
        await drain.WaitAsync(ExecutionHarness.RealLimit, TestContext.Current.CancellationToken);
        await harness.EndedAsync(run.Task.TaskId);

        Assert.Single(spans.Named(McpTasksTelemetry.Spans.Execute));
        var move = Assert.Single(spans.Named(McpTasksTelemetry.Spans.Move));
        Assert.Equal("ok", move.Outcome);
        Assert.All(spans.Spans, span => Assert.Equal(ActivityStatusCode.Unset, span.Status));
    }
}
