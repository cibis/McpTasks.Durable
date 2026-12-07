using McpTasks.Durable.Execution.Executor;
using McpTasks.Durable.Execution.Registry;
using McpTasks.Durable.Execution.Results;
using McpTasks.Durable.Execution.Slots;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace McpTasks.Durable.Execution.Contracts;

/// <summary>The registration entry point of Execution.</summary>
/// <remarks>HST-001</remarks>
internal static class ExecutionServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="ITaskExecutor"/>, <see cref="ICancellationRegistry"/>,
    /// <see cref="ISlotAccounting"/> and <see cref="ITerminalNotifier"/> as singletons. Calling again
    /// changes nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The caller also registers <c>ITaskStorageProvider</c>, <c>ITaskStatements</c> (through
    /// <c>AddMcpTasksStorage</c>), <c>IInstanceState</c>, <c>IMcpTasksMetrics</c>,
    /// <see cref="ITaskToolInvoker"/> and the <c>DurableTasksOptions</c>. An
    /// <c>IMcpTaskTerminalCallback</c> is optional. A <see cref="TimeProvider"/> registered before this call is used;
    /// otherwise the system one.
    /// </para>
    /// <para>EXE-001, EXE-002, EXE-010, HST-001</para>
    /// </remarks>
    public static IServiceCollection AddMcpTasksExecution(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddLogging();
        services.AddOptions();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<CancellationRegistry>();
        services.TryAddSingleton<ICancellationRegistry>(
            static provider => provider.GetRequiredService<CancellationRegistry>());
        services.TryAddSingleton<SlotAccounting>();
        services.TryAddSingleton<ISlotAccounting>(
            static provider => provider.GetRequiredService<SlotAccounting>());
        services.TryAddSingleton<FinalMove>();
        services.TryAddSingleton<TerminalNotifier>();
        services.TryAddSingleton<ITerminalNotifier>(
            static provider => provider.GetRequiredService<TerminalNotifier>());
        services.TryAddSingleton<ITaskExecutor, TaskExecutor>();
        return services;
    }
}
