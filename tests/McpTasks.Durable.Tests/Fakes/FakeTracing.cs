using System.Diagnostics;
using McpTasks.Durable.Telemetry.Contracts;

namespace McpTasks.Durable.Tests.Fakes;

/// <summary>Tracing nobody listens to: every span is null, as the contract allows.</summary>
internal sealed class FakeTracing : IMcpTasksTracing
{
    public ActivitySource ActivitySource { get; } = new("McpTasks.Durable.Tests.Fake");

    public Activity? StartCall(string toolName) => null;

    public Activity? StartGet(string taskId) => null;

    public Activity? StartUpdate(string taskId) => null;

    public Activity? StartCancel(string taskId) => null;

    public Activity? StartClaim(string instanceId) => null;

    public Activity? StartExecution(string taskId, string toolName, string instanceId) => null;

    public Activity? StartFinalMove(string taskId, string instanceId) => null;

    public Activity? StartSignalSend(string? taskId) => null;

    public Activity? StartSignalReceive(string instanceId) => null;

    public void SetTaskId(Activity? activity, string taskId)
    {
    }

    public void SetOutcome(Activity? activity, string outcome, string? reason = null)
    {
    }

    public void SetTerminal(Activity? activity, string status, string reason)
    {
    }

    public void SetInfrastructureFailure(Activity? activity)
    {
    }
}
