using System.Diagnostics;
using McpTasks.Durable.Telemetry.Contracts;

namespace McpTasks.Durable.Tests.Telemetry;

/// <summary>The span helpers on their own: names, kinds, attributes, status, the no-listener cost (TEL-010, TEL-013…017).</summary>
public sealed class SpanHelperTests
{
    private const string Ambient = "McpTasks.Tests.Ambient";
    private const string TaskId = "0123456789abcdef0123456789abcdef";
    private const string InstanceId = "fedcba9876543210fedcba9876543210";

    private static class Keys
    {
        public const string Task = McpTasksTelemetry.SpanAttributes.TaskId;
        public const string Tool = McpTasksTelemetry.SpanAttributes.ToolName;
        public const string Status = McpTasksTelemetry.SpanAttributes.Status;
        public const string Reason = McpTasksTelemetry.SpanAttributes.Reason;
        public const string Instance = McpTasksTelemetry.SpanAttributes.InstanceId;
        public const string Outcome = McpTasksTelemetry.SpanAttributes.Outcome;
    }

    [Fact]
    [Trait("Req", "TEL-001")]
    [Trait("Req", "TEL-010")]
    public void Names_AreTheDocumentedOnes()
    {
        Assert.Equal("McpTasks", McpTasksTelemetry.ActivitySourceName);
        Assert.Equal(
            [
                "mcptasks.call",
                "mcptasks.get",
                "mcptasks.update",
                "mcptasks.cancel",
                "mcptasks.claim",
                "mcptasks.execute",
                "mcptasks.move",
                "mcptasks.signal.send",
                "mcptasks.signal.receive",
            ],
            [
                McpTasksTelemetry.Spans.Call,
                McpTasksTelemetry.Spans.Get,
                McpTasksTelemetry.Spans.Update,
                McpTasksTelemetry.Spans.Cancel,
                McpTasksTelemetry.Spans.Claim,
                McpTasksTelemetry.Spans.Execute,
                McpTasksTelemetry.Spans.Move,
                McpTasksTelemetry.Spans.SignalSend,
                McpTasksTelemetry.Spans.SignalReceive,
            ]);
        Assert.Equal(
            ["mcptasks.task.id", "mcptasks.tool.name", "mcptasks.task.status", "mcptasks.task.reason", "mcptasks.instance.id", "mcptasks.outcome"],
            [Keys.Task, Keys.Tool, Keys.Status, Keys.Reason, Keys.Instance, Keys.Outcome]);
    }

