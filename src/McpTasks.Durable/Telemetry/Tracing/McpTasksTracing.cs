using System.Diagnostics;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using McpTasks.Durable.Telemetry.Metrics;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Telemetry.Tracing;

/// <summary>Owns the one <see cref="System.Diagnostics.ActivitySource"/> and the span helpers. Register as a singleton.</summary>
/// <remarks>TEL-001, TEL-008, TEL-010, TEL-013…TEL-016</remarks>
internal sealed class McpTasksTracing(IOptions<DurableTasksOptions> options) : IMcpTasksTracing, IDisposable
{
    /// <inheritdoc />
    public ActivitySource ActivitySource { get; } = new(
        McpTasksTelemetry.ActivitySourceName,
        version: "",
        tags: InstanceLabelAttributes.From(options.Value));

    /// <inheritdoc />
    public Activity? StartCall(string toolName)
    {
        var a = ActivitySource.StartActivity(McpTasksTelemetry.Spans.Call, ActivityKind.Server);
        a?.SetTag(McpTasksTelemetry.SpanAttributes.ToolName, toolName);
        return a;
    }

    /// <inheritdoc />
    public Activity? StartGet(string taskId) => WithTask(ActivitySource.StartActivity(McpTasksTelemetry.Spans.Get, ActivityKind.Server), taskId);

    /// <inheritdoc />
    public Activity? StartUpdate(string taskId) => WithTask(ActivitySource.StartActivity(McpTasksTelemetry.Spans.Update, ActivityKind.Server), taskId);

    /// <inheritdoc />
    public Activity? StartCancel(string taskId) => WithTask(ActivitySource.StartActivity(McpTasksTelemetry.Spans.Cancel, ActivityKind.Server), taskId);

    /// <inheritdoc />
    public Activity? StartClaim(string instanceId)
    {
        var a = StartRoot(McpTasksTelemetry.Spans.Claim, ActivityKind.Internal);
        a?.SetTag(McpTasksTelemetry.SpanAttributes.InstanceId, instanceId);
        return a;
    }

    /// <inheritdoc />
    public Activity? StartExecution(string taskId, string toolName, string instanceId)
    {
        var a = StartRoot(McpTasksTelemetry.Spans.Execute, ActivityKind.Internal);
        if (a is not null)
        {
            a.SetTag(McpTasksTelemetry.SpanAttributes.TaskId, taskId);
            a.SetTag(McpTasksTelemetry.SpanAttributes.ToolName, toolName);
            a.SetTag(McpTasksTelemetry.SpanAttributes.InstanceId, instanceId);
        }

        return a;
    }

    /// <inheritdoc />
    public Activity? StartFinalMove(string taskId, string instanceId)
    {
        var a = WithTask(ActivitySource.StartActivity(McpTasksTelemetry.Spans.Move, ActivityKind.Internal), taskId);
        a?.SetTag(McpTasksTelemetry.SpanAttributes.InstanceId, instanceId);
        return a;
    }

    /// <inheritdoc />
    public Activity? StartSignalSend(string? taskId)
    {
        var a = ActivitySource.StartActivity(McpTasksTelemetry.Spans.SignalSend, ActivityKind.Producer);
        if (a is not null && taskId is not null)
        {
            a.SetTag(McpTasksTelemetry.SpanAttributes.TaskId, taskId);
        }

        return a;
    }

    /// <inheritdoc />
    public Activity? StartSignalReceive(string instanceId)
    {
        var a = StartRoot(McpTasksTelemetry.Spans.SignalReceive, ActivityKind.Consumer);
        a?.SetTag(McpTasksTelemetry.SpanAttributes.InstanceId, instanceId);
        return a;
    }

    /// <inheritdoc />
    public void SetTaskId(Activity? activity, string taskId) =>
        activity?.SetTag(McpTasksTelemetry.SpanAttributes.TaskId, taskId);

    /// <inheritdoc />
    public void SetOutcome(Activity? activity, string outcome, string? reason = null)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag(McpTasksTelemetry.SpanAttributes.Outcome, outcome);
        if (reason is not null)
        {
            activity.SetTag(McpTasksTelemetry.SpanAttributes.Reason, reason);
        }
    }

    /// <inheritdoc />
    public void SetTerminal(Activity? activity, string status, string reason)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag(McpTasksTelemetry.SpanAttributes.Status, status);
        activity.SetTag(McpTasksTelemetry.SpanAttributes.Reason, reason);
        activity.SetTag(McpTasksTelemetry.SpanAttributes.Outcome, McpTasksTelemetry.Outcomes.Ok);
    }

    /// <inheritdoc />
    public void SetInfrastructureFailure(Activity? activity)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag(McpTasksTelemetry.SpanAttributes.Outcome, McpTasksTelemetry.Outcomes.Error);
        activity.SetStatus(ActivityStatusCode.Error);
    }

    /// <inheritdoc />
    public void Dispose() => ActivitySource.Dispose();

    // A default ActivityContext still parents on Activity.Current, so clear it for the start. The new
    // activity becomes current; when none was created the ambient activity is put back.
    private Activity? StartRoot(string name, ActivityKind kind)
    {
        var ambient = Activity.Current;
        if (ambient is null)
        {
            return ActivitySource.StartActivity(name, kind);
        }

        Activity.Current = null;
        var activity = ActivitySource.StartActivity(name, kind);
        if (activity is null)
        {
            Activity.Current = ambient;
        }

        return activity;
    }

    private static Activity? WithTask(Activity? activity, string taskId)
    {
        activity?.SetTag(McpTasksTelemetry.SpanAttributes.TaskId, taskId);
        return activity;
    }
}
