using System.Text.Json.Nodes;
using McpTasks.Conformance.Harness;
using Xunit;

namespace McpTasks.Conformance;

/// <summary>
/// What the suite's test classes share: before each test the fixture is reset, and after it the
/// instances the test started are stopped. Derive from one of the suite's test classes, not from this.
/// </summary>
/// <typeparam name="TFixture">The consumer's fixture.</typeparam>
public abstract class ConformanceTests<TFixture> : IClassFixture<TFixture>, IAsyncLifetime
    where TFixture : McpTaskStoreFixture
{
    private readonly List<ConformanceServer> _servers = [];

    /// <summary>Creates the test class instance for one test.</summary>
    /// <param name="fixture">The consumer's fixture.</param>
    protected ConformanceTests(TFixture fixture) => Fixture = fixture;

    /// <summary>The consumer's fixture.</summary>
    protected TFixture Fixture { get; }

    private protected ToolProbe Probe { get; } = new();

    /// <summary>Resets the stored state.</summary>
    public virtual ValueTask InitializeAsync() => Fixture.ResetAsync(TestContext.Current.CancellationToken);

    /// <summary>Releases the suite's tools and stops the instances of the test.</summary>
    public virtual async ValueTask DisposeAsync()
    {
        if (TestContext.Current.TestState?.Result == TestResult.Failed)
        {
            foreach (var server in _servers)
            {
                TestContext.Current.TestOutputHelper?.WriteLine($"Log of instance '{server.Name}':\n{server.Log}");
            }
        }

        Probe.ReleaseAll();
        await Task.WhenAll(_servers.Select(server => server.DisposeAsync().AsTask()));
        _servers.Clear();
        GC.SuppressFinalize(this);
    }

    private protected async Task<ConformanceServer> StartAsync(
        string name = "a", TimeSpan? taskTtl = null, int maxConcurrentTasks = 10)
    {
        var instance = new ConformanceInstance(name, taskTtl ?? TimeSpan.FromMinutes(10), maxConcurrentTasks);
        var server = await ConformanceServer.StartAsync(Fixture, instance, Probe);
        _servers.Add(server);
        return server;
    }

    /// <summary>A key no other tool run of the test has.</summary>
    private protected static string NewKey() => Guid.NewGuid().ToString("N");

    /// <summary>An identifier of the form McpTasks uses that no task has.</summary>
    private protected static string MissingTaskId() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// Requires that <c>tasks/get</c>, <c>tasks/update</c> and <c>tasks/cancel</c> of this task fail for this
    /// client exactly as they do for a task that does not exist.
    /// </summary>
    private protected static async Task AssertLikeMissingAsync(McpConnection client, string taskId, string inputKey)
    {
        var missing = MissingTaskId();

        AssertSameFailure(await client.GetAsync(missing), missing, await client.GetAsync(taskId), taskId);
        AssertSameFailure(
            await client.UpdateAsync(missing, (inputKey, "intruder")), missing,
            await client.UpdateAsync(taskId, (inputKey, "intruder")), taskId);
        AssertSameFailure(await client.CancelAsync(missing), missing, await client.CancelAsync(taskId), taskId);
    }

    private static void AssertSameFailure(McpReply missing, string missingId, McpReply actual, string taskId)
    {
        var expected = missing.RequireError();
        var error = actual.RequireError();

        Assert.Equal(missing.HttpStatus, actual.HttpStatus);
        Assert.Equal(expected.Code, error.Code);
        Assert.Equal(Normalize(expected.Message, missingId), Normalize(error.Message, taskId));
        Assert.Equal(Normalize(expected.Data, missingId), Normalize(error.Data, taskId));
    }

    private static string Normalize(string text, string taskId) =>
        text.Replace(taskId, "<task>", StringComparison.Ordinal);

    private static string? Normalize(JsonNode? data, string taskId) =>
        data is null ? null : Normalize(data.ToJsonString(), taskId);
}