    [Fact]
    [Trait("Req", "TEL-013")]
    public void Call_Accepted_IsAServerSpanChildOfTheAmbientActivityWithToolTaskAndOutcome()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource, Ambient);
        using var ambientSource = new ActivitySource(Ambient);
        string? ambientId;
        using (var ambient = ambientSource.StartActivity("ambient"))
        {
            ambientId = ambient?.Id;
            using var call = telemetry.Tracing.StartCall("echo");
            Assert.NotNull(call);
            telemetry.Tracing.SetTaskId(call, TaskId);
            telemetry.Tracing.SetOutcome(call, McpTasksTelemetry.Outcomes.Ok);
        }

        var span = spans.Single(McpTasksTelemetry.Spans.Call);
        Assert.NotNull(ambientId);
        Assert.Equal(ActivityKind.Server, span.Kind);
        Assert.Equal(ambientId, span.ParentId);
        Assert.Equal([Keys.Outcome, Keys.Task, Keys.Tool], span.Keys);
        Assert.Equal(("echo", TaskId, "ok"), (span.Tag(Keys.Tool), span.TaskId, span.Outcome));
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
    }

    [Fact]
    [Trait("Req", "TEL-013")]
    [Trait("Req", "TEL-016")]
    public void Call_Rejected_CarriesTheReasonAndNoErrorStatus()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        using (var call = telemetry.Tracing.StartCall("echo"))
        {
            telemetry.Tracing.SetOutcome(
                call, McpTasksTelemetry.Outcomes.Rejected, McpTasksTelemetry.RejectionReasons.QueueFull);
        }

        var span = spans.Single(McpTasksTelemetry.Spans.Call);
        Assert.Equal([Keys.Outcome, Keys.Reason, Keys.Tool], span.Keys);
        Assert.Equal(("rejected", "queue_full"), (span.Outcome, span.Tag(Keys.Reason)));
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
    }

    [Theory]
    [Trait("Req", "TEL-013")]
    [InlineData("get")]
    [InlineData("update")]
    [InlineData("cancel")]
    public void TaskRequests_AreServerSpansWithTaskAndOutcome(string which)
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        var tracing = telemetry.Tracing;
        using (var span = which switch
        {
            "get" => tracing.StartGet(TaskId),
            "update" => tracing.StartUpdate(TaskId),
            _ => tracing.StartCancel(TaskId),
        })
        {
            tracing.SetOutcome(span, McpTasksTelemetry.Outcomes.NotFound);
        }

        var recorded = Assert.Single(spans.Spans);
        Assert.Equal($"mcptasks.{which}", recorded.Name);
        Assert.Equal(ActivityKind.Server, recorded.Kind);
        Assert.Equal([Keys.Outcome, Keys.Task], recorded.Keys);
        Assert.Equal((TaskId, "not_found"), (recorded.TaskId, recorded.Outcome));
        Assert.Equal(ActivityStatusCode.Unset, recorded.Status);
    }

    [Fact]
    [Trait("Req", "TEL-013")]
    [Trait("Req", "TEL-010")]
    public void Claim_IsAnInternalNewRootEvenUnderAnAmbientActivity()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource, Ambient);
        using var ambientSource = new ActivitySource(Ambient);
        using (var ambient = ambientSource.StartActivity("ambient"))
        {
            Assert.NotNull(ambient);
            using var claim = telemetry.Tracing.StartClaim(InstanceId);
            telemetry.Tracing.SetOutcome(claim, McpTasksTelemetry.Outcomes.NoEffect);
        }

        var span = spans.Single(McpTasksTelemetry.Spans.Claim);
        Assert.Equal(ActivityKind.Internal, span.Kind);
        Assert.True(span.IsRoot, $"Parent: {span.ParentId}; trace {span.TraceId}");
        Assert.Null(span.ParentId);
        Assert.Equal([Keys.Instance, Keys.Outcome], span.Keys);
        Assert.Equal((InstanceId, "no_effect"), (span.Tag(Keys.Instance), span.Outcome));
    }

    [Fact]
    [Trait("Req", "TEL-014")]
    public void Execution_IsAnInternalNewRootWithTerminalStatusReasonAndOutcomeOk()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource, Ambient);
        using var ambientSource = new ActivitySource(Ambient);
        using (var ambient = ambientSource.StartActivity("ambient"))
        {
            Assert.NotNull(ambient);
            using var execution = telemetry.Tracing.StartExecution(TaskId, "echo", InstanceId);
            telemetry.Tracing.SetTerminal(execution, "failed", "tool_error");
        }

        var span = spans.Single(McpTasksTelemetry.Spans.Execute);
        Assert.Equal(ActivityKind.Internal, span.Kind);
        Assert.True(span.IsRoot, $"Parent: {span.ParentId}; trace {span.TraceId}");
        Assert.Equal(
            new[] { Keys.Instance, Keys.Outcome, Keys.Reason, Keys.Status, Keys.Task, Keys.Tool }.Order(StringComparer.Ordinal),
            span.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(
            (TaskId, "echo", InstanceId, "failed", "tool_error", "ok"),
            (span.TaskId, span.Tag(Keys.Tool), span.Tag(Keys.Instance), span.Tag(Keys.Status), span.Tag(Keys.Reason), span.Outcome));
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
    }

    [Fact]
    [Trait("Req", "TEL-014")]
    public void FinalMove_StartedInsideTheExecution_IsItsInternalChild()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        var tracing = telemetry.Tracing;
        using (var execution = tracing.StartExecution(TaskId, "echo", InstanceId))
        {
            using var move = tracing.StartFinalMove(TaskId, InstanceId);
            tracing.SetOutcome(move, McpTasksTelemetry.Outcomes.Ok);
        }

        var execute = spans.Single(McpTasksTelemetry.Spans.Execute);
        var recorded = spans.Single(McpTasksTelemetry.Spans.Move);
        Assert.Equal(ActivityKind.Internal, recorded.Kind);
        Assert.Equal(execute.Id, recorded.ParentId);
        Assert.Equal(execute.TraceId, recorded.TraceId);
        Assert.Equal([Keys.Instance, Keys.Outcome, Keys.Task], recorded.Keys);
        Assert.Equal((TaskId, InstanceId, "ok"), (recorded.TaskId, recorded.Tag(Keys.Instance), recorded.Outcome));
    }

    [Theory]
    [Trait("Req", "TEL-014")]
    [Trait("Req", "TEL-016")]
    [InlineData("ok")]
    [InlineData("no_effect")]
    public void FinalMove_OkOrNoEffect_HasNoErrorStatus(string outcome)
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        using (var move = telemetry.Tracing.StartFinalMove(TaskId, InstanceId))
        {
            telemetry.Tracing.SetOutcome(move, outcome);
        }

        var span = spans.Single(McpTasksTelemetry.Spans.Move);
        Assert.Equal(outcome, span.Outcome);
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
    }

    [Fact]
    [Trait("Req", "TEL-015")]
    public void SignalSend_IsAProducerSpanWithTaskAndOutcome()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        using (var send = telemetry.Tracing.StartSignalSend(TaskId))
        {
            telemetry.Tracing.SetOutcome(send, McpTasksTelemetry.Outcomes.Ok);
        }

        var span = spans.Single(McpTasksTelemetry.Spans.SignalSend);
        Assert.Equal(ActivityKind.Producer, span.Kind);
        Assert.Equal([Keys.Outcome, Keys.Task], span.Keys);
        Assert.Equal((TaskId, "ok"), (span.TaskId, span.Outcome));
    }

    [Fact]
    [Trait("Req", "TEL-015")]
    public void SignalSend_WakeUpNamingNoTask_HasNoTaskAttribute()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        using (var send = telemetry.Tracing.StartSignalSend(null))
        {
            telemetry.Tracing.SetOutcome(send, McpTasksTelemetry.Outcomes.Ok);
        }

        var span = spans.Single(McpTasksTelemetry.Spans.SignalSend);
        Assert.Equal([Keys.Outcome], span.Keys);
    }

    [Fact]
    [Trait("Req", "TEL-015")]
    [Trait("Req", "TEL-010")]
    public void SignalReceive_IsAConsumerNewRootWhoseTaskIsSetOnceKnown()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource, Ambient);
        using var ambientSource = new ActivitySource(Ambient);
        using (var ambient = ambientSource.StartActivity("ambient"))
        {
            Assert.NotNull(ambient);
            using var receive = telemetry.Tracing.StartSignalReceive(InstanceId);
            telemetry.Tracing.SetTaskId(receive, TaskId);
            telemetry.Tracing.SetOutcome(receive, McpTasksTelemetry.Outcomes.Ok);
        }

        var span = spans.Single(McpTasksTelemetry.Spans.SignalReceive);
        Assert.Equal(ActivityKind.Consumer, span.Kind);
        Assert.True(span.IsRoot, $"Parent: {span.ParentId}; trace {span.TraceId}");
        Assert.Equal([Keys.Instance, Keys.Outcome, Keys.Task], span.Keys);
        Assert.Equal((InstanceId, TaskId, "ok"), (span.Tag(Keys.Instance), span.TaskId, span.Outcome));
    }

    [Theory]
    [Trait("Req", "TEL-016")]
    [InlineData("ok")]
    [InlineData("rejected")]
    [InlineData("not_found")]
    [InlineData("no_effect")]
    public void SetOutcome_AnyOutcomeButError_LeavesTheStatusUnset(string outcome)
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        using (var get = telemetry.Tracing.StartGet(TaskId))
        {
            telemetry.Tracing.SetOutcome(get, outcome);
        }

        var span = Assert.Single(spans.Spans);
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
        Assert.Null(span.StatusDescription);
    }

    [Theory]
    [Trait("Req", "TEL-016")]
    [InlineData("completed", "completed")]
    [InlineData("failed", "tool_error")]
    [InlineData("cancelled", "cancelled")]
    [InlineData("failed", "drained")]
    public void SetTerminal_AnyTaskResult_IsNotAnError(string status, string reason)
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        using (var execution = telemetry.Tracing.StartExecution(TaskId, "echo", InstanceId))
        {
            telemetry.Tracing.SetTerminal(execution, status, reason);
        }

        var span = spans.Single(McpTasksTelemetry.Spans.Execute);
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
        Assert.Equal((status, reason, "ok"), (span.Tag(Keys.Status), span.Tag(Keys.Reason), span.Outcome));
    }

    [Fact]
    [Trait("Req", "TEL-016")]
    [Trait("Req", "TEL-017")]
    public void SetInfrastructureFailure_SetsOutcomeErrorAndStatusErrorWithoutDescription()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        using (var move = telemetry.Tracing.StartFinalMove(TaskId, InstanceId))
        {
            telemetry.Tracing.SetInfrastructureFailure(move);
        }

        var span = spans.Single(McpTasksTelemetry.Spans.Move);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Null(span.StatusDescription);
        Assert.Equal("error", span.Outcome);
        Assert.Equal([Keys.Instance, Keys.Outcome, Keys.Task], span.Keys);
        Assert.Equal(0, span.EventCount);
    }

    [Fact]
    [Trait("Req", "TEL-017")]
    public void SpansOfEveryHelper_CarryOnlyTheAttributesOfTel013ToTel015_AndNoEventsOrLinks()
    {
        using var telemetry = new TelemetryHarness();
        using var spans = new SpanRecorder(telemetry.Tracing.ActivitySource);
        var tracing = telemetry.Tracing;
        using (var call = tracing.StartCall("echo"))
        {
            tracing.SetTaskId(call, TaskId);
            tracing.SetOutcome(call, McpTasksTelemetry.Outcomes.Rejected, McpTasksTelemetry.RejectionReasons.Shed);
        }

        using (var get = tracing.StartGet(TaskId))
        {
            tracing.SetOutcome(get, McpTasksTelemetry.Outcomes.Ok);
        }

        using (var update = tracing.StartUpdate(TaskId))
        {
            tracing.SetInfrastructureFailure(update);
        }

        using (var cancel = tracing.StartCancel(TaskId))
        {
            tracing.SetOutcome(cancel, McpTasksTelemetry.Outcomes.NoEffect);
        }

        using (var claim = tracing.StartClaim(InstanceId))
        {
            tracing.SetOutcome(claim, McpTasksTelemetry.Outcomes.Ok);
        }

        using (var execution = tracing.StartExecution(TaskId, "echo", InstanceId))
        {
            using var move = tracing.StartFinalMove(TaskId, InstanceId);
            tracing.SetOutcome(move, McpTasksTelemetry.Outcomes.Ok);
            tracing.SetTerminal(execution, "completed", "completed");
        }

        using (var send = tracing.StartSignalSend(TaskId))
        {
            tracing.SetOutcome(send, McpTasksTelemetry.Outcomes.Ok);
        }

        using (var receive = tracing.StartSignalReceive(InstanceId))
        {
            tracing.SetTaskId(receive, TaskId);
            tracing.SetOutcome(receive, McpTasksTelemetry.Outcomes.Ok);
        }

        Assert.Equal(9, spans.Spans.Count);
        var allowed = new HashSet<string> { Keys.Task, Keys.Tool, Keys.Status, Keys.Reason, Keys.Instance, Keys.Outcome };
        Assert.All(spans.Spans, span =>
        {
            Assert.All(span.Keys, key => Assert.Contains(key, allowed));
            Assert.Equal(0, span.EventCount);
            Assert.Equal(0, span.LinkCount);
            Assert.Null(span.StatusDescription);
        });
    }

    [Fact]
    [Trait("Req", "TEL-017")]
    public void Helpers_NobodyListens_ReturnNullAndAcceptNullActivities()
    {
        using var telemetry = new TelemetryHarness();
        var tracing = telemetry.Tracing;

        Assert.Null(tracing.StartCall("echo"));
        Assert.Null(tracing.StartGet(TaskId));
        Assert.Null(tracing.StartUpdate(TaskId));
        Assert.Null(tracing.StartCancel(TaskId));
        Assert.Null(tracing.StartClaim(InstanceId));
        Assert.Null(tracing.StartExecution(TaskId, "echo", InstanceId));
        Assert.Null(tracing.StartFinalMove(TaskId, InstanceId));
        Assert.Null(tracing.StartSignalSend(TaskId));
        Assert.Null(tracing.StartSignalSend(null));
        Assert.Null(tracing.StartSignalReceive(InstanceId));
        Assert.Null(Activity.Current);
        tracing.SetTaskId(null, TaskId);
        tracing.SetOutcome(null, McpTasksTelemetry.Outcomes.Ok);
        tracing.SetOutcome(null, McpTasksTelemetry.Outcomes.Rejected, McpTasksTelemetry.RejectionReasons.Shed);
        tracing.SetTerminal(null, "completed", "completed");
        tracing.SetInfrastructureFailure(null);
    }

    [Fact]
    [Trait("Req", "TEL-017")]
    public void Helpers_NobodyListens_AllocateNothing()
    {
        using var telemetry = new TelemetryHarness();
        var tracing = telemetry.Tracing;
        Exercise(tracing);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            Exercise(tracing);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    private static void Exercise(IMcpTasksTracing tracing)
    {
        using (var call = tracing.StartCall("echo"))
        {
            tracing.SetTaskId(call, TaskId);
            tracing.SetOutcome(call, McpTasksTelemetry.Outcomes.Ok);
        }

        using (var execution = tracing.StartExecution(TaskId, "echo", InstanceId))
        {
            using var move = tracing.StartFinalMove(TaskId, InstanceId);
            tracing.SetInfrastructureFailure(move);
            tracing.SetTerminal(execution, "completed", "completed");
        }

        using (var send = tracing.StartSignalSend(null))
        {
            tracing.SetOutcome(send, McpTasksTelemetry.Outcomes.Rejected, McpTasksTelemetry.RejectionReasons.Shed);
        }

        using (var claim = tracing.StartClaim(InstanceId))
        {
            tracing.SetOutcome(claim, McpTasksTelemetry.Outcomes.NoEffect);
        }
    }
}
