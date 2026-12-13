using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.ControlPlane.InstanceLoop;
using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.ControlPlane.Broker;

/// <summary>Passes the events on to the broker, if one is registered, and nudges the polling loop.</summary>
/// <remarks>CTL-051, CTL-067</remarks>
internal sealed class SignalPublisher(WorkNudge nudge, IMcpTaskSignalBroker? broker = null) : ISignalPublisher
{
    public bool IsEnabled => broker is not null;

    public Task AnnounceWorkAsync(string toolName, CancellationToken cancellationToken) =>
        broker?.AnnounceWorkAsync(new McpTaskWork(toolName), cancellationToken) ?? Task.CompletedTask;

    public Task NotifyAsync(Guid instanceId, McpTaskSignal signal, CancellationToken cancellationToken) =>
        broker?.SendAsync(instanceId, signal, cancellationToken) ?? Task.CompletedTask;

    public Task SendToLeaderAsync(McpTaskSignal signal, CancellationToken cancellationToken) =>
        broker?.SendToLeaderAsync(signal, cancellationToken) ?? Task.CompletedTask;

    public void TaskEnqueued() => nudge.Nudge();
}
