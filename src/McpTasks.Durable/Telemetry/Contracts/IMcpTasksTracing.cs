using System.Diagnostics;

namespace McpTasks.Durable.Telemetry.Contracts;

/// <summary>
/// The only source of traces. Every <c>Start…</c> method returns <c>null</c> when nothing listens to the
/// <see cref="ActivitySource"/>, and every <c>Set…</c> method accepts <c>null</c> and then does nothing:
/// callers dispose the activity and never test it.
/// </summary>
/// <remarks>TEL-001, TEL-010, TEL-013, TEL-014, TEL-015, TEL-016</remarks>
internal interface IMcpTasksTracing
{
    /// <summary>The one <see cref="System.Diagnostics.ActivitySource"/>.</summary>
    /// <remarks>TEL-001</remarks>
    public ActivitySource ActivitySource { get; }

    /// <summary>Span of an accepted <c>tools/call</c> (admission and enqueue). Server kind, child of the ambient activity.</summary>
    /// <remarks>TEL-010, TEL-013</remarks>
    public Activity? StartCall(string toolName);

    /// <summary>Span of <c>tasks/get</c>. Server kind.</summary>
    /// <remarks>TEL-010, TEL-013</remarks>
    public Activity? StartGet(string taskId);

    /// <summary>Span of <c>tasks/update</c>. Server kind.</summary>
    /// <remarks>TEL-010, TEL-013</remarks>
    public Activity? StartUpdate(string taskId);

    /// <summary>Span of <c>tasks/cancel</c>. Server kind.</summary>
    /// <remarks>TEL-010, TEL-013</remarks>
    public Activity? StartCancel(string taskId);

    /// <summary>Span of one claim statement. Internal kind, always a new root.</summary>
    /// <remarks>TEL-010, TEL-013</remarks>
    public Activity? StartClaim(string instanceId);

    /// <summary>Span of the execution of a task, from the start of the tool to the final move. Internal kind, always a new root.</summary>
    /// <remarks>TEL-010, TEL-014</remarks>
    public Activity? StartExecution(string taskId, string toolName, string instanceId);

    /// <summary>Span of the final move. Internal kind, child of the ambient activity (the execution when called from it).</summary>
    /// <remarks>TEL-010, TEL-014</remarks>
    public Activity? StartFinalMove(string taskId, string instanceId);

    /// <summary>Span of sending a signal. Producer kind. <paramref name="taskId"/> is <c>null</c> for a wake-up that names no task.</summary>
    /// <remarks>TEL-010, TEL-015</remarks>
    public Activity? StartSignalSend(string? taskId);

    /// <summary>Span of receiving and handling a signal. Consumer kind, always a new root. Set the task ID with <see cref="SetTaskId"/> once known.</summary>
    /// <remarks>TEL-010, TEL-015</remarks>
    public Activity? StartSignalReceive(string instanceId);

    /// <summary>Sets <c>mcptasks.task.id</c>, for a span started before the task ID is known.</summary>
    /// <remarks>TEL-013</remarks>
    public void SetTaskId(Activity? activity, string taskId);

    /// <summary>Sets <c>mcptasks.outcome</c> to one of <see cref="McpTasksTelemetry.Outcomes"/>; <c>reason</c> (optional) is set as <c>mcptasks.task.reason</c>. Does not change the span status.</summary>
    /// <remarks>TEL-013, TEL-016</remarks>
    public void SetOutcome(Activity? activity, string outcome, string? reason = null);

    /// <summary>Sets the terminal <c>mcptasks.task.status</c> and <c>mcptasks.task.reason</c> (same values as TEL-004) and outcome <c>ok</c>. The span status stays unset: a failed or cancelled task is not an error.</summary>
    /// <remarks>TEL-014, TEL-016</remarks>
    public void SetTerminal(Activity? activity, string status, string reason);

    /// <summary>Marks an infrastructure failure: outcome <c>error</c> and span status Error without description. Never takes an exception.</summary>
    /// <remarks>TEL-016</remarks>
    public void SetInfrastructureFailure(Activity? activity);
}
