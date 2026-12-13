using McpTasks.Durable.ControlPlane.Drain;
using McpTasks.Durable.ControlPlane.Heartbeat;
using McpTasks.Durable.ControlPlane.InstanceLoop;
using McpTasks.Durable.ControlPlane.Leader;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.ControlPlane;

/// <summary>
/// Starts and stops the control-plane threads with the host. Registration happens on the heartbeat's
/// threads, so starting does not wait for the database. Stopping drains the instance first.
/// </summary>
/// <remarks>CTL-001, CTL-010, CTL-044, CTL-052</remarks>
internal sealed partial class ControlPlaneService(
    HeartbeatWorker heartbeat,
    IWorkCoordinator instanceLoop,
    LeaderWorker leader,
    DrainWorker drain,
    ILogger<ControlPlaneService> logger)
    : IHostedLifecycleService
{
    private volatile bool _started;

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        heartbeat.Start();
        instanceLoop.Start();
        leader.Start();
        drain.Start();
        _started = true;
        return Task.CompletedTask;
    }

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // The host calls this before it stops any service, so the drain window starts with the stop.
    public Task StoppingAsync(CancellationToken cancellationToken)
    {
        if (_started)
        {
            drain.BeginDrain();
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_started)
        {
            drain.BeginDrain();
            try
            {
                await drain.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                LogDrainCutShort();
            }
        }

        // All are asked to stop, also when the host no longer waits.
        await Task.WhenAll(
                instanceLoop.StopAsync(),
                leader.StopAsync(),
                drain.StopAsync(),
                heartbeat.StopAsync())
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning, Message = "The host stopped waiting before the drain completed.")]
    private partial void LogDrainCutShort();
}
