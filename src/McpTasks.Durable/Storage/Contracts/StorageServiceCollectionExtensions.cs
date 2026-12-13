using McpTasks.Durable.Storage.Read;
using McpTasks.Durable.Storage.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace McpTasks.Durable.Storage.Contracts;

/// <summary>The registration entry point of Storage.</summary>
/// <remarks>HST-001</remarks>
internal static class StorageServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="ITaskReader"/>, <see cref="ITaskStatements"/> and
    /// <see cref="IControlStatements"/> as singletons. Calling again changes nothing. The statements
    /// are the shared ones; statements registered before this call win.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The caller also registers <see cref="ITaskStorageProvider"/>, <c>IMcpTasksMetrics</c> and the
    /// <c>DurableTasksOptions</c>. A <see cref="TimeProvider"/> registered before this call is used;
    /// otherwise the system one.
    /// </para>
    /// <para>STO-020, HST-001</para>
    /// </remarks>
    public static IServiceCollection AddMcpTasksStorage(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ITaskStatements, SharedTaskStatements>();
        services.TryAddSingleton<IControlStatements, SharedControlStatements>();
        services.TryAddSingleton<ITaskReader, TaskReader>();
        return services;
    }
}
