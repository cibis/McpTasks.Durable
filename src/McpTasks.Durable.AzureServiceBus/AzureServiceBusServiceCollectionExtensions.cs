using Azure.Core;
using Azure.Messaging.ServiceBus;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.AzureServiceBus;

/// <summary>Registers the Azure Service Bus signal broker, which switches the instance to broker mode.</summary>
public static class AzureServiceBusServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Service Bus broker as the <see cref="IMcpTaskSignalBroker"/>, authenticating with
    /// <paramref name="credential"/> (for example a managed identity with the Azure Service Bus Data
    /// Sender and Data Receiver roles). Does not connect. Replaces a broker registered before.
    /// </summary>
    /// <param name="services">The services of the host.</param>
    /// <param name="fullyQualifiedNamespace">The namespace host name, such as <c>contoso.servicebus.windows.net</c>.</param>
    /// <param name="credential">The credential.</param>
    /// <returns>The same services.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The namespace is empty.</exception>
    /// <remarks>HST-046, SBR-001</remarks>
    public static IServiceCollection AddMcpTasksAzureServiceBus(
        this IServiceCollection services,
        string fullyQualifiedNamespace,
        TokenCredential credential) =>
        AddMcpTasksAzureServiceBus(services, fullyQualifiedNamespace, credential, static _ => { });

    /// <summary>
    /// Registers the Service Bus broker as the <see cref="IMcpTaskSignalBroker"/>, authenticating with
    /// <paramref name="credential"/>, with other entity names. Does not connect. Replaces a broker
    /// registered before.
    /// </summary>
    /// <param name="services">The services of the host.</param>
    /// <param name="fullyQualifiedNamespace">The namespace host name, such as <c>contoso.servicebus.windows.net</c>.</param>
    /// <param name="credential">The credential.</param>
    /// <param name="configure">Changes the entity names; runs once, here.</param>
    /// <returns>The same services.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The namespace or an entity name is empty.</exception>
    /// <remarks>HST-046, SBR-001</remarks>
    public static IServiceCollection AddMcpTasksAzureServiceBus(
        this IServiceCollection services,
        string fullyQualifiedNamespace,
        TokenCredential credential,
        Action<AzureServiceBusBrokerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(fullyQualifiedNamespace);
        ArgumentNullException.ThrowIfNull(credential);
        var options = Configure(configure);
        return Register(services, options, () => new ServiceBusClient(fullyQualifiedNamespace, credential));
    }

    /// <summary>
    /// Registers the Service Bus broker as the <see cref="IMcpTaskSignalBroker"/>, authenticating with a
    /// connection string (shared access key). Does not connect. Replaces a broker registered before.
    /// </summary>
    /// <param name="services">The services of the host.</param>
    /// <param name="connectionString">The namespace connection string, without <c>EntityPath</c>.</param>
    /// <returns>The same services.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The connection string is empty.</exception>
    /// <remarks>HST-046, SBR-001</remarks>
    public static IServiceCollection AddMcpTasksAzureServiceBus(
        this IServiceCollection services,
        string connectionString) =>
        AddMcpTasksAzureServiceBus(services, connectionString, static _ => { });

    /// <summary>
    /// Registers the Service Bus broker as the <see cref="IMcpTaskSignalBroker"/>, authenticating with a
    /// connection string, with other entity names. Does not connect. Replaces a broker registered before.
    /// </summary>
    /// <param name="services">The services of the host.</param>
    /// <param name="connectionString">The namespace connection string, without <c>EntityPath</c>.</param>
    /// <param name="configure">Changes the entity names; runs once, here.</param>
    /// <returns>The same services.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The connection string or an entity name is empty.</exception>
    /// <remarks>HST-046, SBR-001</remarks>
    public static IServiceCollection AddMcpTasksAzureServiceBus(
        this IServiceCollection services,
        string connectionString,
        Action<AzureServiceBusBrokerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var options = Configure(configure);
        return Register(services, options, () => new ServiceBusClient(connectionString));
    }

    private static AzureServiceBusBrokerOptions Configure(Action<AzureServiceBusBrokerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new AzureServiceBusBrokerOptions();
        configure(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.WorkQueueName, nameof(options.WorkQueueName));
        ArgumentException.ThrowIfNullOrWhiteSpace(options.SignalQueueName, nameof(options.SignalQueueName));
        if (string.Equals(options.WorkQueueName, options.SignalQueueName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The work queue and the signal queue must be different entities.", nameof(configure));
        }

        return options;
    }

    private static IServiceCollection Register(
        IServiceCollection services,
        AzureServiceBusBrokerOptions options,
        Func<ServiceBusClient> createClient)
    {
        services.RemoveAll<IMcpTaskSignalBroker>();
        services.AddSingleton<IMcpTaskSignalBroker>(provider =>
        {
            var leaseSeconds = provider.GetService<IOptions<DurableTasksOptions>>()?.Value.LeaseSeconds ?? 0;
            var signalTtl = leaseSeconds > 0
                ? TimeSpan.FromSeconds(leaseSeconds)
                : AzureServiceBusSignalBroker.DefaultSignalTimeToLive;
            var loggerFactory = provider.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance;
            return new AzureServiceBusSignalBroker(
                createClient(),
                options.WorkQueueName,
                options.SignalQueueName,
                signalTtl,
                loggerFactory.CreateLogger<AzureServiceBusSignalBroker>());
        });
        return services;
    }
}
