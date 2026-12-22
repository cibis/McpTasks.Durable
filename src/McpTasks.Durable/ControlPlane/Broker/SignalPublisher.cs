using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.ControlPlane.InstanceLoop;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Telemetry.Contracts;

namespace McpTasks.Durable.ControlPlane.Broker;

/// <summary>Passes the events on to the broker, if one is registered, and nudges the polling loop.</summary>
/// <remarks>CTL-051, CTL-067</remarks>
internal sealed class SignalPublisher(
    WorkNudge nudge,
    IMcpTasksTracing tracing,
    IMcpTaskSignalBroker? broker = null) : ISignalPublisher
{
    public bool IsEnabled => broker is not null;

    public Task AnnounceWorkAsync(string toolName, CancellationToken cancellationToken) =>
        broker is null
            ? Task.CompletedTask
            : SendAsync(null, () => broker.AnnounceWorkAsync(new McpTaskWork(toolName), cancellationToken));

    public Task NotifyAsync(Guid instanceId, McpTaskSignal signal, CancellationToken cancellationToken) =>
        broker is null
            ? Task.CompletedTask
            : SendAsync(TaskOf(signal), () => broker.SendAsync(instanceId, signal, cancellationToken));

    public Task SendToLeaderAsync(McpTaskSignal signal, CancellationToken cancellationToken) =>
        broker is null
            ? Task.CompletedTask
            : SendAsync(TaskOf(signal), () => broker.SendToLeaderAsync(signal, cancellationToken));

    // InstanceRegistered carries an instance, not a task.
    private static Guid? TaskOf(McpTaskSignal signal) =>
        signal.Kind == McpTaskSignalKind.InstanceRegistered ? null : signal.TaskId;

    public void TaskEnqueued() => nudge.Nudge();

    // The one place a signal-send span starts: the Protocol handlers call this publisher too (TEL-015).
    private async Task SendAsync(Guid? taskId, Func<Task> send)
    {
        using var span = tracing.StartSignalSend(taskId?.ToString());
        try
        {
            await send().ConfigureAwait(false);
        }
        catch (Exception)
        {
            tracing.SetInfrastructureFailure(span);
            throw;
        }

        tracing.SetOutcome(span, McpTasksTelemetry.Outcomes.Ok);
    }
}
