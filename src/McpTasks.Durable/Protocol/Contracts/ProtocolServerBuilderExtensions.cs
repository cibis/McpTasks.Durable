using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Protocol.Admission;
using McpTasks.Durable.Protocol.Handlers;
using McpTasks.Durable.Protocol.Pipeline;
using McpTasks.Durable.Protocol.Polling;
using McpTasks.Durable.Protocol.Replay;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Protocol.Contracts;

/// <summary>The registration entry point of Protocol.</summary>
/// <remarks>HST-001</remarks>
internal static class ProtocolServerBuilderExtensions
{
    /// <summary>
    /// Registers the task pipeline: the library's receiving <c>tools/call</c> filter, the SDK's
    /// <c>WithTasks</c> with the library's task store, and the library's cancellation filter, in this
    /// order; the startup check of that order; <see cref="ITaskToolInvoker"/> and
    /// <see cref="ITaskToolCatalog"/> as singletons; the <c>Origin</c> check of the MCP endpoint, which
    /// allows what <see cref="OriginCheckOptions"/> names; and its <c>MCP-Protocol-Version</c> check.
    /// Registers no Data Protection services. Calling again changes nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The caller also registers <c>ITaskStorageProvider</c>, <c>ITaskReader</c> and
    /// <c>ITaskStatements</c> (through <c>AddMcpTasksStorage</c>), <c>ITaskExecutor</c> (through
    /// <c>AddMcpTasksExecution</c>), <c>IInstanceState</c>, <c>IAdmissionStatisticsSource</c>,
    /// <c>IMcpTasksMetrics</c>, <c>IMcpTaskOwnerResolver</c>, the <c>DurableTasksOptions</c> with
    /// <c>AdmissionMaxWait</c> and <c>FinishedRetention</c> set, and optionally an
    /// <c>IMcpTaskTerminalCallback</c>. A <see cref="TimeProvider"/>, an invoker or a catalog
    /// registered before this call is used instead. An <c>IMcpTaskRequestProtector</c> is optional (PRO-009):
    /// without one the request is stored as plain JSON; the key ring is the host's and is needed only with
    /// <c>UseDataProtection</c>. The host must not call <c>WithTasks</c> itself.
    /// </para>
    /// <para>HST-001, HST-002, PRO-014, PRO-050, PRO-060, PRO-061, CTL-024</para>
    /// </remarks>
    public static IMcpServerBuilder AddMcpTasksProtocol(this IMcpServerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var services = builder.Services;
        if (services.Any(static service => service.ServiceType == typeof(DurableTaskStore)))
        {
            return builder;
        }

        services.AddLogging();
        services.AddOptions();
        services.TryAddSingleton(TimeProvider.System);

        var store = new DurableTaskStore();
        services.AddSingleton(store);
        services.AddSingleton<RequestCipher>();
        services.AddSingleton<AdmissionEstimate>();
        services.AddSingleton<Refusals>();
        services.AddSingleton<TaskAdmission>();
        services.AddSingleton<PollIntervals>();
        services.AddSingleton<GetRateLimiter>();
        services.AddSingleton<WriteRateLimiter>();
        services.AddSingleton<CancelNotifier>();
        services.AddSingleton<TaskRequests>();
        services.TryAddSingleton<ITaskToolInvoker, ReplayToolInvoker>();
        services.TryAddSingleton<ITaskToolCatalog, ServerToolCatalog>();

        // Options are configured in registration order, which is what puts the SDK's task filter
        // between the two library filters (PRO-014).
        services.AddSingleton<IConfigureOptions<McpServerOptions>>(
            provider => new ReceivingFilterSetup(store, provider));
        builder.WithTasks(store);
        services.AddSingleton<IConfigureOptions<McpServerOptions>>(
            provider => new CancellationFilterSetup(store, provider));

        // Used by routing only, so it does nothing in a host that serves no HTTP.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<MatcherPolicy, OriginPolicy>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<MatcherPolicy, ProtocolVersionPolicy>());

        services.AddHostedService<PipelineStartupCheck>();
        return builder;
    }
}
