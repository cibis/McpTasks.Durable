using Azure.Core;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.AzureServiceBus.Tests;

/// <summary>Registration of the broker (SBR-001). Gated like every test of the project, though it needs no Azure.</summary>
[Trait("Category", "Azure")]
public sealed class RegistrationTests
{
    private const string Missing = "mcptasks-missing.servicebus.windows.net";

    [Fact]
    [Trait("Req", "SBR-001")]
    public void Options_HaveTheDefaultQueueNames()
    {
        ServiceBusEnvironment.RequireNamespace();

        var options = new AzureServiceBusBrokerOptions();

        Assert.Equal("work", options.WorkQueueName);
        Assert.Equal("signals", options.SignalQueueName);
    }

    [Fact]
    [Trait("Req", "SBR-001")]
    [Trait("Req", "HST-046")]
    public async Task Add_WithACredential_RegistersOneSingletonWithoutConnecting()
    {
        ServiceBusEnvironment.RequireNamespace();
        var services = new ServiceCollection();
        services.AddLogging();

        Assert.Same(services, services.AddMcpTasksAzureServiceBus(Missing, ServiceBusEnvironment.Credential));
        await using var provider = services.BuildServiceProvider();

        var broker = provider.GetRequiredService<IMcpTaskSignalBroker>();
        Assert.Same(broker, provider.GetRequiredService<IMcpTaskSignalBroker>());
        Assert.Single(services, service => service.ServiceType == typeof(IMcpTaskSignalBroker));
    }

    [Fact]
    [Trait("Req", "SBR-001")]
    public async Task Add_WithAConnectionString_RegistersWithoutConnecting()
    {
        ServiceBusEnvironment.RequireNamespace();
        var services = new ServiceCollection();
        services.AddLogging();

        Assert.Same(services, services.AddMcpTasksAzureServiceBus(
            $"Endpoint=sb://{Missing}/;SharedAccessKeyName=none;SharedAccessKey={Convert.ToBase64String(new byte[32])}",
            options => options.WorkQueueName = "other-work"));
        await using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<IMcpTaskSignalBroker>());
    }

    [Fact]
    [Trait("Req", "SBR-001")]
    public async Task Add_AfterAnotherBroker_ReplacesIt()
    {
        ServiceBusEnvironment.RequireNamespace();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMcpTaskSignalBroker, OtherBroker>();

        services.AddMcpTasksAzureServiceBus(Missing, ServiceBusEnvironment.Credential);
        await using var provider = services.BuildServiceProvider();

        Assert.Single(services, service => service.ServiceType == typeof(IMcpTaskSignalBroker));
        Assert.IsNotType<OtherBroker>(provider.GetRequiredService<IMcpTaskSignalBroker>());
    }

    [Fact]
    [Trait("Req", "SBR-001")]
    public void Add_WithANullArgument_ThrowsArgumentNullException()
    {
        ServiceBusEnvironment.RequireNamespace();
        var services = new ServiceCollection();

        Assert.Throws<ArgumentNullException>(
            () => ((IServiceCollection)null!).AddMcpTasksAzureServiceBus(Missing, ServiceBusEnvironment.Credential));
        Assert.Throws<ArgumentNullException>(
            () => services.AddMcpTasksAzureServiceBus(null!, ServiceBusEnvironment.Credential));
        Assert.Throws<ArgumentNullException>(() => services.AddMcpTasksAzureServiceBus(Missing, (TokenCredential)null!));
        Assert.Throws<ArgumentNullException>(() => services.AddMcpTasksAzureServiceBus((string)null!));
        Assert.Throws<ArgumentNullException>(
            () => services.AddMcpTasksAzureServiceBus(Missing, ServiceBusEnvironment.Credential, null!));
    }

    [Fact]
    [Trait("Req", "SBR-001")]
    public void Add_WithAnEmptyNamespaceOrConnectionString_ThrowsArgumentException()
    {
        ServiceBusEnvironment.RequireNamespace();
        var services = new ServiceCollection();

        Assert.Throws<ArgumentException>(() => services.AddMcpTasksAzureServiceBus(string.Empty, ServiceBusEnvironment.Credential));
        Assert.Throws<ArgumentException>(() => services.AddMcpTasksAzureServiceBus(string.Empty));
    }

    [Theory]
    [InlineData("", "signals")]
    [InlineData("work", "")]
    [InlineData("same", "same")]
    [Trait("Req", "SBR-001")]
    public void Add_WithAnEmptyOrTheSameQueueName_ThrowsArgumentException(string work, string signals)
    {
        ServiceBusEnvironment.RequireNamespace();
        var services = new ServiceCollection();
        services.AddLogging();

        Assert.ThrowsAny<ArgumentException>(() =>
        {
            services.AddMcpTasksAzureServiceBus(Missing, ServiceBusEnvironment.Credential, options =>
            {
                options.WorkQueueName = work;
                options.SignalQueueName = signals;
            });
            using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<IMcpTaskSignalBroker>();
        });
    }

    private sealed class OtherBroker : IMcpTaskSignalBroker
    {
        public Task AnnounceWorkAsync(McpTaskWork work, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<McpTaskWork?> ReceiveWorkAsync(TimeSpan maxWait, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task SendAsync(Guid instanceId, McpTaskSignal signal, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IAsyncDisposable> SubscribeAsync(
            Guid instanceId, Func<McpTaskSignal, CancellationToken, Task> onSignal, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task SendToLeaderAsync(McpTaskSignal signal, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IAsyncDisposable> SubscribeLeaderAsync(
            Func<McpTaskSignal, CancellationToken, Task> onSignal, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
