namespace McpTasks.Durable.ControlPlane.InstanceLoop;

/// <summary>
/// Feeds the executor on its own thread: the polling instance loop, or in broker mode the broker
/// coordinator. Exactly one runs per instance.
/// </summary>
/// <remarks>CTL-052</remarks>
internal interface IWorkCoordinator : IDisposable
{
    /// <summary>Starts the thread.</summary>
    public void Start();

    /// <summary>Asks the thread to stop; completes when it has.</summary>
    public Task StopAsync();
}
