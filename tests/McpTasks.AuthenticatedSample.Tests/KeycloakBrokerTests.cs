using McpTasks.AuthenticatedSample.Tests.Infrastructure;

namespace McpTasks.AuthenticatedSample.Tests;

/// <summary>
/// Real Keycloak tokens against two instances of the sample in broker mode with the in-memory broker (REF-040):
/// the owner of a real token reaches his tasks through either instance, another real user does not, and a cancel
/// through the other instance ends the task (HST-045, CTL-053). Realm=Keycloak: manual workflow, never on Azure.
/// </summary>
[Collection(KeycloakGroup.Name)]
[Trait("Category", "AuthSample")]
[Trait("Realm", "Keycloak")]
[Trait("Broker", "InMemory")]
public sealed class KeycloakBrokerTests(KeycloakHost keycloak) : IAsyncLifetime
{
    private static readonly string[] ActiveStatuses = ["queued", "working"];

    private BrokerCluster _cluster = null!;
    private McpHttp _first = null!;
    private McpHttp _second = null!;

    public async ValueTask InitializeAsync()
    {
        Assert.False(BrokerCluster.IsReal, "The Keycloak tests run with the in-memory broker only.");
        _cluster = await BrokerCluster.StartAsync(
            keycloak.Host,
            settings =>
            {
                settings["Authentication:Authority"] = keycloak.Issuer;
                settings["Authentication:Audience"] = KeycloakHost.Audience;
            });
        _first = new McpHttp(_cluster.Uris[0]);
        _second = new McpHttp(_cluster.Uris[1]);
    }

    public async ValueTask DisposeAsync()
    {
        _first?.Dispose();
        _second?.Dispose();
        if (_cluster is not null)
        {
            await _cluster.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Req", "REF-021")]
    [Trait("Req", "REF-022")]
    [Trait("Req", "REF-040")]
    public async Task AliceAndBob_RealTokens_IsolatedAcrossTwoInstances()
    {
        var alice = await keycloak.AliceAsync();
        var bob = await keycloak.BobAsync();
        var id = (await _first.SleepAsync(60, alice)).TaskId!;

        try
        {
            Assert.NotNull((await _second.GetAsync(id, alice)).TaskStatus);
            Assert.Equal(-32602, (await _second.GetAsync(id, bob)).ErrorCode);
            Assert.Equal(-32602, (await _first.GetAsync(id, bob)).ErrorCode);
            Assert.Equal(-32602, (await _second.CancelAsync(id, bob)).ErrorCode);
            Assert.Contains((await _first.GetAsync(id, alice)).TaskStatus, ActiveStatuses);
        }
        finally
        {
            await _first.CancelAsync(id, alice);
        }
    }

    [Fact]
    [Trait("Req", "REF-022")]
    [Trait("Req", "HST-045")]
    [Trait("Req", "CTL-053")]
    public async Task Cancel_ByAliceOnOtherInstance_EndsEveryTaskCancelled()
    {
        var alice = await keycloak.AliceAsync();
        var ids = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            ids.Add((await _first.SleepAsync(60, alice)).TaskId!);
        }

        foreach (var id in ids)
        {
            Assert.Null((await _second.CancelAsync(id, alice)).ErrorCode);
        }

        foreach (var id in ids)
        {
            Assert.Equal("cancelled", (await _first.WaitForStatusAsync(id, alice, "cancelled")).TaskStatus);
        }
    }
}
