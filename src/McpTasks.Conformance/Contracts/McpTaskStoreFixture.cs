using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace McpTasks.Conformance;

/// <summary>
/// What a consumer implements to run the suite against an <c>IMcpTaskStore</c>. The suite never calls
/// the store: it builds one server per instance and asserts through MCP requests to them.
/// </summary>
public abstract class McpTaskStoreFixture : IAsyncLifetime
{
    /// <summary>Whether a second instance can share the stored state of the first.</summary>
    public virtual bool SupportsSecondInstance => false;

    /// <summary>Prepares what the instances need. Called once per test class.</summary>
    public virtual ValueTask InitializeAsync() => ValueTask.CompletedTask;

    /// <summary>Releases what <see cref="InitializeAsync"/> prepared.</summary>
    public virtual ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Registers the store under test, and whatever tells it the caller
    /// (<see cref="ConformanceCaller.Of"/>), on one instance. Called once per instance, after the suite
    /// has added its tools and its transport.
    /// </summary>
    /// <param name="server">The MCP server builder of the instance.</param>
    /// <param name="instance">The instance being built.</param>
    public abstract void ConfigureServer(IMcpServerBuilder server, ConformanceInstance instance);

    /// <summary>Removes all stored tasks and instances. Called before each test, with no instance running.</summary>
    /// <param name="cancellationToken">Cancelled when the test run is cancelled.</param>
    public abstract ValueTask ResetAsync(CancellationToken cancellationToken);
}
