using Xunit.Sdk;
using Xunit.v3;

namespace McpTasks.AuthenticatedSample.Tests.Infrastructure;

/// <summary>
/// The trait <c>Broker=InMemory</c> (local run) or <c>Broker=Real</c> (MCPTASKS_SERVICEBUS_NAMESPACE set, Azure):
/// the broker the classes of the Broker collection run with. <c>--filter-trait "Broker=Real"</c> selects the
/// Azure variant.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class BrokerModeAttribute : Attribute, ITraitAttribute
{
    public IReadOnlyCollection<KeyValuePair<string, string>> GetTraits() =>
        [new KeyValuePair<string, string>("Broker", BrokerCluster.Mode)];
}

[CollectionDefinition(Name)]
public sealed class BrokerGroup : ICollectionFixture<BrokerHost>
{
    public const string Name = "Broker";
}

/// <summary>
/// Collection fixture of the broker-mode classes: two instances of the sample on one database in broker
/// mode (<see cref="BrokerCluster"/>), the local issuer of the assembly fixture. Started only when a class of
/// the collection runs; the classes of the collection run one after another.
/// </summary>
public sealed class BrokerHost(AuthSampleHost host) : IAsyncLifetime
{
    public const string AllowedOriginKey = "Authentication:AllowedOrigins:0";

    public BrokerCluster Cluster { get; private set; } = null!;

    public AuthSampleHost Host => host;

    /// <summary>Instance 1 (index 0) or 2 (index 1).</summary>
    public SampleTarget Instance(int index) => Cluster.Target(index, host.Issuer);

    public async ValueTask InitializeAsync() =>
        Cluster = await BrokerCluster.StartAsync(
            host, settings => settings[AllowedOriginKey] = AuthSampleHost.AllowedOrigin);

    public async ValueTask DisposeAsync()
    {
        if (Cluster is not null)
        {
            await Cluster.DisposeAsync();
        }
    }
}
