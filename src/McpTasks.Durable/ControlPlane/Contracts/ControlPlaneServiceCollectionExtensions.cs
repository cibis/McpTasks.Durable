using McpTasks.Durable.ControlPlane.Broker;
using McpTasks.Durable.ControlPlane.Drain;
using McpTasks.Durable.ControlPlane.Heartbeat;
using McpTasks.Durable.ControlPlane.InstanceLoop;
using McpTasks.Durable.ControlPlane.Leader;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using InstanceState = McpTasks.Durable.ControlPlane.Heartbeat.InstanceState;

namespace McpTasks.Durable.ControlPlane.Contracts;

/// <summary>The registration entry point of ControlPlane.</summary>
/// <remarks>HST-001</remarks>
internal static class ControlPlaneServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IInstanceState"/>, <see cref="IAdmissionStatisticsSource"/>,
    /// <see cref="IDrainControl"/> and <see cref="ISignalPublisher"/> as singletons, and one hosted
    /// service that runs the heartbeat, the instance loop (or, with a registered
    /// <c>IMcpTaskSignalBroker</c>, the broker coordinator), the leader duties and the drain on their
    /// own threads from <c>StartAsync</c> until <c>StopAsync</c>, which drains first. Calling again
    /// changes nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The caller also registers <c>ITaskStorageProvider</c>, <c>IControlStatements</c> (through
    /// <c>AddMcpTasksStorage</c>), Execution (through <c>AddMcpTasksExecution</c>),
    /// <c>IMcpTasksMetrics</c>, <see cref="ITaskToolCatalog"/> and the <c>DurableTasksOptions</c>. A
    /// <see cref="TimeProvider"/> registered before this call is used; otherwise the system one.
    /// Every time and wait of the control-plane threads comes from it, except that stopping waits at
    /// most <c>ControlStatementTimeout</c> of real time for a heartbeat statement under way.
    /// </para>
    /// <para>CTL-001, CTL-010, CTL-044, HST-001</para>
    /// </remarks>
    public static IServiceCollection AddMcpTasksControlPlane(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddLogging();
        services.AddOptions();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<InstanceState>();
        services.TryAddSingleton<IInstanceState>(
            static provider => provider.GetRequiredService<InstanceState>());
        services.TryAddSingleton<ClaimWindow>();
        services.TryAddSingleton<AdmissionStatistics>();
        services.TryAddSingleton<IAdmissionStatisticsSource>(
            static provider => provider.GetRequiredService<AdmissionStatistics>());
        services.TryAddSingleton<WorkNudge>();
        services.TryAddSingleton<ISignalPublisher, SignalPublisher>();
        services.TryAddSingleton<HeartbeatWorker>();
        services.TryAddSingleton<InstanceSteps>();
        services.TryAddSingleton<InstanceLoopWorker>();

        // A registered broker switches the instance to broker mode (CTL-052, HST-046).
        services.TryAddSingleton<IWorkCoordinator>(static provider =>
            provider.GetService<IMcpTaskSignalBroker>() is { } broker
                ? ActivatorUtilities.CreateInstance<BrokerCoordinator>(provider, broker)
                : provider.GetRequiredService<InstanceLoopWorker>());
        services.TryAddSingleton<LeaderWorker>();
        services.TryAddSingleton<DrainWorker>();
        services.TryAddSingleton<IDrainControl>(
            static provider => provider.GetRequiredService<DrainWorker>());
        services.AddHostedService<ControlPlaneService>();
        return services;
    }
}
