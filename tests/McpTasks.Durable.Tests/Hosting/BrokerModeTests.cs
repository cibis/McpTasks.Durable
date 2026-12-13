using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.Tests.Hosting;

/// <summary>The optional signal broker in a host (HST-046).</summary>
public sealed class BrokerModeTests
{
    [Fact]
    [Trait("Req", "HST-046")]
    public async Task Host_WithoutBroker_RegistersNoneAndPolls()
    {
        await using var harness = new HostingHarness();

        Assert.Null(harness.Services.GetService<IMcpTaskSignalBroker>());
        Assert.False(harness.Services.GetRequiredService<ISignalPublisher>().IsEnabled);
    }

    [Theory]
    [Trait("Req", "HST-046")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Host_BrokerRegisteredBeforeOrAfterWithDurableTasks_SwitchesToBrokerMode(bool before)
    {
        var broker = new InMemorySignalBroker();
        await using var harness = new HostingHarness(setup =>
        {
            if (before)
            {
                setup.BeforeDurableTasks = server => server.Services.AddSingleton<IMcpTaskSignalBroker>(broker);
            }
            else
            {
                setup.Services = services => services.AddSingleton<IMcpTaskSignalBroker>(broker);
            }
        });

        Assert.Same(broker, harness.Services.GetService<IMcpTaskSignalBroker>());
        Assert.Single(harness.Descriptors, d => d.ServiceType == typeof(IMcpTaskSignalBroker));
        Assert.True(harness.Services.GetRequiredService<ISignalPublisher>().IsEnabled);
    }

    [Fact]
    [Trait("Req", "HST-046")]
    [Trait("Req", "CTL-053")]
    public async Task Host_WithBroker_StartsAndSubscribesItsInstance()
    {
        var broker = new InMemorySignalBroker();
        await using var harness = new HostingHarness(
            setup => setup.Services = services => services.AddSingleton<IMcpTaskSignalBroker>(broker));
        harness.Provider.Name = "sqlserver";

        await harness.StartAsync();

        var state = harness.Services.GetRequiredService<IInstanceState>();
        await HostingHarness.UntilAsync(
            () => state.IsActive && broker.IsSubscribed(state.InstanceId), "the registration and subscription");
    }
}
